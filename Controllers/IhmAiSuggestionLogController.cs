using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Models.Survey;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// Records when a surveyor applies ("Use") an AI remark suggestion, and
    /// when they undo it. The remark text itself is still saved by the normal
    /// checkpoint Save; this only keeps the AI-assisted history.
    /// </summary>
    [Route("api/ihm-survey")]
    [ApiController]
    public class IhmAiSuggestionLogController : ControllerBase
    {
        private static readonly HashSet<string> AppliedValues = new(StringComparer.OrdinalIgnoreCase) { "remarks", "location", "both" };
        private readonly ApplicationDbContext _db;
        private readonly AccessScopeService _access;

        public IhmAiSuggestionLogController(ApplicationDbContext db, AccessScopeService access)
        {
            _db = db;
            _access = access;
        }

        public sealed class AiSuggestionLogRequest
        {
            public string AppliedTo { get; set; } = "";
            public string? Source { get; set; }
            public string? OriginalRemarks { get; set; }
            public string? OriginalLocationRemarks { get; set; }
            public string? SuggestedRemarks { get; set; }
            public string? SuggestedLocationRemarks { get; set; }
            public string? Observation { get; set; }
            public string? Condition { get; set; }
            public string? Recommendation { get; set; }
            public string? Severity { get; set; }
            public bool RequiresFollowUp { get; set; }
            public string? Model { get; set; }
        }

        [HttpPost("checkpoints/{checkpointId:int}/ai-suggestion-log")]
        public async Task<IActionResult> Record(int checkpointId, [FromBody] AiSuggestionLogRequest request, CancellationToken cancellationToken)
        {
            if (!AppliedValues.Contains(request.AppliedTo ?? ""))
                return BadRequest("AppliedTo must be remarks, location or both.");

            var jobId = await AccessibleJobIdAsync(checkpointId, cancellationToken);
            if (jobId is null)
                return NotFound("Checkpoint not found.");

            var applied = request.AppliedTo!.ToLowerInvariant();
            var usesRemarks = applied is "remarks" or "both";
            var usesLocation = applied is "location" or "both";
            var log = new IhmAiRemarkSuggestionLog
            {
                SurveyJobId = jobId.Value,
                IhmCheckpointId = checkpointId,
                UserId = CurrentUserId(),
                UsedAt = DateTime.UtcNow,
                AppliedTo = applied,
                Source = Limit(string.Equals(request.Source, "mobile", StringComparison.OrdinalIgnoreCase) ? "mobile" : "web", 20)!,
                OriginalRemarks = usesRemarks ? request.OriginalRemarks : null,
                OriginalLocationRemarks = usesLocation ? request.OriginalLocationRemarks : null,
                SuggestedRemarks = usesRemarks ? request.SuggestedRemarks : null,
                SuggestedLocationRemarks = usesLocation ? request.SuggestedLocationRemarks : null,
                Observation = usesRemarks ? request.Observation : null,
                Condition = usesRemarks ? request.Condition : null,
                Recommendation = usesRemarks ? request.Recommendation : null,
                Severity = usesRemarks ? Limit(request.Severity, 20) : null,
                RequiresFollowUp = usesRemarks && request.RequiresFollowUp,
                Model = Limit(request.Model, 100),
            };
            _db.IhmAiRemarkSuggestionLogs.Add(log);
            await _db.SaveChangesAsync(cancellationToken);
            return Ok(new { id = log.Id });
        }

        [HttpPost("ai-suggestion-log/{id:int}/undo")]
        public async Task<IActionResult> Undo(int id, CancellationToken cancellationToken)
        {
            var log = await _db.IhmAiRemarkSuggestionLogs.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (log is null || await AccessibleJobIdAsync(log.IhmCheckpointId, cancellationToken) is null)
                return NotFound();

            if (!log.IsUndone)
            {
                log.IsUndone = true;
                log.UndoneAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }
            return Ok(new { id = log.Id, undone = true });
        }

        /// <summary>
        /// AI-assisted status of a checkpoint: the latest applied (not undone)
        /// suggestion per field, and whether the saved text still matches it.
        /// </summary>
        [HttpGet("checkpoints/{checkpointId:int}/ai-suggestion-log")]
        public async Task<IActionResult> Status(int checkpointId, CancellationToken cancellationToken)
        {
            if (await AccessibleJobIdAsync(checkpointId, cancellationToken) is null)
                return NotFound("Checkpoint not found.");

            var checkpoint = await _db.IhmCheckpoints.AsNoTracking()
                .Where(x => x.Id == checkpointId)
                .Select(x => new { x.Remarks, x.LocationRemarks })
                .FirstAsync(cancellationToken);

            var logs = await _db.IhmAiRemarkSuggestionLogs.AsNoTracking()
                .Where(x => x.IhmCheckpointId == checkpointId && !x.IsUndone)
                .OrderByDescending(x => x.UsedAt).ThenByDescending(x => x.Id)
                .Take(20)
                .ToListAsync(cancellationToken);

            var userIds = logs.Where(x => x.UserId.HasValue).Select(x => x.UserId!.Value).Distinct().ToList();
            var names = await _db.users.AsNoTracking()
                .Where(x => userIds.Contains(x.Id))
                .Select(x => new { x.Id, x.FullName })
                .ToDictionaryAsync(x => x.Id, x => x.FullName, cancellationToken);

            object? Field(string? saved, Func<IhmAiRemarkSuggestionLog, string?> suggested, Func<IhmAiRemarkSuggestionLog, string?> original)
            {
                var log = logs.FirstOrDefault(x => !string.IsNullOrWhiteSpace(suggested(x)));
                if (log is null) return null;
                return new
                {
                    logId = log.Id,
                    usedAt = log.UsedAt,
                    usedBy = log.UserId.HasValue && names.TryGetValue(log.UserId.Value, out var n) ? n : null,
                    source = log.Source,
                    original = original(log),
                    suggested = suggested(log),
                    // True when the saved checkpoint text is still the AI suggestion.
                    savedMatches = Same(saved, suggested(log)),
                };
            }

            return Ok(new
            {
                remarks = Field(checkpoint.Remarks, x => x.SuggestedRemarks, x => x.OriginalRemarks),
                locationRemarks = Field(checkpoint.LocationRemarks, x => x.SuggestedLocationRemarks, x => x.OriginalLocationRemarks),
            });
        }

        private async Task<int?> AccessibleJobIdAsync(int checkpointId, CancellationToken cancellationToken)
        {
            var jobs = _access.FilterJobs(_db.SurveyJobs.AsQueryable())
                .Where(j => j.ModuleType == SurveyModuleType.IhmSurvey)
                .Select(j => j.Id);
            return await _db.IhmCheckpoints.AsNoTracking()
                .Where(x => x.Id == checkpointId && jobs.Contains(x.SurveyJobId))
                .Select(x => (int?)x.SurveyJobId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        private int? CurrentUserId()
        {
            var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? User.FindFirstValue("userId");
            return int.TryParse(claim, out var id) ? id : null;
        }

        private static bool Same(string? a, string? b) =>
            string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

        private static string Normalize(string? value) =>
            System.Text.RegularExpressions.Regex.Replace((value ?? "").Trim(), @"\s+", " ");

        private static string? Limit(string? value, int max) =>
            value is null ? null : value.Length <= max ? value : value[..max];
    }
}
