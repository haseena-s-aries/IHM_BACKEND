using System.Text.Json;
using System.Text.RegularExpressions;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Layout;
using iText.Layout.Borders;
using iText.Layout.Element;
using iText.Layout.Properties;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Models.Survey;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Survey summary (key findings, recommendations, pending actions), kept
    /// separate from the IHM report. Facts come from the data; the AI only
    /// words two short paragraphs, which are checked against the facts.
    /// </summary>
    public class IhmReportSummaryService
    {
        private readonly ApplicationDbContext _db;
        private readonly AccessScopeService _access;
        private readonly IhmReportQualityService _quality;
        private readonly OllamaRemarkSuggestionService _ai;
        private readonly ILogger<IhmReportSummaryService> _logger;

        public IhmReportSummaryService(
            ApplicationDbContext db,
            AccessScopeService access,
            IhmReportQualityService quality,
            OllamaRemarkSuggestionService ai,
            ILogger<IhmReportSummaryService> logger)
        {
            _db = db;
            _access = access;
            _quality = quality;
            _ai = ai;
            _logger = logger;
        }

        /// <summary>Clients can read the summary but not change it or see pending actions.</summary>
        public bool CanEdit => !_access.IsClient;

        public sealed class JobInfo
        {
            public int Id { get; set; }
            public string JobNumber { get; set; } = "";
            public string? VesselName { get; set; }
            public string? ImoNumber { get; set; }
            public string? ClientName { get; set; }
            public DateTime? SurveyDate { get; set; }
        }

        public sealed class ReportSummaryDraft
        {
            public string KeyFindings { get; set; } = "";
            public string Recommendations { get; set; } = "";
            public string PendingActions { get; set; } = "";
            /// <summary>ai | facts</summary>
            public string Source { get; set; } = "facts";
            public string? Model { get; set; }
            public string? Note { get; set; }
        }

        public async Task<JobInfo?> GetJobAsync(int jobId, CancellationToken ct)
        {
            var job = await _access.FilterJobs(_db.SurveyJobs.AsNoTracking())
                .Where(j => j.Id == jobId && j.ModuleType == SurveyModuleType.IhmSurvey)
                .Select(j => new JobInfo { Id = j.Id, JobNumber = j.JobNumber, VesselName = j.VesselName, ImoNumber = j.ImoNumber, ClientName = j.ClientName, SurveyDate = j.SurveyDate })
                .FirstOrDefaultAsync(ct);
            if (job is not null || !_access.IsClient || !_access.UserId.HasValue)
                return job;

            // Clients also see the reports assigned to them.
            var userId = _access.UserId.Value;
            var assigned = await _db.ReportAssignments.AsNoTracking().AnyAsync(a =>
                a.IsActive && a.ClientUserId == userId && a.ReportType == "ihm" &&
                (a.SurveyJobId == jobId || (a.SurveyJobId == null && a.ReportId == jobId)), ct);
            if (!assigned) return null;
            return await _db.SurveyJobs.AsNoTracking()
                .Where(j => j.Id == jobId && j.ModuleType == SurveyModuleType.IhmSurvey)
                .Select(j => new JobInfo { Id = j.Id, JobNumber = j.JobNumber, VesselName = j.VesselName, ImoNumber = j.ImoNumber, ClientName = j.ClientName, SurveyDate = j.SurveyDate })
                .FirstOrDefaultAsync(ct);
        }

        public async Task<(ReportSummaryBuilder.Facts facts, ReportQualityCheck.Result quality)> LoadFactsAsync(int jobId, CancellationToken ct)
        {
            var rows = await _db.IhmCheckpoints.AsNoTracking()
                .Where(c => c.SurveyJobId == jobId)
                .OrderBy(c => c.SourceRowNumber).ThenBy(c => c.Id)
                .Select(c => new
                {
                    c.Id, c.Sample_No, c.SamplingCheck, c.VisualCheck, c.AuditStatus, c.Table_A_B, c.HazardousMaterial,
                    c.EquipmentName, c.Component, c.Location, AreaName = c.IhmArea != null ? c.IhmArea.AreaName : null,
                    c.CheckResult, c.QuantityUnitKg, c.QuantityNo, c.QuantityTotalKg, c.Remarks,
                })
                .ToListAsync(ct);

            static string Up(string? v) => (v ?? "").Trim().ToUpperInvariant().Replace(" ", "");
            var checkpoints = rows.Select(c =>
            {
                var visual = Up(c.VisualCheck) is var v && (v == "V" || v.StartsWith("VISUAL"));
                var sample = !visual && (Up(c.SamplingCheck) is var s && (s == "S" || s.StartsWith("SAMPL")));
                return new ReportSummaryBuilder.CheckpointInput
                {
                    SampleNo = c.Sample_No, IsSample = sample, IsVisual = visual,
                    IsDone = c.AuditStatus == IhmCheckpointAuditStatus.Done,
                    Table = c.Table_A_B, HazardousMaterial = c.HazardousMaterial, EquipmentName = c.EquipmentName,
                    Component = c.Component, Location = c.Location, AreaName = c.AreaName, CheckResult = c.CheckResult,
                    QuantityUnitKg = c.QuantityUnitKg, QuantityNo = c.QuantityNo, QuantityTotalKg = c.QuantityTotalKg,
                };
            }).ToList();

            // Recommendations the surveyors used from AI remark suggestions and still have in Remarks.
            var logs = await _db.IhmAiRemarkSuggestionLogs.AsNoTracking()
                .Where(l => l.SurveyJobId == jobId && !l.IsUndone && l.Recommendation != null && l.Recommendation != "")
                .Select(l => new { l.Id, l.IhmCheckpointId, l.UsedAt, l.SuggestedRemarks, l.Recommendation })
                .ToListAsync(ct);
            static string Norm(string? s) => Regex.Replace((s ?? "").Trim(), @"\s+", " ");
            var byId = rows.ToDictionary(r => r.Id);
            var used = logs
                .GroupBy(l => l.IhmCheckpointId)
                .Select(g => g.OrderByDescending(l => l.UsedAt).ThenByDescending(l => l.Id).First())
                .Where(l => byId.TryGetValue(l.IhmCheckpointId, out var r) && Norm(r.Remarks) == Norm(l.SuggestedRemarks))
                .Select(l => new ReportSummaryBuilder.UsedRecommendation { CheckpointId = l.IhmCheckpointId, Label = byId[l.IhmCheckpointId].Sample_No, Text = l.Recommendation! })
                .ToList();

            // Recommendations approved by the surveyors come first and replace
            // the remark-suggestion recommendation for the same checkpoint.
            var approved = await _db.IhmCheckpointRecommendations.AsNoTracking()
                .Where(r => r.SurveyJobId == jobId)
                .Select(r => new { r.IhmCheckpointId, r.Action, r.Priority, r.RequiresFollowUp })
                .ToListAsync(ct);
            var approvedIds = approved.Select(a => a.IhmCheckpointId).ToHashSet();
            var approvedList = approved
                .Where(a => byId.ContainsKey(a.IhmCheckpointId))
                .OrderBy(a => a.Priority == "High" ? 0 : a.Priority == "Medium" ? 1 : 2)
                .ThenBy(a => rows.FindIndex(r => r.Id == a.IhmCheckpointId))
                .Select(a => new ReportSummaryBuilder.UsedRecommendation
                {
                    CheckpointId = a.IhmCheckpointId,
                    Label = string.Join(" ", new[]
                    {
                        byId[a.IhmCheckpointId].Sample_No,
                        $"({a.Priority} priority{(a.RequiresFollowUp ? ", follow-up needed" : "")})",
                    }.Where(x => !string.IsNullOrWhiteSpace(x))),
                    Text = a.Action,
                })
                .ToList();
            used = approvedList.Concat(used.Where(u => !approvedIds.Contains(u.CheckpointId))).ToList();

            var facts = ReportSummaryBuilder.CollectFacts(checkpoints, used);
            var quality = await _quality.RunAsync(jobId, ct);
            return (facts, quality);
        }

        private const string SystemPrompt =
            "You write a short summary of a ship's Inventory of Hazardous Materials (IHM) survey for the ship owner. " +
            "Use ONLY the facts given. Never add a number, hazardous material, location or item that is not in the facts. " +
            "Do not list the items one by one; the list is shown separately. Plain, professional English, no headings, no bullet points. " +
            "overview: 2 to 3 sentences on what was surveyed and what was found. " +
            "recommendations: 2 to 3 sentences of practical next steps, based only on the facts and the surveyors' recommendations.";

        private static readonly object Schema = new
        {
            type = "object",
            properties = new
            {
                overview = new { type = "string" },
                recommendations = new { type = "string" },
            },
            required = new[] { "overview", "recommendations" },
        };

        /// <summary>Builds a new draft (not saved). Falls back to the plain summary if the AI is unavailable.</summary>
        public async Task<ReportSummaryDraft> GenerateAsync(int jobId, CancellationToken ct)
        {
            var (facts, quality) = await LoadFactsAsync(jobId, ct);
            var plain = ReportSummaryBuilder.Plain(facts, quality);
            try
            {
                var json = await _ai.ChatJsonAsync(SystemPrompt, "Facts:\n" + ReportSummaryBuilder.FactsText(facts), Schema, 350, ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string? Get(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var (summary, overviewOk, recsOk) = ReportSummaryBuilder.WithAi(facts, quality, Get("overview"), Get("recommendations"));
                var ai = overviewOk || recsOk;
                return new ReportSummaryDraft
                {
                    KeyFindings = summary.KeyFindings,
                    Recommendations = summary.Recommendations,
                    PendingActions = summary.PendingActions,
                    Source = ai ? "ai" : "facts",
                    Model = ai ? _ai.Model : null,
                    Note = ai ? (overviewOk && recsOk ? null : "Part of the AI wording did not match the survey data, so the plain text from the data was used there.")
                              : "The AI wording did not match the survey data, so a plain summary from the data is shown.",
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or RemarkSuggestionUnavailableException or InvalidOperationException or KeyNotFoundException)
            {
                if (ct.IsCancellationRequested) throw;
                _logger.LogWarning(ex, "AI report summary unavailable for job {JobId}", jobId);
                return new ReportSummaryDraft
                {
                    KeyFindings = plain.KeyFindings,
                    Recommendations = plain.Recommendations,
                    PendingActions = plain.PendingActions,
                    Source = "facts",
                    Note = "AI is not available right now, so a plain summary from the survey data is shown.",
                };
            }
        }

        public Task<IhmReportSummary?> GetSavedAsync(int jobId, CancellationToken ct) =>
            _db.IhmReportSummaries.AsNoTracking().FirstOrDefaultAsync(s => s.SurveyJobId == jobId, ct);

        public async Task<string?> UserNameAsync(int? userId, CancellationToken ct) => userId is null ? null :
            await _db.users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.FullName).FirstOrDefaultAsync(ct);

        public async Task<IhmReportSummary> SaveAsync(int jobId, string? keyFindings, string? recommendations,
            string? pendingActions, ReportSummaryDraft? generated, CancellationToken ct)
        {
            static string? Trim(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : (v.Trim().Length > max ? v.Trim()[..max] : v.Trim());
            var row = await _db.IhmReportSummaries.FirstOrDefaultAsync(s => s.SurveyJobId == jobId, ct);
            if (row is null)
            {
                row = new IhmReportSummary { SurveyJobId = jobId };
                _db.IhmReportSummaries.Add(row);
            }
            row.KeyFindings = Trim(keyFindings, 20000);
            row.Recommendations = Trim(recommendations, 20000);
            row.PendingActions = Trim(pendingActions, 20000);
            if (generated is not null)
            {
                row.GeneratedDraftJson = JsonSerializer.Serialize(generated);
                row.Source = generated.Source == "ai" ? "ai" : "facts";
                row.IsAiAssisted = generated.Source == "ai";
                row.Model = generated.Model;
                row.GeneratedAt = DateTime.UtcNow;
                row.GeneratedByUserId = _access.UserId;
            }
            row.UpdatedAt = DateTime.UtcNow;
            row.UpdatedByUserId = _access.UserId;
            await _db.SaveChangesAsync(ct);
            return row;
        }

        /// <summary>"IMO : value", showing the IMO number exactly as stored.</summary>
        public static string? ImoLabel(string? imo)
        {
            var v = (imo ?? "").Trim();
            return v.Length == 0 ? null : $"IMO : {v}";
        }

        public byte[] BuildPdf(JobInfo job, IhmReportSummary summary, string? reviewedBy, bool includePending)
        {
            var navy = new DeviceRgb(13, 41, 69);
            var muted = new DeviceRgb(102, 117, 138);
            using var stream = new MemoryStream();
            using (var writer = new PdfWriter(stream))
            using (var pdf = new PdfDocument(writer))
            using (var document = new Document(pdf))
            {
                var regular = PdfFontFactory.CreateFont(StandardFonts.TIMES_ROMAN);
                var bold = PdfFontFactory.CreateFont(StandardFonts.TIMES_BOLD);
                var italic = PdfFontFactory.CreateFont(StandardFonts.TIMES_ITALIC);
                document.SetFont(regular).SetFontSize(11);
                document.SetMargins(48, 48, 48, 48);

                document.Add(new Paragraph("IHM SURVEY SUMMARY").SetFont(bold).SetFontSize(18).SetFontColor(navy).SetMarginBottom(2));
                var title = string.Join("  |  ", new[]
                {
                    job.VesselName,
                    ImoLabel(job.ImoNumber),
                    string.IsNullOrWhiteSpace(job.JobNumber) ? null : $"Job : {job.JobNumber.Trim()}",
                    job.SurveyDate?.ToString("dd MMM yyyy"),
                }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (title.Length > 0) document.Add(new Paragraph(title).SetFontSize(11).SetFontColor(muted).SetMarginTop(0));

                var note = "This summary is separate from the IHM report and does not replace it.";
                if (summary.IsAiAssisted) note += " Prepared with AI assistance" + (reviewedBy is { Length: > 0 } ? $" and reviewed by {reviewedBy}." : " and reviewed by the survey team.");
                note += $" Last updated {summary.UpdatedAt:dd MMM yyyy}.";
                document.Add(new Paragraph(note).SetFont(italic).SetFontSize(9).SetFontColor(muted)
                    .SetBorderBottom(new SolidBorder(new DeviceRgb(220, 226, 234), 0.8f)).SetPaddingBottom(8).SetMarginBottom(10));

                void Section(string heading, string? text)
                {
                    document.Add(new Paragraph(heading).SetFont(bold).SetFontSize(13).SetFontColor(navy).SetMarginTop(10).SetMarginBottom(4));
                    var lines = (text ?? "").Replace("\r", "").Split('\n');
                    var any = false;
                    foreach (var line in lines)
                    {
                        var t = line.Trim();
                        if (t.Length == 0) continue;
                        any = true;
                        var bullet = t.StartsWith("•") || t.StartsWith("- ");
                        var p = new Paragraph(bullet ? "•  " + t.TrimStart('•', '-', ' ') : t).SetMarginTop(0).SetMarginBottom(4).SetFixedLeading(14);
                        if (bullet) p.SetPaddingLeft(12).SetFirstLineIndent(-10);
                        document.Add(p);
                    }
                    if (!any) document.Add(new Paragraph("None.").SetFontColor(muted));
                }

                Section("Key findings", summary.KeyFindings);
                Section("Recommendations", summary.Recommendations);
                if (includePending) Section("Pending actions (internal)", summary.PendingActions);
            }
            return stream.ToArray();
        }
    }
}
