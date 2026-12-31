using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Looks at checkpoint photos with the Google Gemini API and lists possible
    /// visible defects (corrosion, paint damage, cracks, leakage, deformation,
    /// missing or damaged parts). Suggestion only: nothing is saved, and the
    /// surveyor confirms and writes the final remark.
    /// Uses Gemini:ApiKey / Gemini:VisionModel (default Gemini:Model).
    /// </summary>
    public class GeminiPhotoCheckService
    {
        public const int MaxPhotos = 10;
        private const int MaxSide = 1024;

        private readonly HttpClient _http;
        private readonly IConfiguration _config;
        private readonly ILogger<GeminiPhotoCheckService> _logger;

        public GeminiPhotoCheckService(HttpClient http, IConfiguration config, ILogger<GeminiPhotoCheckService> logger)
        {
            _http = http;
            _config = config;
            _logger = logger;
        }

        private string ApiKey => (_config["Gemini:ApiKey"] ?? "").Trim();
        public bool IsConfigured => ApiKey.Length > 0;
        public string Model
        {
            get
            {
                var m = _config["Gemini:VisionModel"];
                if (string.IsNullOrWhiteSpace(m)) m = _config["Gemini:Model"];
                return string.IsNullOrWhiteSpace(m) ? "gemini-2.5-flash" : m.Trim();
            }
        }

        public sealed record PhotoInput(int PhotoId, string FullPath);

        public sealed class Context
        {
            public string? EquipmentName { get; set; }
            public string? Component { get; set; }
            public string? Location { get; set; }
        }

        public sealed class Finding
        {
            public string Type { get; set; } = "";
            public string Area { get; set; } = "";
            public string Confidence { get; set; } = "Low";
            public string Text { get; set; } = "";
        }

        public sealed class PhotoResult
        {
            public int PhotoId { get; set; }
            public int Number { get; set; }
            public bool Usable { get; set; } = true;
            public string? UnusableReason { get; set; }
            public List<Finding> Findings { get; set; } = new();
            /// <summary>Refused because the photo did not match the checkpoint name (not an image-quality problem).</summary>
            [System.Text.Json.Serialization.JsonIgnore]
            public bool ContentMismatch { get; set; }
        }

        public sealed class CheckResult
        {
            public List<PhotoResult> Photos { get; set; } = new();
            public string Summary { get; set; } = "";
            /// <summary>Text the surveyor can add to Remarks (and edit). Empty when nothing was found.</summary>
            public string SuggestedRemark { get; set; } = "";
            public int Checked { get; set; }
            public int Skipped { get; set; }
            public string Model { get; set; } = "";
        }

        public static readonly string[] Types =
        {
            "Corrosion or rust", "Paint damage", "Crack", "Leakage", "Deformation", "Missing or damaged part",
        };

        private const string Prompt =
            "You review photos taken by a ship surveyor during an inspection. For each photo, list only defects that are clearly VISIBLE in that photo, " +
            "of these types: Corrosion or rust; Paint damage (peeling, blistering, flaking, worn coating); Crack; Leakage (oil, water, fluid stains or drips); " +
            "Deformation (bent, dented, buckled); Missing or damaged part (missing bolt, broken cover, torn insulation or lagging). " +
            "For each finding give: type (one of the list), area (where in the photo, short, e.g. 'lower ladder section', 'pipe flange on the left'), " +
            "confidence (High, Medium or Low). Do not guess what material something is made of and never name hazardous materials " +
            "(asbestos, PCB, lead, mercury, etc.). Do not report normal wear-free surfaces, shadows, reflections or dirt as defects. " +
            "Set usable=false ONLY when the image itself is too dark, too blurry or too far away to see any surface; give a short reason and no findings. " +
            "Never mark a photo unusable because it shows different equipment than the checkpoint name, shows sample bags, labels, tools or hands: " +
            "check whatever equipment and surfaces are visible. The checkpoint name is only a hint for wording and may not match the photo. " +
            "Photos are numbered in the order given, starting at 1.";

        private static readonly object Schema = new
        {
            type = "OBJECT",
            properties = new
            {
                photos = new
                {
                    type = "ARRAY",
                    items = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            number = new { type = "INTEGER" },
                            usable = new { type = "BOOLEAN" },
                            unusableReason = new { type = "STRING" },
                            findings = new
                            {
                                type = "ARRAY",
                                items = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        type = new { type = "STRING", @enum = Types },
                                        area = new { type = "STRING" },
                                        confidence = new { type = "STRING", @enum = new[] { "High", "Medium", "Low" } },
                                    },
                                    required = new[] { "type", "area", "confidence" },
                                },
                            },
                        },
                        required = new[] { "number", "usable", "findings" },
                    },
                },
            },
            required = new[] { "photos" },
        };

        public async Task<CheckResult> CheckAsync(IReadOnlyList<PhotoInput> photos, Context context, CancellationToken ct)
        {
            if (!IsConfigured)
                throw new RemarkSuggestionUnavailableException(
                    "AI photo check is not set up on the server yet (the Gemini API key is missing).");

            var parts = new List<object>();
            var sent = new List<PhotoInput>();
            var skipped = 0;
            foreach (var photo in photos.Take(MaxPhotos))
            {
                var data = await LoadJpegAsync(photo.FullPath, ct);
                if (data == null) { skipped++; continue; }
                sent.Add(photo);
                parts.Add(new { text = $"Photo {sent.Count}:" });
                parts.Add(new { inline_data = new { mime_type = "image/jpeg", data = Convert.ToBase64String(data) } });
            }
            skipped += Math.Max(0, photos.Count - MaxPhotos);
            if (sent.Count == 0)
                throw new RemarkSuggestionUnavailableException("No photo files could be read for this checkpoint.");

            var ctx = new StringBuilder("Checkpoint (for wording only):");
            if (!string.IsNullOrWhiteSpace(context.EquipmentName)) ctx.Append($" equipment: {Short(context.EquipmentName)};");
            if (!string.IsNullOrWhiteSpace(context.Component)) ctx.Append($" component: {Short(context.Component)};");
            if (!string.IsNullOrWhiteSpace(context.Location)) ctx.Append($" location: {Short(context.Location)};");
            parts.Insert(0, new { text = ctx.ToString() });

            var generationConfig = new Dictionary<string, object>
            {
                ["temperature"] = 0.1,
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = Schema,
            };
            var budget = int.TryParse(_config["Gemini:ThinkingBudget"], out var b) ? b : 0;
            if (budget >= 0) generationConfig["thinkingConfig"] = new { thinkingBudget = budget };

            var body = new
            {
                systemInstruction = new { parts = new[] { new { text = Prompt } } },
                contents = new[] { new { role = "user", parts } },
                generationConfig,
            };

            var result = await SendAsync(body, sent, ct);
            // The checkpoint name is only a hint. If the model still refused a photo
            // because it "does not show the equipment", ask again without it.
            if (result.Photos.Any(p => p.ContentMismatch))
            {
                parts.RemoveAt(0);
                var retry = await SendAsync(new
                {
                    systemInstruction = body.systemInstruction,
                    contents = new[] { new { role = "user", parts } },
                    generationConfig,
                }, sent, ct);
                for (var i = 0; i < result.Photos.Count && i < retry.Photos.Count; i++)
                    if (result.Photos[i].ContentMismatch) result.Photos[i] = retry.Photos[i];
                result = Rebuild(result);
            }
            foreach (var p in result.Photos.Where(p => p.ContentMismatch))
            {
                p.ContentMismatch = false;
                p.UnusableReason = "The AI could not check this photo. Please review it yourself.";
            }
            result = Rebuild(result);
            result.Skipped = skipped;
            result.Model = Model;
            return result;
        }

        private async Task<CheckResult> SendAsync(object body, IReadOnlyList<PhotoInput> sent, CancellationToken ct)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"v1beta/models/{Uri.EscapeDataString(Model)}:generateContent")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            message.Headers.Add("x-goog-api-key", ApiKey);
            using var response = await _http.SendAsync(message, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Gemini photo check failed: {Status} {Body}", (int)response.StatusCode, text.Length > 500 ? text[..500] : text);
                throw new RemarkSuggestionUnavailableException(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => "The AI photo check limit has been reached for now. Please try again in a few minutes.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "AI photo check is not available: the Gemini API key on the server is not valid.",
                    HttpStatusCode.BadRequest when text.Contains("API key", StringComparison.OrdinalIgnoreCase) =>
                        "AI photo check is not available: the Gemini API key on the server is not valid.",
                    _ => "AI photo check is not available right now. Please try again.",
                });
            }

            using var doc = JsonDocument.Parse(text);
            var answer = ExtractText(doc.RootElement)
                ?? throw new RemarkSuggestionUnavailableException("The AI photo check returned no answer. Please try again.");
            using var parsed = JsonDocument.Parse(answer);
            return Build(parsed.RootElement, sent);
        }

        private static readonly Regex Mismatch = new(
            @"(does not|doesn't|do not|not)\s+(show|contain|depict|match)|requested|specified|different equipment|wrong equipment|not the (equipment|checkpoint)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Hazard = new(
            @"\b(asbestos|pcb|polychlorinated|mercury|lead|cadmium|chromium|ods|cfc|hcfc|halon|tbt|tributyl|pfos|hbcdd|sccp|pbb|pbde|radioactive|arsenic|toxic|hazardous)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Turns the model answer into safe, consistent results.</summary>
        public static CheckResult Build(JsonElement root, IReadOnlyList<PhotoInput> sent)
        {
            var result = new CheckResult { Checked = sent.Count };
            var byNumber = new Dictionary<int, JsonElement>();
            if (root.TryGetProperty("photos", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var p in arr.EnumerateArray())
                    if (p.TryGetProperty("number", out var n) && n.TryGetInt32(out var num) && !byNumber.ContainsKey(num))
                        byNumber[num] = p;

            for (var i = 0; i < sent.Count; i++)
            {
                var pr = new PhotoResult { PhotoId = sent[i].PhotoId, Number = i + 1 };
                result.Photos.Add(pr);
                if (!byNumber.TryGetValue(i + 1, out var p)) continue;
                pr.Usable = !(p.TryGetProperty("usable", out var u) && u.ValueKind == JsonValueKind.False);
                if (!pr.Usable)
                {
                    var reason = Str(p, "unusableReason");
                    pr.ContentMismatch = Mismatch.IsMatch(reason);
                    pr.UnusableReason = Hazard.IsMatch(reason) || reason.Length == 0 ? "The photo is not clear enough to check." : Cap(reason);
                    continue;
                }
                if (!p.TryGetProperty("findings", out var fs) || fs.ValueKind != JsonValueKind.Array) continue;
                foreach (var f in fs.EnumerateArray())
                {
                    var type = Types.FirstOrDefault(t => string.Equals(t, Str(f, "type"), StringComparison.OrdinalIgnoreCase));
                    if (type == null) continue;
                    var area = Regex.Replace(Str(f, "area"), @"\s+", " ").Trim().TrimEnd('.');
                    if (Hazard.IsMatch(area)) area = "";
                    if (area.Length > 80) area = area[..80].Trim();
                    var conf = Str(f, "confidence") switch { "High" => "High", "Medium" => "Medium", _ => "Low" };
                    var phrase = TypePhrase(type);
                    var finding = new Finding
                    {
                        Type = type,
                        Area = area,
                        Confidence = conf,
                        Text = area.Length > 0 ? $"Possible {phrase} detected on the {LowerFirst(area)}." : $"Possible {phrase} detected.",
                    };
                    pr.Findings.Add(finding);
                }
            }

            return Rebuild(result);
        }

        /// <summary>Summary and suggested remark from the per-photo results.</summary>
        public static CheckResult Rebuild(CheckResult result)
        {
            var remarkParts = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in result.Photos.SelectMany(p => p.Findings).Where(f => f.Confidence != "Low"))
            {
                var phrase = TypePhrase(f.Type);
                var part = f.Area.Length > 0 ? $"Possible {phrase} on the {LowerFirst(f.Area)}" : $"Possible {phrase}";
                if (seen.Add(part)) remarkParts.Add(part);
            }
            var withFindings = result.Photos.Where(p => p.Findings.Count > 0).ToList();
            var unusable = result.Photos.Count(p => !p.Usable);
            if (withFindings.Count == 0)
            {
                result.Summary = unusable == result.Photos.Count
                    ? "The AI could not check these photos (see each photo below). Please review them yourself or take clearer photos."
                    : "No obvious defect is visible in these photos. The images should still be reviewed by the surveyor.";
            }
            else
            {
                // Short overview only; each finding is listed once, under its photo.
                var all = withFindings.SelectMany(p => p.Findings).ToList();
                var types = all.Select(f => TypePhrase(f.Type)).Distinct().ToList();
                var typeText = types.Count == 1 ? types[0]
                    : string.Join(", ", types.Take(types.Count - 1)) + " and " + types[^1];
                var high = all.Count(f => f.Confidence == "High");
                var photos = withFindings.Count == 1 ? $"photo {withFindings[0].Number}" : $"{withFindings.Count} photos";
                var counts = $"{all.Count} possible issue{(all.Count == 1 ? "" : "s")}" + (high > 0 ? $", {high} high confidence" : "");
                result.Summary = $"Possible {typeText} found in {photos} ({counts}). " +
                    "Details are listed under each photo below. The images should be reviewed by the surveyor.";
            }
            result.SuggestedRemark = remarkParts.Count == 0 ? "" : string.Join(". ", remarkParts.Take(6)) + ".";
            return result;
        }

        private static string TypePhrase(string type) => type switch
        {
            "Corrosion or rust" => "corrosion",
            "Paint damage" => "paint damage",
            "Crack" => "crack",
            "Leakage" => "leakage",
            "Deformation" => "deformation",
            _ => "missing or damaged part",
        };

        private async Task<byte[]?> LoadJpegAsync(string path, CancellationToken ct)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var image = await Image.LoadAsync(path, ct);
                image.Mutate(x => x.AutoOrient());
                if (image.Width > MaxSide || image.Height > MaxSide)
                    image.Mutate(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(MaxSide, MaxSide) }));
                using var ms = new MemoryStream();
                await image.SaveAsJpegAsync(ms, new JpegEncoder { Quality = 80 }, ct);
                return ms.ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read photo {Path} for the AI check.", path);
                return null;
            }
        }

        private static string? ExtractText(JsonElement root)
        {
            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array) return null;
            foreach (var c in candidates.EnumerateArray())
            {
                if (!c.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts)) continue;
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                    if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) sb.Append(t.GetString());
                if (sb.Length > 0) return sb.ToString();
            }
            return null;
        }

        private static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        private static string Short(string s) { s = Regex.Replace(s.Trim(), @"\s+", " "); return s.Length > 120 ? s[..120] : s; }
        private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].TrimEnd('.') + ".";
        private static string LowerFirst(string s) => s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;
    }
}
