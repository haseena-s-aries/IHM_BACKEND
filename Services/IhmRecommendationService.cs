using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Models.Survey;

namespace Survey_Certification_App.Services
{
    public class IhmRecommendationService
    {
        private readonly ApplicationDbContext _db;
        private readonly AccessScopeService _access;
        private readonly OllamaRemarkSuggestionService _ai;
        private readonly ILogger<IhmRecommendationService> _logger;

        public IhmRecommendationService(ApplicationDbContext db, AccessScopeService access,
            OllamaRemarkSuggestionService ai, ILogger<IhmRecommendationService> logger)
        {
            _db = db;
            _access = access;
            _ai = ai;
            _logger = logger;
        }

        public bool CanEdit => !_access.IsClient;
        public string ModelName => _ai.Model;

        public sealed class RecommendationDto
        {
            public int CheckpointId { get; set; }
            public string Action { get; set; } = "";
            public List<string> Steps { get; set; } = new();
            public string Priority { get; set; } = "Medium";
            public bool RequiresFollowUp { get; set; }
            public bool IsAiAssisted { get; set; }
            public string? ApprovedBy { get; set; }
            public DateTime ApprovedAt { get; set; }
            /// <summary>True when the checkpoint remarks changed after approval.</summary>
            public bool RemarksChanged { get; set; }
        }

        public sealed class SuggestResult
        {
            public bool Needed { get; set; }
            public string? Message { get; set; }
            public RecommendationRules.RecommendationDraft? Draft { get; set; }
            public string? Model { get; set; }
        }

        public sealed class RecommendationSaveRequest
        {
            public string? Action { get; set; }
            public List<string>? Steps { get; set; }
            public string? Priority { get; set; }
            public bool RequiresFollowUp { get; set; }
            public bool IsAiAssisted { get; set; }
            public string? Model { get; set; }
            /// <summary>The AI draft as suggested (before edits), when AI was used.</summary>
            public RecommendationRules.RecommendationDraft? AiDraft { get; set; }
            /// <summary>The remarks the surveyor approved against (offline saves send this).</summary>
            public string? Remarks { get; set; }
            /// <summary>When it was approved on the phone (offline); server time is used if missing or in the future.</summary>
            public DateTime? ApprovedAt { get; set; }
        }

        private sealed class CheckpointInfo
        {
            public int Id { get; set; }
            public int SurveyJobId { get; set; }
            public string? Remarks { get; set; }
            public string? LocationRemarks { get; set; }
            public string? EquipmentName { get; set; }
            public string? Component { get; set; }
            public string? Location { get; set; }
            public string? HazardousMaterial { get; set; }
            public string? CheckResult { get; set; }
        }

        private async Task<CheckpointInfo?> CheckpointAsync(int checkpointId, CancellationToken ct)
        {
            var jobs = _access.FilterJobs(_db.SurveyJobs.AsQueryable())
                .Where(j => j.ModuleType == SurveyModuleType.IhmSurvey)
                .Select(j => j.Id);
            return await _db.IhmCheckpoints.AsNoTracking()
                .Where(c => c.Id == checkpointId && jobs.Contains(c.SurveyJobId))
                .Select(c => new CheckpointInfo
                {
                    Id = c.Id, SurveyJobId = c.SurveyJobId, Remarks = c.Remarks, LocationRemarks = c.LocationRemarks,
                    EquipmentName = c.EquipmentName, Component = c.Component, Location = c.Location,
                    HazardousMaterial = c.HazardousMaterial, CheckResult = c.CheckResult,
                })
                .FirstOrDefaultAsync(ct);
        }

        public async Task<bool> CanAccessJobAsync(int jobId, CancellationToken ct) =>
            await _access.FilterJobs(_db.SurveyJobs.AsNoTracking())
                .AnyAsync(j => j.Id == jobId && j.ModuleType == SurveyModuleType.IhmSurvey, ct);

        public async Task<bool> CanAccessCheckpointAsync(int checkpointId, CancellationToken ct) =>
            await CheckpointAsync(checkpointId, ct) is not null;

        private const string SystemPrompt =
            "You draft a recommendation for a defect found during a ship survey. Use ONLY the surveyor's remarks and the item details given. " +
            "Never add a hazardous material, number, measurement, location or part that is not in the input. " +
            "action: one sentence with the required corrective action. " +
            "steps: 2 to 5 short inspection or repair steps, in order, each a short instruction without numbering. Steps are actions only: never write field names or values such as priority or requiresFollowUp in a step. " +
            "priority: High only for an active safety risk (leak, fire or electrical risk, crumbling or damaged hazardous material); " +
            "Medium for damage that needs repair (corrosion, cracks, torn insulation, damaged coating or packing); " +
            "Low for small or cosmetic issues (a broken cover, a missing label, minor paint damage). " +
            "requiresFollowUp: true when a later inspection or check is needed.";

        private static readonly object Schema = new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string" },
                steps = new { type = "array", items = new { type = "string" } },
                priority = new { type = "string", @enum = RecommendationRules.Priorities },
                requiresFollowUp = new { type = "boolean" },
            },
            required = new[] { "action", "steps", "priority", "requiresFollowUp" },
        };

        /// <summary>Draft only; nothing is saved. Uses the remarks as typed when given.</summary>
        public async Task<SuggestResult?> SuggestAsync(int checkpointId, string? remarks, string? locationRemarks, CancellationToken ct)
        {
            var cp = await CheckpointAsync(checkpointId, ct);
            if (cp is null) return null;
            remarks ??= cp.Remarks;
            locationRemarks ??= cp.LocationRemarks;

            if (string.IsNullOrWhiteSpace(remarks) && string.IsNullOrWhiteSpace(locationRemarks))
                return new SuggestResult { Needed = false, Message = "Write the remarks first, then ask for a recommendation." };
            if (!RecommendationRules.Needed(remarks, locationRemarks))
                return new SuggestResult { Needed = false, Message = "No defect is described in the remarks, so no recommendation is needed." };

            // Hazardous material only counts as known when it was actually found.
            var found = ReportSummaryBuilder.ResultKind(cp.CheckResult) == "found";
            var item = string.Join(", ", new[] { cp.EquipmentName, cp.Component }.Select(ReportSummaryBuilder.Text).Where(s => s.Length > 0));
            var facts = new List<string>
            {
                $"Remarks: {RecommendationRules.Normalize(remarks)}",
            };
            if (!string.IsNullOrWhiteSpace(locationRemarks)) facts.Add($"Location remarks: {RecommendationRules.Normalize(locationRemarks)}");
            if (item.Length > 0) facts.Add($"Item: {item}");
            if (ReportSummaryBuilder.Text(cp.Location) is { Length: > 0 } loc) facts.Add($"Location: {loc}");
            if (found && ReportSummaryBuilder.Text(cp.HazardousMaterial) is { Length: > 0 } haz) facts.Add($"Hazardous material found: {haz}");
            var source = string.Join("\n", facts);

            var json = await _ai.ChatJsonAsync(SystemPrompt, source, Schema, 300, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? Str(string n) => root.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var steps = root.TryGetProperty("steps", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToList()
                : new List<string?>();
            var follow = root.TryGetProperty("requiresFollowUp", out var f) && f.ValueKind == JsonValueKind.True;

            var foundHazard = found ? ReportSummaryBuilder.Text(cp.HazardousMaterial) : null;
            var draft = RecommendationRules.Check(source, Str("action"), steps, Str("priority"), follow, foundHazard);
            if (draft is null)
            {
                _logger.LogInformation("AI recommendation rejected for checkpoint {Id}: {Json}", checkpointId, json);
                return new SuggestResult { Needed = true, Message = "A safe suggestion could not be prepared from these remarks. Please write the recommendation yourself." };
            }
            return new SuggestResult { Needed = true, Draft = draft, Model = _ai.Model };
        }

        public async Task<RecommendationDto?> GetAsync(int checkpointId, CancellationToken ct)
        {
            var cp = await CheckpointAsync(checkpointId, ct);
            if (cp is null) return null;
            var row = await _db.IhmCheckpointRecommendations.AsNoTracking().FirstOrDefaultAsync(r => r.IhmCheckpointId == checkpointId, ct);
            if (row is null) return null;
            return (await ToDtosAsync(new[] { row }, new Dictionary<int, string?> { [cp.Id] = cp.Remarks }, ct)).First();
        }

        public async Task<List<RecommendationDto>> GetForJobAsync(int jobId, CancellationToken ct)
        {
            var rows = await _db.IhmCheckpointRecommendations.AsNoTracking().Where(r => r.SurveyJobId == jobId).ToListAsync(ct);
            var ids = rows.Select(r => r.IhmCheckpointId).ToList();
            var remarks = await _db.IhmCheckpoints.AsNoTracking().Where(c => ids.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Remarks, ct);
            return await ToDtosAsync(rows, remarks, ct);
        }

        private async Task<List<RecommendationDto>> ToDtosAsync(IEnumerable<IhmCheckpointRecommendation> rows,
            IDictionary<int, string?> currentRemarks, CancellationToken ct)
        {
            var list = rows.ToList();
            var userIds = list.Where(r => r.ApprovedByUserId.HasValue).Select(r => r.ApprovedByUserId!.Value).Distinct().ToList();
            var names = await _db.users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
            return list.Select(r => new RecommendationDto
            {
                CheckpointId = r.IhmCheckpointId,
                Action = r.Action,
                Steps = RecommendationRules.SplitSteps(r.Steps),
                Priority = r.Priority,
                RequiresFollowUp = r.RequiresFollowUp,
                IsAiAssisted = r.IsAiAssisted,
                ApprovedBy = r.ApprovedByUserId.HasValue && names.TryGetValue(r.ApprovedByUserId.Value, out var n) ? n : null,
                ApprovedAt = r.ApprovedAt,
                RemarksChanged = currentRemarks.TryGetValue(r.IhmCheckpointId, out var cur)
                    && r.RemarksAtApproval is not null
                    && RecommendationRules.Normalize(cur) != RecommendationRules.Normalize(r.RemarksAtApproval),
            }).ToList();
        }

        /// <summary>Saves (approves) the recommendation. Returns null when the checkpoint is not accessible.</summary>
        public async Task<(RecommendationDto? dto, string? error)> SaveAsync(int checkpointId, RecommendationSaveRequest request, CancellationToken ct)
        {
            var cp = await CheckpointAsync(checkpointId, ct);
            if (cp is null) return (null, null);
            var action = RecommendationRules.Normalize(request.Action);
            var steps = (request.Steps ?? new List<string>())
                .SelectMany(s => RecommendationRules.SplitSteps(s))
                .Select(s => s.Length > 500 ? s[..500] : s)
                .Take(12).ToList();
            if (action.Length == 0) return (null, "Write the required action first.");
            if (action.Length > 2000) action = action[..2000];

            var row = await _db.IhmCheckpointRecommendations.FirstOrDefaultAsync(r => r.IhmCheckpointId == checkpointId, ct);
            if (row is null)
            {
                row = new IhmCheckpointRecommendation { IhmCheckpointId = checkpointId, SurveyJobId = cp.SurveyJobId };
                _db.IhmCheckpointRecommendations.Add(row);
            }
            var now = DateTime.UtcNow;
            row.Action = action;
            row.Steps = steps.Count == 0 ? null : string.Join("\n", steps);
            row.Priority = RecommendationRules.NormalizePriority(request.Priority);
            row.RequiresFollowUp = request.RequiresFollowUp;
            row.IsAiAssisted = request.IsAiAssisted;
            if (!request.IsAiAssisted)
            {
                row.Model = null;
                row.AiDraftJson = null;
            }
            else if (request.AiDraft is not null)
            {
                // A new AI draft; editing a saved AI-assisted one keeps its original draft.
                row.Model = request.Model is { Length: > 100 } m ? m[..100] : request.Model;
                row.AiDraftJson = JsonSerializer.Serialize(request.AiDraft);
            }
            row.RemarksAtApproval = request.Remarks ?? cp.Remarks;
            row.ApprovedByUserId = _access.UserId;
            var approvedAt = request.ApprovedAt?.ToUniversalTime();
            row.ApprovedAt = approvedAt is { } a && a <= now && a > now.AddDays(-60) ? a : now;
            row.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return ((await ToDtosAsync(new[] { row }, new Dictionary<int, string?> { [cp.Id] = cp.Remarks }, ct)).First(), null);
        }

        public async Task<bool?> DeleteAsync(int checkpointId, CancellationToken ct)
        {
            if (await CheckpointAsync(checkpointId, ct) is null) return null;
            var row = await _db.IhmCheckpointRecommendations.FirstOrDefaultAsync(r => r.IhmCheckpointId == checkpointId, ct);
            if (row is null) return false;
            _db.IhmCheckpointRecommendations.Remove(row);
            await _db.SaveChangesAsync(ct);
            return true;
        }
    }
}
