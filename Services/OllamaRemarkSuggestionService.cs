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
            _keepAlive = configuration["Ollama:KeepAlive"] is { Length: > 0 } keepAlive ? keepAlive : "24h";
        }

        private readonly string _keepAlive;

        public string Model => _model;

        /// <summary>
        /// Loads the model into memory (no answer is generated), so the first
        /// surveyor does not wait for the model to load. Safe to call any time.
        /// </summary>
        public async Task WarmUpAsync(CancellationToken cancellationToken)
        {
            var body = JsonSerializer.Serialize(new { model = _model, keep_alive = _keepAlive });
            using var payload = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync("api/generate", payload, cancellationToken);
            _logger.LogInformation("Ollama warm-up for {Model}: {Status}", _model, (int)response.StatusCode);
        }

        /// <summary>
        /// One chat request that must answer with JSON matching <paramref name="schema"/>.
        /// Returns the JSON text. Used by other AI features (e.g. report summary).
        /// </summary>
        public async Task<string> ChatJsonAsync(string system, string user, object schema, int maxTokens,
            CancellationToken cancellationToken)
        {
            var body = new
            {
                model = _model,
                stream = false,
                keep_alive = _keepAlive,
                format = schema,
                options = new { temperature = 0.1, num_ctx = 2048, num_predict = maxTokens },
                messages = new object[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user },
                },
            };
            using var payload = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync("api/chat", payload, cancellationToken);
            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Ollama returned {Status}: {Body}", (int)response.StatusCode, raw);
                throw new RemarkSuggestionUnavailableException("The AI service returned an error.");
            }
            return JsonDocument.Parse(raw).RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
        }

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
                // Keep the model in memory between requests; reloading it is
                // the slowest part on a server without a GPU.
                keep_alive = _keepAlive,
                format = OutputSchema,
                // Short answers and a small context keep CPU-only servers fast.
                options = new { temperature = 0.1, num_ctx = 2048, num_predict = 400 },
                messages = new object[]
                {
                    new { role = "system", content = SystemPrompt },
                    new { role = "user", content = BuildUserMessage(request, RemarkTextRules.Expand(remarks), RemarkTextRules.Expand(locationRemarks)) },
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
            // Work on the surveyor's own text with abbreviations expanded.
            var r = RemarkTextRules.Expand(remarks);
            var l = RemarkTextRules.Expand(locationRemarks);

            // Fixed rules decide what moves between the boxes; the AI only
            // supplies wording. A finding in Location Remarks always moves to
            // Remarks; a location-only part of Remarks moves to Location Remarks.
            var (locationParts, issuesInLocation) = RemarkTextRules.SplitLocationRemarks(l);
            var (findingParts, locationInRemarks) = RemarkTextRules.SplitRemarks(r);

            var movedToRemarks = string.Join(", ", issuesInLocation);
            var movedToLocation = string.Join(", ", locationInRemarks);

            var locationSource = string.Join(", ", locationParts.Concat(locationInRemarks.Select(RemarkTextRules.LocationPhrase)));
            var findingSource = string.Join(". ", findingParts.Concat(issuesInLocation));

            // ---- Location Remarks ----
            var suggestedLocation = "";
            if (locationSource.Length > 0)
            {
                var aiLocation = RemarkTextRules.Expand(Clean(ai.LocationText));
                var aiIsComplete = aiLocation.Length > 0
                    && RemarkTextRules.Coverage(locationSource, aiLocation) >= 0.99
                    && !RemarkTextRules.AddsFacts(locationSource, aiLocation)
                    && issuesInLocation.All(issue => RemarkTextRules.Coverage(issue, aiLocation) < 0.5);
                suggestedLocation = Sentence(aiIsComplete ? aiLocation : locationSource);
            }

            // ---- Remarks ----
            var suggestedRemarks = "";
            var recommendation = "";
            var observation = "";
            var condition = "";
            if (findingSource.Length > 0)
            {
                var aiObservation = Sentence(RemarkTextRules.Expand(Clean(ai.Observation)));
                var aiCondition = Sentence(RemarkTextRules.Expand(Clean(ai.Condition)));
                if (RemarkTextRules.IsFiller(aiObservation)) aiObservation = "";
                if (RemarkTextRules.IsFiller(aiCondition)) aiCondition = "";
                // A condition that only repeats the observation adds nothing.
                if (aiCondition.Length > 0 && aiObservation.Length > 0
                    && RemarkTextRules.Coverage(aiCondition, aiObservation) >= 0.9)
                    aiCondition = "";
                var aiText = string.Join(" ", new[] { aiObservation, aiCondition }.Where(x => x.Length > 0));
                if (aiText.Length == 0 || RemarkTextRules.AddsFacts(findingSource, aiText))
                {
                    aiText = "";
                    aiObservation = "";
                    aiCondition = "";
                }

                // Put back every part the AI left out, in the surveyor's order.
                var parts = findingParts.Concat(issuesInLocation).ToList();
                var missingParts = parts.Where(part => RemarkTextRules.Coverage(part, aiText) < 0.8).ToList();
                // If the AI reworded a part but lost a detail of it (a number,
                // a code like S03), putting the part back would say the same
                // thing twice. Use the surveyor's own parts instead.
                if (aiText.Length > 0 && missingParts.Any(part => RemarkTextRules.Coverage(part, aiText) >= 0.4))
                {
                    aiText = "";
                    aiObservation = "";
                    aiCondition = "";
                    missingParts = parts;
                }
                var missing = missingParts.Select(Sentence).ToList();
                suggestedRemarks = string.Join(" ", missing.Concat(new[] { aiText }).Where(x => x.Length > 0));

                // The labelled lines are exactly the parts of the Remarks
                // suggestion: observation (incl. anything put back), condition,
                // recommendation.
                observation = string.Join(" ", missing.Concat(new[] { aiObservation }).Where(x => x.Length > 0));
                condition = aiCondition;

                recommendation = Sentence(RemarkTextRules.Expand(Clean(ai.Recommendation)));
                if (recommendation.Length > 0 && !RemarkTextRules.AddsFacts(findingSource, recommendation)
                    && RemarkTextRules.HasDefect(findingSource))
                {
                    suggestedRemarks = $"{suggestedRemarks} {recommendation}".Trim();
                }
                else
                {
                    recommendation = "";
                }
            }

            var hasDefect = RemarkTextRules.HasDefect(findingSource);
            var severity = ai.Severity is "Low" or "Medium" or "High" ? ai.Severity : "None";
            if (!hasDefect) severity = "None";
            else if (severity == "None") severity = "Low";

            var detailSource = $"{locationSource} {l}";
            return new RemarkSuggestionResponse
            {
                SuggestedRemarks = suggestedRemarks,
                SuggestedLocationRemarks = suggestedLocation,
                MovedToRemarks = movedToRemarks,
                MovedToLocationRemarks = movedToLocation,
                // Detail fields: read from the text where possible, and a
                // model-filled value only when its words are in the text.
                Location = suggestedLocation.Length > 0
                    ? new LocationDetails
                    {
                        Area = RemarkTextRules.Supported(ai.Area ?? "", detailSource),
                        Side = RemarkTextRules.Side(locationSource),
                        NearReference = RemarkTextRules.RemoveFrame(
                            RemarkTextRules.Supported(RemarkTextRules.Expand(ai.NearReference ?? ""), detailSource)),
                        Frame = RemarkTextRules.Frame(locationSource),
                    }
                    : new LocationDetails(),
                Finding = suggestedRemarks.Length > 0
                    ? new FindingDetails
                    {
                        Observation = observation,
                        Condition = condition,
                        Severity = severity,
                        Recommendation = recommendation,
                        RequiresFollowUp = hasDefect,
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
            - Keep every detail the surveyor wrote (every item, number, door, rack, cabinet, "ok",
              "no damage"). Only fix spelling, grammar and abbreviations.

            Example 1
            remarks: door gasket ok
            location_remarks: inner bottom storage compartment watertight door port side near ladder, paint peeling on door
            -> observation "Door gasket OK. Paint peeling on the door.", condition "",
               locationText "Inner bottom storage compartment, watertight door, port side, near the ladder.",
               issueFoundInLocation "paint peeling on door", locationFoundInRemarks "".

            Example 2
            remarks: insulation around boiler is intact no damage seen
            location_remarks: auxiliary room starboard side near boiler frame 32
            -> observation "Insulation around the boiler is intact; no damage seen.", severity "None",
               locationText "Auxiliary room, starboard side, near the boiler, frame 32.",
               issueFoundInLocation "", locationFoundInRemarks "".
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
        /// <summary>Input language when the text was translated to English first (e.g. "Malayalam").</summary>
        public string TranslatedFrom { get; set; } = "";
        /// <summary>Note for the surveyor (e.g. part of a translation left out for safety).</summary>
        public string Notice { get; set; } = "";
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
