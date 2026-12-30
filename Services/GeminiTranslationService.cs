using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Translates checkpoint remarks written or spoken in any language
    /// (including Malayalam typed in English letters, e.g. "Ladder-il rust undu")
    /// into professional English, using the Google Gemini API.
    /// Read-only: nothing is saved; the surveyor chooses whether to use it.
    /// Configuration: Gemini:ApiKey (server settings only), Gemini:Model,
    /// Gemini:TimeoutSeconds, Gemini:ThinkingBudget.
    /// </summary>
    public class GeminiTranslationService
    {
        private readonly HttpClient _http;
        private readonly IConfiguration _config;
        private readonly ILogger<GeminiTranslationService> _logger;

        public GeminiTranslationService(HttpClient http, IConfiguration config, ILogger<GeminiTranslationService> logger)
        {
            _http = http;
            _config = config;
            _logger = logger;
        }

        public string Model => string.IsNullOrWhiteSpace(_config["Gemini:Model"]) ? "gemini-2.5-flash" : _config["Gemini:Model"]!.Trim();
        private string ApiKey => (_config["Gemini:ApiKey"] ?? "").Trim();
        public bool IsConfigured => ApiKey.Length > 0;

        public sealed class TranslateRequest
        {
            public string? Remarks { get; set; }
            public string? LocationRemarks { get; set; }
        }

        public sealed class TranslateResult
        {
            /// <summary>Input language in English, e.g. "Malayalam".</summary>
            public string Language { get; set; } = "";
            public bool IsEnglish { get; set; }
            public string TranslatedRemarks { get; set; } = "";
            public string TranslatedLocationRemarks { get; set; } = "";
            /// <summary>Set when a translation was left out for safety.</summary>
            public string? Message { get; set; }
            public string Model { get; set; } = "";
        }

        private const string SystemPrompt =
            "You translate ship survey remarks written by surveyors into clear, professional English. " +
            "The input can be in any language or script, and often in a language written with English letters " +
            "(for example Malayalam: 'Ladder-il rust undu' = 'Rust/corrosion was observed on the ladder.'; " +
            "'paint poyi' = paint peeled off; 'leak und' = leaking; 'pottiyittund' = cracked/broken). It can also mix English words. " +
            "Rules: translate the meaning faithfully and completely; write short professional survey sentences; " +
            "keep every number, unit, frame number, equipment name, abbreviation and location exactly as written; " +
            "never add a hazardous material, number, measurement, location, part or cause that is not in the input; " +
            "if a field is empty, return an empty string for it. " +
            "language: the input language in English (e.g. Malayalam, Hindi, Tamil, Arabic); use English if it is already English. " +
            "isEnglish: true only when the input is already English.";

        private static readonly object Schema = new
        {
            type = "OBJECT",
            properties = new
            {
                language = new { type = "STRING" },
                isEnglish = new { type = "BOOLEAN" },
                remarks = new { type = "STRING" },
                locationRemarks = new { type = "STRING" },
            },
            required = new[] { "language", "isEnglish", "remarks", "locationRemarks" },
        };

        public async Task<TranslateResult> TranslateAsync(TranslateRequest request, CancellationToken ct)
        {
            if (!IsConfigured)
                throw new RemarkSuggestionUnavailableException(
                    "Translation is not set up on the server yet (the Gemini API key is missing).");

            var remarks = Clean(request.Remarks);
            var location = Clean(request.LocationRemarks);
            var user = $"Remarks:\n{(remarks.Length == 0 ? "(empty)" : remarks)}\n\nLocation remarks:\n{(location.Length == 0 ? "(empty)" : location)}";

            var generationConfig = new Dictionary<string, object>
            {
                ["temperature"] = 0.1,
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = Schema,
            };
            // 0 = no "thinking" (fastest). Set Gemini:ThinkingBudget to -1 to leave the model default.
            var budget = int.TryParse(_config["Gemini:ThinkingBudget"], out var b) ? b : 0;
            if (budget >= 0) generationConfig["thinkingConfig"] = new { thinkingBudget = budget };

            var body = new
            {
                systemInstruction = new { parts = new[] { new { text = SystemPrompt } } },
                contents = new[] { new { role = "user", parts = new[] { new { text = user } } } },
                generationConfig,
            };

            using var message = new HttpRequestMessage(HttpMethod.Post, $"v1beta/models/{Uri.EscapeDataString(Model)}:generateContent")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            message.Headers.Add("x-goog-api-key", ApiKey);

            using var response = await _http.SendAsync(message, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Gemini translation failed: {Status} {Body}", (int)response.StatusCode,
                    text.Length > 500 ? text[..500] : text);
                throw new RemarkSuggestionUnavailableException(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => "The translation limit has been reached for now. Please try again in a few minutes.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        "Translation is not available: the Gemini API key on the server is not valid.",
                    HttpStatusCode.BadRequest when text.Contains("API key", StringComparison.OrdinalIgnoreCase) =>
                        "Translation is not available: the Gemini API key on the server is not valid.",
                    _ => "Translation is not available right now. Please try again.",
                });
            }

            using var doc = JsonDocument.Parse(text);
            var answer = ExtractText(doc.RootElement);
            if (string.IsNullOrWhiteSpace(answer))
                throw new RemarkSuggestionUnavailableException("The translation service returned no answer. Please try again.");

            using var parsed = JsonDocument.Parse(answer);
            var root = parsed.RootElement;
            string Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? Clean(p.GetString()) : "";
            var isEnglish = root.TryGetProperty("isEnglish", out var e) && e.ValueKind == JsonValueKind.True;

            var result = new TranslateResult
            {
                Language = Str("language"),
                IsEnglish = isEnglish,
                Model = Model,
            };
            var dropped = new List<string>();
            result.TranslatedRemarks = Safe(remarks, Str("remarks"), "Remarks", dropped);
            result.TranslatedLocationRemarks = Safe(location, Str("locationRemarks"), "Site Remarks", dropped);
            if (dropped.Count > 0)
                result.Message = $"The {string.Join(" and ", dropped)} translation added details that are not in your text, so it is not shown. Please check and type it yourself.";
            return result;
        }

        private static string? ExtractText(JsonElement root)
        {
            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array) return null;
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (!candidate.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts)) continue;
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                    if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) sb.Append(t.GetString());
                if (sb.Length > 0) return sb.ToString();
            }
            return null;
        }

        private static readonly Regex Number = new(@"\d+(?:[.,]\d+)?", RegexOptions.Compiled);
        private static readonly Regex Latin = new(@"^[\x00-\x7F\u00A0-\u024F\s]*$", RegexOptions.Compiled);
        private static readonly string[] Hazards =
        {
            "asbestos", "pcb", "polychlorinated", "mercury", "lead", "cadmium", "chromium", "ods", "ozone", "cfc", "hcfc", "halon",
            "tbt", "tributyl", "pfos", "hbcdd", "sccp", "pbb", "pbde", "radioactive", "arsenic",
        };

        /// <summary>
        /// Empty when the source was empty or the translation adds a number (or,
        /// for text in English letters, a hazardous material) that the source lacks.
        /// </summary>
        public static string Safe(string source, string translated, string field, List<string> dropped)
        {
            if (source.Length == 0 || translated.Length == 0) return "";
            var srcNumbers = new HashSet<string>(Number.Matches(source).Select(m => m.Value.Replace(',', '.')));
            var addsNumber = Number.Matches(translated).Any(m => !srcNumbers.Contains(m.Value.Replace(',', '.')));
            var addsHazard = false;
            if (Latin.IsMatch(source))
            {
                var src = source.ToLowerInvariant();
                var dst = translated.ToLowerInvariant();
                addsHazard = Hazards.Any(h => Regex.IsMatch(dst, $@"\b{h}\b") && !Regex.IsMatch(src, $@"\b{h}"));
            }
            if (!addsNumber && !addsHazard) return translated;
            dropped.Add(field);
            return "";
        }

        private static string Clean(string? value) => Regex.Replace((value ?? "").Trim(), @"\s+", " ");
    }
}
