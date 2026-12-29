using Microsoft.AspNetCore.Mvc;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// Checkpoint recommendation: AI draft (not saved), then the surveyor
    /// reviews, edits and approves it. Clients cannot suggest or change it.
    /// </summary>
    [Route("api/ihm-survey")]
    [ApiController]
    public class IhmRecommendationController : ControllerBase
    {
        private readonly IhmRecommendationService _service;
        private readonly ILogger<IhmRecommendationController> _logger;

        public IhmRecommendationController(IhmRecommendationService service, ILogger<IhmRecommendationController> logger)
        {
            _service = service;
            _logger = logger;
        }

        public sealed class RecommendationSuggestRequest
        {
            public string? Remarks { get; set; }
            public string? LocationRemarks { get; set; }
        }

        [HttpPost("checkpoints/{checkpointId:int}/recommendation/suggest")]
        public async Task<IActionResult> Suggest(int checkpointId, [FromBody] RecommendationSuggestRequest? request, CancellationToken ct)
        {
            if (!_service.CanEdit) return Forbid();
            try
            {
                var result = await _service.SuggestAsync(checkpointId, request?.Remarks, request?.LocationRemarks, ct);
                return result is null ? NotFound("Checkpoint not found.") : Ok(result);
            }
            catch (RemarkSuggestionUnavailableException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return StatusCode(StatusCodes.Status504GatewayTimeout, "The AI suggestion took too long. Please try again, or write the recommendation yourself.");
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
            {
                _logger.LogWarning(ex, "AI recommendation unavailable");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "AI suggestions are not available right now. You can still write the recommendation yourself.");
            }
        }

        [HttpGet("checkpoints/{checkpointId:int}/recommendation")]
        public async Task<IActionResult> Get(int checkpointId, CancellationToken ct)
        {
            if (!await _service.CanAccessCheckpointAsync(checkpointId, ct)) return NotFound("Checkpoint not found.");
            return Ok(new { canEdit = _service.CanEdit, recommendation = await _service.GetAsync(checkpointId, ct) });
        }

        [HttpGet("jobs/{jobId:int}/recommendations")]
        public async Task<IActionResult> GetForJob(int jobId, CancellationToken ct)
        {
            if (!await _service.CanAccessJobAsync(jobId, ct)) return NotFound("Job not found.");
            return Ok(await _service.GetForJobAsync(jobId, ct));
        }

        [HttpPut("checkpoints/{checkpointId:int}/recommendation")]
        public async Task<IActionResult> Save(int checkpointId, [FromBody] IhmRecommendationService.RecommendationSaveRequest request, CancellationToken ct)
        {
            if (!_service.CanEdit) return Forbid();
            var (dto, error) = await _service.SaveAsync(checkpointId, request, ct);
            if (error is not null) return BadRequest(error);
            return dto is null ? NotFound("Checkpoint not found.") : Ok(dto);
        }

        [HttpDelete("checkpoints/{checkpointId:int}/recommendation")]
        public async Task<IActionResult> Delete(int checkpointId, CancellationToken ct)
        {
            if (!_service.CanEdit) return Forbid();
            var result = await _service.DeleteAsync(checkpointId, ct);
            return result is null ? NotFound("Checkpoint not found.") : Ok(new { deleted = result.Value });
        }
    }
}
