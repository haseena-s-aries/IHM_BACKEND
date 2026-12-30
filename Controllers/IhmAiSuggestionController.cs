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
        private readonly GeminiTranslationService _translator;
        private readonly ILogger<IhmAiSuggestionController> _logger;

        public IhmAiSuggestionController(
            OllamaRemarkSuggestionService suggestions,
            GeminiTranslationService translator,
            ILogger<IhmAiSuggestionController> logger)
        {
            _suggestions = suggestions;
            _translator = translator;
            _logger = logger;
        }

        /// <summary>
        /// Translation used by the AI suggestion. Null when the text is already
        /// English, translation is not set up, or it fails (the suggestion then
        /// works on the original text, as before).
        /// </summary>
        private async Task<GeminiTranslationService.TranslateResult?> TryTranslateAsync(
            RemarkSuggestionRequest request, CancellationToken cancellationToken)
        {
            if (!_translator.IsConfigured) return null;
            try
            {
                var t = await _translator.TranslateAsync(new GeminiTranslationService.TranslateRequest
                {
                    Remarks = request.Remarks,
                    LocationRemarks = request.LocationRemarks,
                }, cancellationToken);
                if (t.IsEnglish && string.IsNullOrWhiteSpace(t.Message)) return null;
                if (string.IsNullOrWhiteSpace(t.TranslatedRemarks) && string.IsNullOrWhiteSpace(t.TranslatedLocationRemarks)
                    && string.IsNullOrWhiteSpace(t.Message)) return null;
                return t;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Translation before the AI suggestion failed; using the original text.");
                return null;
            }
        }

        /// <summary>Translates Remarks / Location Remarks from any language to professional English.</summary>
        [HttpPost("remark-translate")]
        public async Task<IActionResult> TranslateRemarks(
            [FromBody] GeminiTranslationService.TranslateRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Remarks) &&
                string.IsNullOrWhiteSpace(request.LocationRemarks))
            {
                return BadRequest("Type or speak something in Remarks or Site Remarks first.");
            }
            if ((request.Remarks?.Length ?? 0) + (request.LocationRemarks?.Length ?? 0) > 4000)
            {
                return BadRequest("The text is too long to translate at once.");
            }

            try
            {
                return Ok(await _translator.TranslateAsync(request, cancellationToken));
            }
            catch (RemarkSuggestionUnavailableException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return StatusCode(StatusCodes.Status504GatewayTimeout,
                    "The translation took too long. Please try again.");
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Gemini is not reachable.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "Translation is not available right now (the server cannot reach the translation service).");
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Gemini returned an answer that is not valid JSON.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "The translation service returned an unexpected answer. Please try again.");
            }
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

            // Text in another language (also e.g. Malayalam in English letters) is
            // translated to English first, then tidied up as usual.
            var translation = await TryTranslateAsync(request, cancellationToken);
            var originalRemarks = request.Remarks;
            var originalLocation = request.LocationRemarks;
            if (translation != null)
            {
                if (!string.IsNullOrWhiteSpace(translation.TranslatedRemarks)) request.Remarks = translation.TranslatedRemarks;
                if (!string.IsNullOrWhiteSpace(translation.TranslatedLocationRemarks)) request.LocationRemarks = translation.TranslatedLocationRemarks;
            }

            try
            {
                var result = await _suggestions.SuggestAsync(request, cancellationToken);
                if (translation != null)
                {
                    result.TranslatedFrom = translation.Language;
                    result.Notice = translation.Message ?? "";
                    result.Model = string.IsNullOrWhiteSpace(result.Model)
                        ? translation.Model
                        : $"{translation.Model} + {result.Model}";
                }
                return Ok(result);
            }
            catch (Exception ex) when (translation != null &&
                ex is RemarkSuggestionUnavailableException or HttpRequestException or System.Text.Json.JsonException
                    or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // The tidy-up is not available, but the translation is: show it.
                _logger.LogWarning(ex, "AI tidy-up failed after translation; returning the translation only.");
                return Ok(new RemarkSuggestionResponse
                {
                    SuggestedRemarks = string.IsNullOrWhiteSpace(originalRemarks) ? "" : translation.TranslatedRemarks,
                    SuggestedLocationRemarks = string.IsNullOrWhiteSpace(originalLocation) ? "" : translation.TranslatedLocationRemarks,
                    TranslatedFrom = translation.Language,
                    Notice = string.Join(" ", new[] { translation.Message,
                        "The AI tidy-up is not available right now, so this is the English translation only." }
                        .Where(m => !string.IsNullOrWhiteSpace(m))),
                    Model = translation.Model,
                });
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
