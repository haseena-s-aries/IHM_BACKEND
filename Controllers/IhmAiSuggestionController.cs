using Microsoft.AspNetCore.Mvc;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// AI suggestions for checkpoint Remarks and Location Remarks.
    /// Read-only: it never saves a checkpoint. The app or website shows the
    /// suggestion and the surveyor chooses whether to use it.
    /// </summary>
    [Route("api/ihm-survey/ai")]
    [ApiController]
    public class IhmAiSuggestionController : ControllerBase
    {
        private readonly OllamaRemarkSuggestionService _suggestions;
        private readonly ILogger<IhmAiSuggestionController> _logger;

        public IhmAiSuggestionController(
            OllamaRemarkSuggestionService suggestions,
            ILogger<IhmAiSuggestionController> logger)
        {
            _suggestions = suggestions;
            _logger = logger;
        }

        [HttpPost("remark-suggestion")]
        public async Task<IActionResult> SuggestRemarks(
            [FromBody] RemarkSuggestionRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Remarks) &&
                string.IsNullOrWhiteSpace(request.LocationRemarks))
            {
                return BadRequest("Type something in Remarks or Location Remarks first.");
            }

            try
            {
                return Ok(await _suggestions.SuggestAsync(request, cancellationToken));
            }
            catch (RemarkSuggestionUnavailableException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return StatusCode(StatusCodes.Status504GatewayTimeout,
                    "The AI suggestion took too long. Please try again.");
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Ollama is not reachable.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "AI suggestions are not available right now (the AI service is not running on the server).");
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Ollama returned an answer that is not valid JSON.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "The AI service returned an unexpected answer. Please try again.");
            }
        }
    }
}
