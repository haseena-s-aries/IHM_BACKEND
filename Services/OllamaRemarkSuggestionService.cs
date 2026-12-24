using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Turns a surveyor's rough Remarks / Location Remarks into a tidy,
    /// structured suggestion using a self-hosted model served by Ollama.
    /// Nothing here saves anything: the caller shows the suggestion and the
    /// surveyor decides whether to use it.
    /// </summary>
    public class OllamaRemarkSuggestionService
    {
        public const int MaxInputLength = 2000;

        private readonly HttpClient _http;
        private readonly string _model;
        private readonly ILogger<OllamaRemarkSuggestionService> _logger;

        public OllamaRemarkSuggestionService(
            HttpClient http,
            IConfiguration configuration,
            ILogger<OllamaRemarkSuggestionService> logger)
        {
            _http = http;
            _logger = logger;
            _model = configuration["Ollama:Model"] is { Length: > 0 } model ? model : "qwen2.5:3b";
        }

        public string Model => _model;

        public async Task<RemarkSuggestionResponse> SuggestAsync(
            RemarkSuggestionRequest request,
            CancellationToken cancellationToken)
        {
            var remarks = Clean(request.Remarks);
            var locationRemarks = Clean(request.LocationRemarks);

            var body = new
            {
                model = _model,
                stream = false,
                format = OutputSchema,
                options = new { temperature = 0.1 },
                messages = new object[]
                {
                    new { role = "system", content = SystemPrompt },
                    new { role = "user", content = BuildUserMessage(request, remarks, locationRemarks) },
                },
            };

            // Send a normal (non-chunked) JSON body, which every proxy accepts.
            using var payload = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync("api/chat", payload, cancellationToken);
            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Ollama returned {Status}: {Body}", (int)response.StatusCode, raw);
                throw new RemarkSuggestionUnavailableException(
                    response.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? $"The AI model '{_model}' is not installed on the server."
                        : "The AI service returned an error.");
            }

            var content = JsonDocument.Parse(raw).RootElement
                .GetProperty("message").GetProperty("content").GetString() ?? "";
            var ai = JsonSerializer.Deserialize<AiOutput>(content, JsonOptions)
                     ?? throw new RemarkSuggestionUnavailableException("The AI service returned an empty answer.");

            return Build(ai, remarks, locationRemarks, _model);
        }

        /// <summary>
        /// Builds the final suggestion and applies the safety rules in code,
        /// so a small model cannot add text that the surveyor never wrote.
        /// </summary>
        internal static RemarkSuggestionResponse Build(
            AiOutput ai, string remarks, string locationRemarks, string model)
        {
            var movedToRemarks = locationRemarks.Length > 0 ? Clean(ai.IssueFoundInLocation) : "";
            var movedToLocation = remarks.Length > 0 ? Clean(ai.LocationFoundInRemarks) : "";

            var suggestedLocation = Clean(ai.LocationText);
            // Nothing was written about the location anywhere: suggest nothing.
            if (locationRemarks.Length == 0 && movedToLocation.Length == 0)
                suggestedLocation = "";

            var findings = new[] { ai.Observation, ai.Condition, ai.Recommendation }
                .Select(Sentence)
                .Where(s => s.Length > 0)
                .ToList();
            var suggestedRemarks = string.Join(" ", findings);
            // Nothing was written about a finding anywhere: suggest nothing.
            if (remarks.Length == 0 && movedToRemarks.Length == 0)
                suggestedRemarks = "";

            var severity = ai.Severity is "Low" or "Medium" or "High" ? ai.Severity : "None";
            var hasFinding = suggestedRemarks.Length > 0;
            var hasLocation = suggestedLocation.Length > 0;

            return new RemarkSuggestionResponse
            {
                SuggestedRemarks = suggestedRemarks,
                SuggestedLocationRemarks = suggestedLocation,
                MovedToRemarks = movedToRemarks,
                MovedToLocationRemarks = movedToLocation,
                // Detail fields follow the same rule as the suggested text:
                // nothing the surveyor did not write about.
                Location = hasLocation
                    ? new LocationDetails
                    {
                        Area = Clean(ai.Area),
                        Side = Clean(ai.Side),
                        NearReference = Clean(ai.NearReference),
                        Frame = Clean(ai.Frame),
                    }
                    : new LocationDetails(),
                Finding = hasFinding
                    ? new FindingDetails
                    {
                        Observation = Sentence(ai.Observation),
                        Condition = Sentence(ai.Condition),
                        Severity = severity,
                        Recommendation = Sentence(ai.Recommendation),
                        RequiresFollowUp = ai.RequiresFollowUp,
                    }
                    : new FindingDetails(),
                Model = model,
            };
        }

        private static string BuildUserMessage(
            RemarkSuggestionRequest request, string remarks, string locationRemarks)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Checkpoint context (for spelling and terms only; do not copy it into the answer unless the surveyor's notes refer to it):");
            AppendContext(sb, "Equipment", request.EquipmentName);
            AppendContext(sb, "Component", request.Component);
            AppendContext(sb, "Checkpoint location", request.Location);
            AppendContext(sb, "Hazardous material", request.HazardousMaterial);
            sb.AppendLine();
            sb.AppendLine("<remarks>");
            sb.AppendLine(remarks.Length > 0 ? remarks : "(empty)");
            sb.AppendLine("</remarks>");
            sb.AppendLine("<location_remarks>");
            sb.AppendLine(locationRemarks.Length > 0 ? locationRemarks : "(empty)");
            sb.AppendLine("</location_remarks>");
            return sb.ToString();
        }

        private static void AppendContext(StringBuilder sb, string label, string? value)
        {
            var clean = Clean(value);
            if (clean.Length > 0)
                sb.AppendLine($"- {label}: {clean}");
        }

        private static string Clean(string? value)
        {
            var text = (value ?? "").Trim();
            if (text.Length > MaxInputLength)
                text = text[..MaxInputLength];
            return text;
        }

        private static string Sentence(string? value)
        {
            var text = Clean(value);
            if (text.Length == 0)
                return "";
            text = char.ToUpperInvariant(text[0]) + text[1..];
            return text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?') ? text : text + ".";
        }

        private const string SystemPrompt = """
            You help ship surveyors doing IHM (Inventory of Hazardous Materials) surveys
            tidy up their checkpoint notes. The surveyor writes two notes:
            - remarks: what was found (condition, damage, observations).
            - location_remarks: where it is on the ship.

            Rewrite them as short, clear, professional English. Rules:
            - Use only facts written in the notes. Never add measurements, frame numbers,
              materials, hazards, results or recommendations that the notes do not support.
            - Expand common ship abbreviations only when the meaning is clear
              (for example ER = engine room, PS = port side, SB/STBD = starboard, Fr = frame).
            - Keep the surveyor's meaning. Do not judge whether a hazardous material is present.
            - If location_remarks contains a finding or problem (for example "paint damaged",
              "leaking", "insulation broken"), put that finding text in issueFoundInLocation,
              and keep only the location part in locationText.
            - If remarks contains location details, put them in locationFoundInRemarks and
              include them in locationText.
            - Leave a field as an empty string when the notes say nothing about it.
            - severity: "None" when no problem is described, otherwise "Low", "Medium" or "High"
              based only on the words used. requiresFollowUp: true only when the notes describe
              damage, a defect or something that needs action.
            - recommendation: only a short, general next step that follows directly from the
              finding; empty when no problem is described.
            """;

        private static readonly object OutputSchema = new
        {
            type = "object",
            properties = new Dictionary<string, object>
            {
                ["locationText"] = new { type = "string" },
                ["area"] = new { type = "string" },
                ["side"] = new { type = "string" },
                ["nearReference"] = new { type = "string" },
                ["frame"] = new { type = "string" },
                ["observation"] = new { type = "string" },
                ["condition"] = new { type = "string" },
                ["severity"] = new { type = "string", @enum = new[] { "None", "Low", "Medium", "High" } },
                ["recommendation"] = new { type = "string" },
                ["requiresFollowUp"] = new { type = "boolean" },
                ["issueFoundInLocation"] = new { type = "string" },
                ["locationFoundInRemarks"] = new { type = "string" },
            },
            required = new[]
            {
                "locationText", "area", "side", "nearReference", "frame",
                "observation", "condition", "severity", "recommendation", "requiresFollowUp",
                "issueFoundInLocation", "locationFoundInRemarks",
            },
        };

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        internal sealed class AiOutput
        {
            public string? LocationText { get; set; }
            public string? Area { get; set; }
            public string? Side { get; set; }
            public string? NearReference { get; set; }
            public string? Frame { get; set; }
            public string? Observation { get; set; }
            public string? Condition { get; set; }
            public string? Severity { get; set; }
            public string? Recommendation { get; set; }
            public bool RequiresFollowUp { get; set; }
            public string? IssueFoundInLocation { get; set; }
            public string? LocationFoundInRemarks { get; set; }
        }
    }

    public class RemarkSuggestionUnavailableException : Exception
    {
        public RemarkSuggestionUnavailableException(string message) : base(message) { }
    }

    public class RemarkSuggestionRequest
    {
        public string? Remarks { get; set; }
        public string? LocationRemarks { get; set; }
        public string? EquipmentName { get; set; }
        public string? Component { get; set; }
        public string? Location { get; set; }
        public string? HazardousMaterial { get; set; }
    }

    public class RemarkSuggestionResponse
    {
        public string SuggestedRemarks { get; set; } = "";
        public string SuggestedLocationRemarks { get; set; } = "";
        /// <summary>Finding text found in Location Remarks and moved to Remarks.</summary>
        public string MovedToRemarks { get; set; } = "";
        /// <summary>Location text found in Remarks and moved to Location Remarks.</summary>
        public string MovedToLocationRemarks { get; set; } = "";
        public LocationDetails Location { get; set; } = new();
        public FindingDetails Finding { get; set; } = new();
        public string Model { get; set; } = "";
        public bool AiAssisted { get; set; } = true;
    }

    public class LocationDetails
    {
        public string Area { get; set; } = "";
        public string Side { get; set; } = "";
        public string NearReference { get; set; } = "";
        public string Frame { get; set; } = "";
    }

    public class FindingDetails
    {
        public string Observation { get; set; } = "";
        public string Condition { get; set; } = "";
        public string Severity { get; set; } = "None";
        public string Recommendation { get; set; } = "";
        public bool RequiresFollowUp { get; set; }
    }
}
