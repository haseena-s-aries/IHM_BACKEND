using System.Net;
using System.Text;
using System.Text.Json;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Turns a search question ("Show all vessels with open corrosion
    /// recommendations") into search filters with Gemini. The AI never sees
    /// or queries the database; the backend runs the search with the filters.
    /// </summary>
    public class GeminiSearchParser
    {
        private readonly HttpClient _http;
        private readonly IConfiguration _config;
        private readonly ILogger<GeminiSearchParser> _logger;

        public GeminiSearchParser(HttpClient http, IConfiguration config, ILogger<GeminiSearchParser> logger)
        {
            _http = http;
            _config = config;
            _logger = logger;
        }

        public string Model => string.IsNullOrWhiteSpace(_config["Gemini:Model"]) ? "gemini-2.5-flash" : _config["Gemini:Model"]!.Trim();
        private string ApiKey => (_config["Gemini:ApiKey"] ?? "").Trim();
        public bool IsConfigured => ApiKey.Length > 0;

        private const string SystemPrompt =
            "You convert a user's question about ship IHM (Inventory of Hazardous Materials) survey reports into search filters. " +
            "The question can be in any language, including Malayalam written in English letters (e.g. 'corrosion ulla vessels' = vessels with corrosion). " +
            "Data that can be searched: vessels and survey jobs; checkpoints (equipment, component, location, area, hazardous material, " +
            "result of check, surveyor remarks); approved recommendations (action, priority High/Medium/Low, follow-up needed); " +
            "and pending actions (internal to-dos such as checkpoints not marked on the layout, missing photos, missing quantities). " +
            "Fill only what the question asks; use an empty string for anything not asked (allowed values: result found/notFound/below/empty; priority High/Medium/Low; followUp yes/no; sampleType S/V). Never invent vessel names or numbers. " +
            "target: 'recommendations' when asking about recommendations, actions to take, priorities or open/follow-up items; " +
            "'pending' for pending actions, missing or incomplete survey work; 'reports' when only asking for vessels, jobs or reports " +
            "with no condition on checkpoints; otherwise 'checkpoints'. " +
            "keywords: up to 4 short English words for defects, equipment or parts (e.g. corrosion, leak, crack, battery, ladder); " +
            "do not put the material, vessel, area, priority or words like show/vessel/report here. " +
            "material: a hazardous material in English (Asbestos, PCB, ODS, TBT, PFOS, HBCDD, Lead, Mercury, Cadmium, Chromium, Radioactive). " +
            "result: 'found' (material present/contained/above threshold), 'notFound', 'below' (below threshold), or 'empty' (no result yet). " +
            "When a material is asked about without saying it is absent, use result 'found'. " +
            "priority: High, Medium or Low. followUp: 'yes' for open recommendations or follow-up needed, 'no' for closed/no follow-up. " +
            "vessel: vessel name or 7-digit IMO number if given. jobNumber: if given. area: area or location (e.g. engine room, accommodation). " +
            "sampleType: 'S' for samples, 'V' for visual checks. " +
            "pendingType (only for pending actions, else empty): notMarked (checkpoints not marked on the layout), noLayout (areas with no layout uploaded), " +
            "noPhoto (missing or unticked photos), noQuantity (missing quantity), sampleNumber (missing or duplicate sample/visual number), " +
            "notDecided (sample or visual not decided), noResult (result of check missing), remarks (remarks missing or vague). " +
            "When pendingType is set, leave keywords empty. " +
            "emptyField: 'remarks' or 'locationRemarks' when asking for checkpoints whose remarks or location (site) remarks are empty; " +
            "then use target checkpoints and no pendingType (pendingType remarks is only for vague remarks). " +
            "Sample or visual words (e.g. 'visual without photos') go in sampleType, also for pending actions. " +
            "from/to: survey date range as yyyy-MM-dd, using today's date for words " +
            "like last month or this year.";

        private static readonly object Schema = new
        {
            type = "OBJECT",
            properties = new
            {
                target = new { type = "STRING", @enum = new[] { "checkpoints", "recommendations", "pending", "reports" } },
                keywords = new { type = "ARRAY", items = new { type = "STRING" } },
                material = new { type = "STRING" },
                result = new { type = "STRING" },
                priority = new { type = "STRING" },
                followUp = new { type = "STRING" },
                vessel = new { type = "STRING" },
                jobNumber = new { type = "STRING" },
                area = new { type = "STRING" },
                sampleType = new { type = "STRING" },
                pendingType = new { type = "STRING" },
                emptyField = new { type = "STRING" },
                from = new { type = "STRING" },
                to = new { type = "STRING" },
            },
            required = new[] { "target", "keywords", "material", "result", "priority", "followUp", "vessel", "jobNumber", "area", "sampleType", "pendingType", "emptyField", "from", "to" },
        };

        public async Task<ReportSearch.Filters> ParseAsync(string question, DateTime today, CancellationToken ct)
        {
            if (!IsConfigured)
                throw new RemarkSuggestionUnavailableException("The AI search is not set up on the server yet (the Gemini API key is missing).");

            var generationConfig = new Dictionary<string, object>
            {
                ["temperature"] = 0.0,
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = Schema,
            };
            var budget = int.TryParse(_config["Gemini:ThinkingBudget"], out var b) ? b : 0;
            if (budget >= 0) generationConfig["thinkingConfig"] = new { thinkingBudget = budget };

            var body = new
            {
                systemInstruction = new { parts = new[] { new { text = SystemPrompt } } },
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new[] { new { text = $"Today: {today:yyyy-MM-dd}\nQuestion: {question}" } },
                    },
                },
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
                _logger.LogWarning("Gemini search parse failed: {Status} {Body}", (int)response.StatusCode,
                    text.Length > 500 ? text[..500] : text);
                throw new RemarkSuggestionUnavailableException(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => "The AI search limit has been reached for now.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The Gemini API key on the server is not valid.",
                    _ => "The AI search is not available right now.",
                });
            }

            using var doc = JsonDocument.Parse(text);
            var answer = doc.RootElement.TryGetProperty("candidates", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0
                && c[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array
                ? string.Concat(parts.EnumerateArray()
                    .Where(p => p.TryGetProperty("text", out _))
                    .Select(p => p.GetProperty("text").GetString()))
                : "";
            if (string.IsNullOrWhiteSpace(answer))
                throw new RemarkSuggestionUnavailableException("The AI search returned no answer.");

            using var parsed = JsonDocument.Parse(answer);
            var root = parsed.RootElement;
            string? Str(string name) =>
                root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString())
                    ? p.GetString()!.Trim() : null;
            var keywords = root.TryGetProperty("keywords", out var k) && k.ValueKind == JsonValueKind.Array
                ? k.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList()
                : new List<string>();
            var follow = Str("followUp")?.ToLowerInvariant();

            return ReportSearch.Normalize(new ReportSearch.Filters
            {
                Target = Str("target") ?? "checkpoints",
                Keywords = keywords,
                Material = Str("material"),
                Result = Str("result"),
                Priority = Str("priority"),
                FollowUp = follow == "yes" ? true : follow == "no" ? false : null,
                Vessel = Str("vessel"),
                JobNumber = Str("jobNumber"),
                Area = Str("area"),
                SampleType = Str("sampleType"),
                PendingType = Str("pendingType"),
                EmptyField = Str("emptyField"),
                From = Str("from"),
                To = Str("to"),
            });
        }
    }
}
