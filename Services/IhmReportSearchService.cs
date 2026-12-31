using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Models.Survey;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Runs a natural-language report search. The question becomes filters
    /// (Gemini, or simple rules when the AI is unavailable); the search itself
    /// uses fixed queries limited to the jobs the user can already see.
    /// </summary>
    public class IhmReportSearchService
    {
        private const int MaxRows = 20000;
        private const int MaxItems = 300;
        private const int MaxPendingJobs = 20;

        private readonly ApplicationDbContext _db;
        private readonly AccessScopeService _access;
        private readonly IhmReportQualityService _quality;
        private readonly GeminiSearchParser _parser;
        private readonly ILogger<IhmReportSearchService> _logger;

        public IhmReportSearchService(ApplicationDbContext db, AccessScopeService access, IhmReportQualityService quality,
            GeminiSearchParser parser, ILogger<IhmReportSearchService> logger)
        {
            _db = db;
            _access = access;
            _quality = quality;
            _parser = parser;
            _logger = logger;
        }

        public sealed class Item
        {
            /// <summary>checkpoint | recommendation | pending</summary>
            public string Kind { get; set; } = "checkpoint";
            public int? CheckpointId { get; set; }
            public int? AreaId { get; set; }
            public string Label { get; set; } = "";
            public string Title { get; set; } = "";
            public string Place { get; set; } = "";
            public string Text { get; set; } = "";
            public string? Material { get; set; }
            public string? Result { get; set; }
            public string? Priority { get; set; }
            public bool? FollowUp { get; set; }
            /// <summary>problem | warning (pending actions)</summary>
            public string? Level { get; set; }
        }

        public sealed class JobGroup
        {
            public int JobId { get; set; }
            public string JobNumber { get; set; } = "";
            public string Status { get; set; } = "";
            public string? SurveyDate { get; set; }
            public int MatchCount { get; set; }
            public List<Item> Items { get; set; } = new();
        }

        public sealed class VesselGroup
        {
            public string Name { get; set; } = "";
            public string? Imo { get; set; }
            public List<JobGroup> Jobs { get; set; } = new();
        }

        public sealed class Response
        {
            public string Question { get; set; } = "";
            public ReportSearch.Filters Filters { get; set; } = new();
            public List<string> FilterLabels { get; set; } = new();
            /// <summary>ai | rules | filters</summary>
            public string InterpretedBy { get; set; } = "filters";
            public string? Notice { get; set; }
            public int Vessels { get; set; }
            public int Jobs { get; set; }
            public int Matches { get; set; }
            public bool Truncated { get; set; }
            public bool IsClient { get; set; }
            public List<VesselGroup> Results { get; set; } = new();
        }

        public async Task<Response> SearchAsync(string? question, ReportSearch.Filters? given, CancellationToken ct)
        {
            question = Regex.Replace((question ?? "").Trim(), @"\s+", " ");
            if (question.Length > 300) question = question[..300];
            var response = new Response { Question = question, IsClient = _access.IsClient };
            var today = DateTime.UtcNow.Date;

            ReportSearch.Filters filters;
            if (given != null)
            {
                filters = ReportSearch.Normalize(given);
                response.InterpretedBy = "filters";
            }
            else if (question.Length == 0)
            {
                filters = new ReportSearch.Filters { Target = "reports" };
            }
            else
            {
                try
                {
                    filters = await _parser.ParseAsync(question, today, ct);
                    response.InterpretedBy = "ai";
                    // The AI must not invent a vessel or job: keep them only if they are in the question.
                    if (filters.Vessel != null && !Contains(question, filters.Vessel)) filters.Vessel = null;
                    if (filters.JobNumber != null && !Contains(question, filters.JobNumber)) filters.JobNumber = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning("AI search parse unavailable, using rules: {Message}", ex.Message);
                    filters = ReportSearch.ParseWithRules(question, today);
                    var names = await _access.FilterJobs(_db.SurveyJobs.AsNoTracking().Where(j => j.ModuleType == SurveyModuleType.IhmSurvey))
                        .Where(j => j.VesselName != null && j.VesselName != "")
                        .Select(j => j.VesselName!).Distinct().Take(1000).ToListAsync(ct);
                    filters = ReportSearch.ApplyKnownVessel(filters, question, names);
                    response.InterpretedBy = "rules";
                    response.Notice = "The AI could not read the question, so a simple word search was used. Check the filters below.";
                }
            }
            response.Filters = filters;
            response.FilterLabels = ReportSearch.Describe(filters);

            // Jobs the user can already see (same rules as the job lists).
            var jobsQuery = _access.FilterJobs(_db.SurveyJobs.AsNoTracking().Where(j => j.ModuleType == SurveyModuleType.IhmSurvey));
            if (filters.Vessel != null)
            {
                var v = filters.Vessel;
                jobsQuery = jobsQuery.Where(j => (j.VesselName != null && j.VesselName.Contains(v)) || (j.ImoNumber != null && j.ImoNumber.Contains(v)));
            }
            if (filters.JobNumber != null)
            {
                var n = filters.JobNumber;
                jobsQuery = jobsQuery.Where(j => j.JobNumber.Contains(n));
            }
            if (filters.FromDate is { } from)
                jobsQuery = jobsQuery.Where(j => (j.SurveyDate ?? j.StartDate ?? j.CreatedAt) >= from);
            if (filters.ToDate is { } to)
            {
                var end = to.AddDays(1);
                jobsQuery = jobsQuery.Where(j => (j.SurveyDate ?? j.StartDate ?? j.CreatedAt) < end);
            }

            var jobs = await jobsQuery
                .OrderByDescending(j => j.SurveyDate ?? j.StartDate ?? j.CreatedAt)
                .Select(j => new
                {
                    j.Id, j.JobNumber, j.VesselName, j.ImoNumber, j.Status,
                    Date = j.SurveyDate ?? j.StartDate ?? j.CreatedAt,
                })
                .Take(2000)
                .ToListAsync(ct);
            var jobById = jobs.ToDictionary(j => j.Id);
            var groups = new Dictionary<int, List<Item>>();

            if (filters.Target == "pending")
            {
                if (_access.IsClient)
                {
                    response.Notice = "Pending actions are internal to the survey team and are not shown to clients.";
                }
                else
                {
                    var checked_ = 0;
                    foreach (var job in jobs)
                    {
                        if (checked_ >= MaxPendingJobs) { response.Truncated = true; break; }
                        checked_++;
                        var quality = await _quality.RunAsync(job.Id, ct);
                        var cps = await _db.IhmCheckpoints.AsNoTracking().Where(c => c.SurveyJobId == job.Id)
                            .Select(c => new ReportSearch.CheckpointRow { Id = c.Id, AreaId = c.IhmAreaId, SampleNo = c.Sample_No, SamplingCheck = c.SamplingCheck, VisualCheck = c.VisualCheck })
                            .ToDictionaryAsync(c => c.Id, ct);
                        var areaOf = cps.ToDictionary(c => c.Key, c => c.Value.AreaId);
                        // "Visual without photos": keep only issues of that kind of checkpoint.
                        bool TypeOk(ReportQualityCheck.Issue i) => filters.SampleType == null
                            || (i.CheckpointId is int id && cps.TryGetValue(id, out var cp)
                                && (filters.SampleType == "S" ? ReportSearch.IsSample(cp) : ReportSearch.IsVisual(cp)));
                        var issues = ReportSearch.MatchIssues(filters, quality.Issues).Where(TypeOk)
                            .OrderBy(i => i.Level == "problem" ? 0 : 1)
                            .Select(i => new Item
                            {
                                Kind = "pending",
                                CheckpointId = i.CheckpointId,
                                AreaId = i.AreaId ?? (i.CheckpointId is int cid && areaOf.TryGetValue(cid, out var aid) ? aid : null),
                                Label = i.Level == "problem" ? "Problem" : "Warning",
                                Title = i.Label,
                                Text = i.Message,
                                Level = i.Level,
                            }).ToList();
                        if (issues.Count > 0) groups[job.Id] = issues;
                    }
                    if (response.Truncated)
                        response.Notice = $"Pending actions were checked for the {MaxPendingJobs} most recent matching reports. Add a vessel or date to narrow the search.";
                }
            }
            else if (filters.Target != "reports")
            {
                var jobIds = jobs.Select(j => j.Id).ToList();
                var query = _db.IhmCheckpoints.AsNoTracking().Where(c => jobIds.Contains(c.SurveyJobId));
                if (filters.Material != null)
                {
                    // Coarse database filter; the exact match is done in memory.
                    var m = filters.Material;
                    query = query.Where(c => c.HazardousMaterial != null && c.HazardousMaterial != "");
                    if (Regex.IsMatch(m, @"^[A-Za-z]{3,}$") && !Regex.IsMatch(m, @"^(PCB|ODS|TBT|PFOS|HBCDD|PBB)$", RegexOptions.IgnoreCase))
                        query = query.Where(c => c.HazardousMaterial!.Contains(m));
                }
                if (filters.Target == "recommendations" || filters.Priority != null || filters.FollowUp != null)
                    query = query.Where(c => _db.IhmCheckpointRecommendations.Any(r => r.IhmCheckpointId == c.Id));

                var rows = await query
                    .OrderByDescending(c => c.SurveyJobId).ThenBy(c => c.SourceRowNumber).ThenBy(c => c.Id)
                    .Select(c => new ReportSearch.CheckpointRow
                    {
                        Id = c.Id,
                        JobId = c.SurveyJobId,
                        AreaId = c.IhmAreaId,
                        AreaName = c.IhmArea != null ? c.IhmArea.AreaName : null,
                        SampleNo = c.Sample_No,
                        SamplingCheck = c.SamplingCheck,
                        VisualCheck = c.VisualCheck,
                        EquipmentName = c.EquipmentName,
                        Component = c.Component,
                        Location = c.Location,
                        Description = c.Description,
                        HazardousMaterial = c.HazardousMaterial,
                        CheckResult = c.CheckResult,
                        Remarks = c.Remarks,
                        LocationRemarks = c.LocationRemarks,
                        RecAction = _db.IhmCheckpointRecommendations.Where(r => r.IhmCheckpointId == c.Id).Select(r => r.Action).FirstOrDefault(),
                        RecSteps = _db.IhmCheckpointRecommendations.Where(r => r.IhmCheckpointId == c.Id).Select(r => r.Steps).FirstOrDefault(),
                        RecPriority = _db.IhmCheckpointRecommendations.Where(r => r.IhmCheckpointId == c.Id).Select(r => r.Priority).FirstOrDefault(),
                        RecFollowUp = _db.IhmCheckpointRecommendations.Where(r => r.IhmCheckpointId == c.Id).Select(r => (bool?)r.RequiresFollowUp).FirstOrDefault(),
                    })
                    .Take(MaxRows + 1)
                    .ToListAsync(ct);
                if (rows.Count > MaxRows)
                {
                    rows.RemoveAt(rows.Count - 1);
                    response.Truncated = true;
                    response.Notice = "Only part of the data was searched. Add a vessel, date or material to narrow the search.";
                }

                foreach (var c in ReportSearch.Match(filters, rows))
                {
                    var hasRec = !string.IsNullOrWhiteSpace(c.RecAction);
                    var recommendation = filters.Target == "recommendations";
                    var item = new Item
                    {
                        Kind = recommendation ? "recommendation" : "checkpoint",
                        CheckpointId = c.Id,
                        AreaId = c.AreaId,
                        Label = string.IsNullOrWhiteSpace(c.SampleNo) ? "Checkpoint" : c.SampleNo!.Trim(),
                        Title = string.Join(" · ", new[] { ReportSummaryBuilder.Text(c.EquipmentName), ReportSummaryBuilder.Text(c.Component) }
                            .Where(x => !string.IsNullOrWhiteSpace(x))),
                        Place = string.Join(" · ", new[] { c.AreaName, c.Location }.Select(x => ReportSearch.Snippet(x, 60))
                            .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)),
                        Text = recommendation
                            ? ReportSearch.Snippet(c.RecAction)
                            : ReportSearch.Snippet(string.IsNullOrWhiteSpace(c.Remarks) ? c.LocationRemarks : c.Remarks),
                        Material = string.IsNullOrWhiteSpace(c.HazardousMaterial) ? null : ReportSummaryBuilder.Text(c.HazardousMaterial),
                        Result = string.IsNullOrWhiteSpace(c.CheckResult) ? null : ReportSearch.Snippet(c.CheckResult, 60),
                        Priority = hasRec ? c.RecPriority : null,
                        FollowUp = hasRec ? c.RecFollowUp : null,
                    };
                    if (item.Title.Length == 0) item.Title = ReportSearch.Snippet(c.Description, 80);
                    if (!groups.TryGetValue(c.JobId, out var list)) groups[c.JobId] = list = new List<Item>();
                    list.Add(item);
                }
                if (filters.Target == "recommendations")
                    foreach (var list in groups.Values)
                        list.Sort((a, b) => PriorityRank(a.Priority).CompareTo(PriorityRank(b.Priority)));
            }

            // Group by vessel, newest report first.
            var shown = 0;
            var vesselGroups = new List<VesselGroup>();
            var jobList = filters.Target == "reports"
                ? jobs.Take(200).ToList()
                : jobs.Where(j => groups.ContainsKey(j.Id)).ToList();
            foreach (var job in jobList)
            {
                var name = string.IsNullOrWhiteSpace(job.VesselName) ? "Vessel not set" : job.VesselName!.Trim();
                var imo = string.IsNullOrWhiteSpace(job.ImoNumber) ? null : job.ImoNumber!.Trim();
                var vessel = vesselGroups.FirstOrDefault(v =>
                    string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase) && string.Equals(v.Imo ?? "", imo ?? "", StringComparison.OrdinalIgnoreCase));
                if (vessel == null) vesselGroups.Add(vessel = new VesselGroup { Name = name, Imo = imo });
                var items = groups.TryGetValue(job.Id, out var l) ? l : new List<Item>();
                var room = Math.Max(0, MaxItems - shown);
                if (items.Count > room) response.Truncated = true;
                vessel.Jobs.Add(new JobGroup
                {
                    JobId = job.Id,
                    JobNumber = job.JobNumber,
                    Status = job.Status.ToString(),
                    SurveyDate = job.Date.ToString("yyyy-MM-dd"),
                    MatchCount = items.Count,
                    Items = items.Take(room).ToList(),
                });
                shown += Math.Min(items.Count, room);
                response.Matches += items.Count;
            }
            if (filters.Target == "reports")
            {
                response.Matches = jobList.Count;
                if (jobs.Count > jobList.Count) response.Truncated = true;
            }
            response.Results = vesselGroups;
            response.Vessels = vesselGroups.Count;
            response.Jobs = jobList.Count;
            return response;
        }

        private static int PriorityRank(string? p) => p switch { "High" => 0, "Medium" => 1, "Low" => 2, _ => 3 };

        private static bool Contains(string question, string value)
        {
            static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\d]+", "");
            var v = Norm(value);
            return v.Length > 0 && Norm(question).Contains(v);
        }
    }
}
