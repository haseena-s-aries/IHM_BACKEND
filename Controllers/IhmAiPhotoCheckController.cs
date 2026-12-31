using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Survey_Certification_App.Data;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// AI check of a checkpoint's photos for visible defects. Read-only:
    /// nothing is saved; the surveyor confirms and writes the remark.
    /// </summary>
    [Route("api/ihm-survey/checkpoints/{checkpointId:int}/ai-photo-check")]
    [ApiController]
    public class IhmAiPhotoCheckController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IWebHostEnvironment _env;
        private readonly GeminiPhotoCheckService _checker;
        private readonly ILogger<IhmAiPhotoCheckController> _logger;

        public IhmAiPhotoCheckController(ApplicationDbContext db, IWebHostEnvironment env,
            GeminiPhotoCheckService checker, ILogger<IhmAiPhotoCheckController> logger)
        {
            _db = db;
            _env = env;
            _checker = checker;
            _logger = logger;
        }

        public sealed class PhotoCheckRequest
        {
            /// <summary>Optional: only these photos (of this checkpoint).</summary>
            public List<int>? PhotoIds { get; set; }
        }

        [HttpPost]
        public async Task<IActionResult> Check(int checkpointId, [FromBody] PhotoCheckRequest? request, CancellationToken ct)
        {
            var checkpoint = await _db.IhmCheckpoints.AsNoTracking()
                .Where(c => c.Id == checkpointId)
                .Select(c => new { c.Id, c.EquipmentName, c.Component, c.Location })
                .FirstOrDefaultAsync(ct);
            if (checkpoint == null) return NotFound("Checkpoint not found.");

            var query = _db.IhmSamplingPhotos.AsNoTracking().Where(p => p.IhmCheckpointId == checkpointId);
            if (request?.PhotoIds is { Count: > 0 } ids) query = query.Where(p => ids.Contains(p.Id));
            var photos = await query.OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.FilePath, p.AppendixThreeEditedFilePath })
                .ToListAsync(ct);
            if (photos.Count == 0) return BadRequest("This checkpoint has no uploaded photos to check.");

            var inputs = photos.Select(p => new GeminiPhotoCheckService.PhotoInput(p.Id, FullPath(
                string.IsNullOrWhiteSpace(p.AppendixThreeEditedFilePath) ? p.FilePath : p.AppendixThreeEditedFilePath!))).ToList();

            try
            {
                return Ok(await _checker.CheckAsync(inputs, new GeminiPhotoCheckService.Context
                {
                    EquipmentName = checkpoint.EquipmentName,
                    Component = checkpoint.Component,
                    Location = checkpoint.Location,
                }, ct));
            }
            catch (RemarkSuggestionUnavailableException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return StatusCode(StatusCodes.Status504GatewayTimeout, "The AI photo check took too long. Please try again.");
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Gemini is not reachable.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "AI photo check is not available right now (the server cannot reach the AI service).");
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Gemini photo check returned invalid JSON.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "The AI photo check returned an unexpected answer. Please try again.");
            }
        }

        private string FullPath(string webPath) => Path.Combine(
            _env.WebRootPath ?? "", (webPath ?? "").TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar));
    }
}
