using Microsoft.AspNetCore.Mvc;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// Survey summary page, separate from the IHM report. Everyone with access
    /// to the job can read it; clients do not see pending actions and cannot
    /// generate or change it.
    /// </summary>
    [Route("api/ihm-survey")]
    [ApiController]
    public class IhmReportSummaryController : ControllerBase
    {
        private readonly IhmReportSummaryService _summary;

        public IhmReportSummaryController(IhmReportSummaryService summary)
        {
            _summary = summary;
        }

        [HttpGet("jobs/{jobId:int}/report-summary")]
        public async Task<IActionResult> Get(int jobId, CancellationToken ct)
        {
            var job = await _summary.GetJobAsync(jobId, ct);
            if (job is null) return NotFound("Job not found.");

            var saved = await _summary.GetSavedAsync(jobId, ct);
            var canEdit = _summary.CanEdit;
            return Ok(new
            {
                job,
                canEdit,
                summary = saved is null ? null : new
                {
                    saved.KeyFindings,
                    saved.Recommendations,
                    PendingActions = canEdit ? saved.PendingActions : null,
                    saved.IsAiAssisted,
                    saved.Source,
                    saved.UpdatedAt,
                    UpdatedBy = await _summary.UserNameAsync(saved.UpdatedByUserId, ct),
                },
            });
        }

        [HttpPost("jobs/{jobId:int}/report-summary/generate")]
        public async Task<IActionResult> Generate(int jobId, CancellationToken ct)
        {
            if (!_summary.CanEdit) return Forbid();
            if (await _summary.GetJobAsync(jobId, ct) is null) return NotFound("Job not found.");
            return Ok(await _summary.GenerateAsync(jobId, ct));
        }

        public sealed class ReportSummarySaveRequest
        {
            public string? KeyFindings { get; set; }
            public string? Recommendations { get; set; }
            public string? PendingActions { get; set; }
            /// <summary>The draft as generated, when the text came from "Generate".</summary>
            public IhmReportSummaryService.ReportSummaryDraft? Generated { get; set; }
        }

        [HttpPut("jobs/{jobId:int}/report-summary")]
        public async Task<IActionResult> Save(int jobId, [FromBody] ReportSummarySaveRequest request, CancellationToken ct)
        {
            if (!_summary.CanEdit) return Forbid();
            if (await _summary.GetJobAsync(jobId, ct) is null) return NotFound("Job not found.");
            if (string.IsNullOrWhiteSpace(request.KeyFindings) && string.IsNullOrWhiteSpace(request.Recommendations))
                return BadRequest("Write the key findings or recommendations first.");
            var row = await _summary.SaveAsync(jobId, request.KeyFindings, request.Recommendations, request.PendingActions, request.Generated, ct);
            return Ok(new { row.UpdatedAt, row.IsAiAssisted });
        }

        [HttpGet("jobs/{jobId:int}/report-summary/pdf")]
        public async Task<IActionResult> Pdf(int jobId, CancellationToken ct)
        {
            var job = await _summary.GetJobAsync(jobId, ct);
            if (job is null) return NotFound("Job not found.");
            var saved = await _summary.GetSavedAsync(jobId, ct);
            if (saved is null) return NotFound("No summary has been saved for this job yet.");
            var reviewedBy = await _summary.UserNameAsync(saved.UpdatedByUserId, ct);
            var bytes = _summary.BuildPdf(job, saved, reviewedBy, includePending: _summary.CanEdit);
            var name = $"IHM_Summary_{(string.IsNullOrWhiteSpace(job.JobNumber) ? job.Id.ToString() : job.JobNumber)}.pdf";
            name = string.Concat(name.Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_'));
            return File(bytes, "application/pdf", name);
        }
    }
}
