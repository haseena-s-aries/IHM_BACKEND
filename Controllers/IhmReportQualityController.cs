using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Models.Survey;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// Report quality check shown on the report page before generating the PDF.
    /// Read-only; it never blocks report generation.
    /// </summary>
    [Route("api/ihm-survey")]
    [ApiController]
    public class IhmReportQualityController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly AccessScopeService _access;

        public IhmReportQualityController(ApplicationDbContext db, AccessScopeService access)
        {
            _db = db;
            _access = access;
        }

        [HttpGet("jobs/{jobId:int}/quality-check")]
        public async Task<IActionResult> QualityCheck(int jobId, CancellationToken cancellationToken)
        {
            var job = await _access.FilterJobs(_db.SurveyJobs.AsNoTracking())
                .Where(j => j.Id == jobId && j.ModuleType == SurveyModuleType.IhmSurvey)
                .Select(j => new { j.Id })
                .FirstOrDefaultAsync(cancellationToken);
            if (job is null)
                return NotFound("Job not found.");

            var checkpoints = await _db.IhmCheckpoints.AsNoTracking()
                .Where(c => c.SurveyJobId == jobId)
                .Select(c => new
                {
                    c.Id, c.IhmAreaId, AreaName = c.IhmArea != null ? c.IhmArea.AreaName : null, c.SourceRowNumber,
                    c.Sample_No, c.SamplingCheck, c.VisualCheck, c.EquipmentName, c.Component, c.Location,
                    c.HazardousMaterial, c.CheckResult, c.QuantityUnitKg, c.QuantityNo, c.QuantityTotalKg,
                    c.Remarks, c.LocationRemarks, c.AuditStatus,
                })
                .ToListAsync(cancellationToken);

            var photos = await _db.IhmSamplingPhotos.AsNoTracking()
                .Where(p => p.SurveyJobId == jobId && p.IhmCheckpointId != null)
                .GroupBy(p => p.IhmCheckpointId!.Value)
                .Select(g => new { CheckpointId = g.Key, Count = g.Count(), Ticked = g.Count(p => p.ShowInAppendixThree) })
                .ToDictionaryAsync(x => x.CheckpointId, cancellationToken);

            var markers = await _db.IhmImageMarkers.AsNoTracking()
                .Where(m => m.SurveyJobId == jobId && m.IhmCheckpointId != null)
                .GroupBy(m => m.IhmCheckpointId!.Value)
                .Select(g => new { CheckpointId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.CheckpointId, x => x.Count, cancellationToken);

            // Latest AI suggestion used for Remarks per checkpoint (not undone).
            var aiLogs = await _db.IhmAiRemarkSuggestionLogs.AsNoTracking()
                .Where(l => l.SurveyJobId == jobId && !l.IsUndone && l.SuggestedRemarks != null && l.SuggestedRemarks != "")
                .Select(l => new { l.Id, l.IhmCheckpointId, l.UsedAt, l.SuggestedRemarks, l.RequiresFollowUp, l.Recommendation })
                .ToListAsync(cancellationToken);
            var latestAi = aiLogs
                .GroupBy(l => l.IhmCheckpointId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.UsedAt).ThenByDescending(l => l.Id).First());

            // Layouts per area, using the same rules as the area-layouts API:
            // own "Area layout", or a "Machinery layout" assigned to the area;
            // otherwise the job's common "Full GA layout" is used.
            var areaRows = await _db.IhmAreas.AsNoTracking()
                .Where(a => a.SurveyJobId == jobId)
                .Select(a => new { a.Id, a.AreaName })
                .ToListAsync(cancellationToken);
            var layouts = await _db.IhmSamplingPhotos.AsNoTracking()
                .Where(p => p.SurveyJobId == jobId && p.IhmCheckpointId == null)
                .Select(p => new { p.IhmAreaId, p.Caption, p.AssignedAreaIds })
                .ToListAsync(cancellationToken);
            var areasWithOwnLayout = layouts
                .Where(l => l.Caption == "Area layout" && l.IhmAreaId != null)
                .Select(l => l.IhmAreaId!.Value)
                .Concat(layouts
                    .Where(l => l.IhmAreaId == null && l.Caption == "Machinery layout")
                    .SelectMany(l => (l.AssignedAreaIds ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(id => int.TryParse(id, out var v) ? v : 0)))
                .ToHashSet();
            var hasCommonLayout = layouts.Any(l => l.IhmAreaId == null && l.Caption == "Full GA layout");
            var areas = areaRows.Select(a => new ReportQualityCheck.AreaInput
            {
                AreaId = a.Id,
                AreaName = a.AreaName,
                HasOwnLayout = areasWithOwnLayout.Contains(a.Id),
                HasCommonLayout = hasCommonLayout,
            }).ToList();

            var unreadClientRemarks = await _db.ReportClientRemarks.AsNoTracking()
                .CountAsync(r => r.ReportType == "ihm" && r.ReportId == jobId && !r.IsRead, cancellationToken);

            static string Norm(string? s) => System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"\s+", " ");

            var input = checkpoints.Select(c =>
            {
                photos.TryGetValue(c.Id, out var p);
                latestAi.TryGetValue(c.Id, out var ai);
                return new ReportQualityCheck.CheckpointInput
                {
                    Id = c.Id,
                    AreaId = c.IhmAreaId,
                    AreaName = c.AreaName,
                    SourceRowNumber = c.SourceRowNumber,
                    SampleNo = c.Sample_No,
                    SamplingCheck = c.SamplingCheck,
                    VisualCheck = c.VisualCheck,
                    EquipmentName = c.EquipmentName,
                    Component = c.Component,
                    Location = c.Location,
                    HazardousMaterial = c.HazardousMaterial,
                    CheckResult = c.CheckResult,
                    QuantityUnitKg = c.QuantityUnitKg,
                    QuantityNo = c.QuantityNo,
                    QuantityTotalKg = c.QuantityTotalKg,
                    Remarks = c.Remarks,
                    LocationRemarks = c.LocationRemarks,
                    IsDone = c.AuditStatus == IhmCheckpointAuditStatus.Done,
                    PhotoCount = p?.Count ?? 0,
                    PhotosTickedForReport = p?.Ticked ?? 0,
                    MarkerCount = markers.TryGetValue(c.Id, out var m) ? m : 0,
                    AiFollowUpWithoutRecommendation = ai is not null
                        && ai.RequiresFollowUp
                        && string.IsNullOrWhiteSpace(ai.Recommendation)
                        && Norm(ai.SuggestedRemarks) == Norm(c.Remarks),
                };
            }).ToList();

            return Ok(ReportQualityCheck.Run(input, unreadClientRemarks, areas));
        }
    }
}
