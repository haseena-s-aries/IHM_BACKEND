using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Models.Survey;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// Part I listing check: read-only review of what will go into the IHM
    /// Part I tables (I-1, I-2, I-3) before the report is generated.
    /// </summary>
    [Route("api/ihm-survey")]
    [ApiController]
    public class IhmPartOneCheckController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly AccessScopeService _access;

        public IhmPartOneCheckController(ApplicationDbContext db, AccessScopeService access)
        {
            _db = db;
            _access = access;
        }

        [HttpGet("jobs/{jobId:int}/part-one-check")]
        public async Task<IActionResult> Check(int jobId, CancellationToken cancellationToken)
        {
            var canAccess = await _access
                .FilterJobs(_db.SurveyJobs.AsQueryable())
                .AnyAsync(x => x.Id == jobId && x.ModuleType == SurveyModuleType.IhmSurvey, cancellationToken);
            if (!canAccess)
                return NotFound("Job not found.");

            var checkpoints = await _db.IhmCheckpoints.AsNoTracking()
                .Where(x => x.SurveyJobId == jobId)
                .OrderBy(x => x.SourceRowNumber ?? int.MaxValue)
                .ThenBy(x => x.Id)
                .Select(x => new PartOneListingCheck.CheckpointInput
                {
                    Id = x.Id,
                    SampleNo = x.Sample_No,
                    TableType = x.TableType,
                    HazardousMaterial = x.HazardousMaterial,
                    Location = x.Location,
                    EquipmentName = x.EquipmentName,
                    Component = x.Component,
                    UnitKg = x.QuantityUnitKg,
                    QuantityNo = x.QuantityNo,
                    TotalKg = x.QuantityTotalKg,
                    SamplingCheck = x.SamplingCheck,
                    VisualCheck = x.VisualCheck,
                    CheckResult = x.CheckResult,
                })
                .ToListAsync(cancellationToken);

            var savedI2 = await _db.IhmEquipmentMachineryReportRows.AsNoTracking()
                .Where(x => x.SurveyJobId == jobId)
                .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
                .Select(x => new PartOneListingCheck.EquipmentRowInput
                {
                    CheckpointId = x.IhmCheckpointId,
                    IsHidden = x.IsHidden,
                    EquipmentName = x.EquipmentName,
                    Location = x.Location,
                    MaterialClassification = x.MaterialClassification,
                    PartsWereUsed = x.PartsWereUsed,
                    UnitKg = x.UnitKg,
                    QuantityNo = x.QuantityNo,
                    TotalKg = x.TotalKg,
                })
                .ToListAsync(cancellationToken);

            var i1 = await _db.IhmPaintCoatingSystems.AsNoTracking()
                .Where(x => x.SurveyJobId == jobId)
                .OrderBy(x => x.Id)
                .Select(x => new PartOneListingCheck.SimpleRowInput
                {
                    Name = x.NameOfPaint ?? x.ApplicationOfPaint,
                    Location = x.Location,
                    MaterialClassification = x.MaterialClassification,
                    Quantity = x.Mass,
                })
                .ToListAsync(cancellationToken);

            var i3 = await _db.IhmStructureHulls.AsNoTracking()
                .Where(x => x.SurveyJobId == jobId)
                .OrderBy(x => x.Id)
                .Select(x => new PartOneListingCheck.SimpleRowInput
                {
                    Name = x.EquipmentName ?? x.PartsWereUsed,
                    Location = x.Location,
                    MaterialClassification = x.MaterialClassification,
                    Quantity = x.ApproximateQuantity,
                })
                .ToListAsync(cancellationToken);

            return Ok(PartOneListingCheck.Run(checkpoints, savedI2, i1, i3));
        }
    }
}
