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
        private readonly IhmReportQualityService _quality;

        public IhmReportQualityController(ApplicationDbContext db, AccessScopeService access, IhmReportQualityService quality)
        {
            _db = db;
            _access = access;
            _quality = quality;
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

            return Ok(await _quality.RunAsync(jobId, cancellationToken));
        }
    }
}
