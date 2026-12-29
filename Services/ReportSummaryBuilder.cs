using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Builds the facts of a survey and a plain summary from them (no AI), and
    /// checks AI wording against those facts. Numbers and hazardous materials
    /// always come from the data, never from the AI.
    /// </summary>
    public static class ReportSummaryBuilder
    {
        public sealed class CheckpointInput
        {
            public string? SampleNo { get; set; }
            public bool IsSample { get; set; }
            public bool IsVisual { get; set; }
            public bool IsDone { get; set; }
            public string? Table { get; set; }
            public string? HazardousMaterial { get; set; }
            public string? EquipmentName { get; set; }
            public string? Component { get; set; }
            public string? Location { get; set; }
            public string? AreaName { get; set; }
            public string? CheckResult { get; set; }
            public string? QuantityUnitKg { get; set; }
            public string? QuantityNo { get; set; }
            public string? QuantityTotalKg { get; set; }
        }

        /// <summary>A recommendation that a surveyor used from an AI remark suggestion.</summary>
        public sealed class UsedRecommendation
        {
            public int CheckpointId { get; set; }
            public string? Label { get; set; }
            public string Text { get; set; } = "";
        }

        public sealed class FoundItem
        {
            public string Material { get; set; } = "";
            public string Item { get; set; } = "";
            public string Location { get; set; } = "";
            public string Quantity { get; set; } = "";
            public string Table { get; set; } = "";
            public decimal? Kg { get; set; }
            public string Line => $"{Material}: {Item}" + (Location.Length > 0 ? $" ({Location})" : "") + (Quantity.Length > 0 ? $", {Quantity}" : "");
        }

        public sealed class Facts
        {
            public int Checkpoints { get; set; }
            public int Done { get; set; }
            public int Samples { get; set; }
            public int Visuals { get; set; }
            public int NotContained { get; set; }
            public int BelowThreshold { get; set; }
            public int NoResult { get; set; }
            public List<FoundItem> Found { get; set; } = new();
            public List<string> FoundMaterials { get; set; } = new();
            public List<UsedRecommendation> UsedRecommendations { get; set; } = new();
        }

        public sealed class Summary
        {
            public string KeyFindings { get; set; } = "";
            public string Recommendations { get; set; } = "";
            public string PendingActions { get; set; } = "";
        }

        private const int MaxItemsPerMaterial = 6;
        private const int MaxAreaNames = 8;
        private const int MaxRecommendationLines = 12;

        public static Facts CollectFacts(IReadOnlyList<CheckpointInput> checkpoints, IReadOnlyList<UsedRecommendation> used)
        {
            var facts = new Facts
            {
                Checkpoints = checkpoints.Count,
                Done = checkpoints.Count(c => c.IsDone),
                Samples = checkpoints.Count(c => c.IsSample),
                Visuals = checkpoints.Count(c => c.IsVisual),
            };

            foreach (var c in checkpoints)
            {
                switch (ResultKind(c.CheckResult))
                {
                    case "found":
                        facts.Found.Add(new FoundItem
                        {
                            Material = Text(c.HazardousMaterial) is { Length: > 0 } m ? m : "Hazardous material",
                            Item = string.Join(", ", new[] { Text(c.EquipmentName), Text(c.Component) }.Where(x => x.Length > 0)) is { Length: > 0 } i ? i : "Item",
                            Location = Text(c.Location).Length > 0 ? Text(c.Location) : Text(c.AreaName),
                            Quantity = Quantity(c),
                            Kg = Kg(c),
                            Table = Clean(c.Table).ToUpperInvariant(),
                        });
                        break;
                    case "below": facts.BelowThreshold++; break;
                    case "no": facts.NotContained++; break;
                    case "empty": facts.NoResult++; break;
                }
            }

            facts.FoundMaterials = facts.Found.Select(f => f.Material)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m).ToList();

            facts.UsedRecommendations = used
                .Where(u => Clean(u.Text).Length > 0)
                .GroupBy(u => Clean(u.Text).TrimEnd('.').ToLowerInvariant())
                .Select(g => new UsedRecommendation
                {
                    Label = string.Join(", ", g.Select(x => Clean(x.Label)).Where(x => x.Length > 0).Distinct().Take(4)),
                    Text = Sentence(g.First().Text),
                })
                .Take(MaxRecommendationLines)
                .ToList();
            return facts;
        }

        // ---------- Plain summary (always available) ----------

        public static string PlainOverview(Facts f)
        {
            var sb = new StringBuilder();
            sb.Append($"{f.Checkpoints} checkpoint{S(f.Checkpoints)} surveyed ({f.Samples} sample, {f.Visuals} visual); {f.Done} marked done. ");
            if (f.Found.Count == 0)
                sb.Append("No hazardous materials were found above the threshold values.");
            else
                sb.Append($"Hazardous materials were found in {f.Found.Count} item{S(f.Found.Count)}: {JoinAnd(f.FoundMaterials)}.");
            var other = new List<string>();
            if (f.BelowThreshold > 0) other.Add($"{f.BelowThreshold} below threshold");
            if (f.NotContained > 0) other.Add($"{f.NotContained} not containing hazardous materials");
            if (f.NoResult > 0) other.Add($"{f.NoResult} without a result yet");
            if (other.Count > 0) sb.Append($" Other checkpoints: {string.Join(", ", other)}.");
            return sb.ToString().Trim();
        }

        /// <summary>One line per hazardous material: number of items, total kg (where known) and the items.</summary>
        public static List<string> FoundGroups(Facts f) => f.Found
            .GroupBy(x => x.Material, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g =>
            {
                var kg = g.Where(x => x.Kg.HasValue).Sum(x => x.Kg!.Value);
                var withKg = g.Count(x => x.Kg.HasValue);
                var total = withKg == 0 ? "" : withKg == g.Count()
                    ? $", total {kg.ToString("0.###", CultureInfo.InvariantCulture)} kg"
                    : $", {kg.ToString("0.###", CultureInfo.InvariantCulture)} kg where quantity is known";
                var items = g.Select(x => x.Item + (x.Location.Length > 0 ? $" ({x.Location})" : "")).Distinct().ToList();
                var list = string.Join("; ", items.Take(MaxItemsPerMaterial)) + (items.Count > MaxItemsPerMaterial ? $"; and {items.Count - MaxItemsPerMaterial} more" : "");
                return $"{g.Key}: {g.Count()} item{S(g.Count())}{total}. {list}.";
            })
            .ToList();

        public static string FoundList(Facts f) => string.Join("\n", FoundGroups(f).Select(l => "• " + l));

        public static string PlainRecommendations(Facts f) => f.Found.Count == 0
            ? "No hazardous materials above the threshold values were found, so no removal is needed. Keep the Inventory of Hazardous Materials up to date when equipment or materials are changed."
            : $"List the items containing {JoinAnd(f.FoundMaterials)} in the Inventory of Hazardous Materials Part I with their location and quantity. Keep them labelled, make sure only qualified personnel handle them, and update the inventory when they are removed or replaced.";

        public static string UsedRecommendationList(Facts f) => string.Join("\n",
            f.UsedRecommendations.Select(u => "• " + (u.Label is { Length: > 0 } ? $"{u.Label}: " : "") + u.Text));

        public static string PendingActions(ReportQualityCheck.Result quality)
        {
            var lines = new List<string>();
            var areaNames = quality.Issues.Where(i => i.Rule == "area-layout-missing" && i.Level == "problem")
                .Select(i => i.Label.Replace("Area: ", "")).ToList();
            if (areaNames.Count > 0)
                lines.Add(areaNames.Count <= MaxAreaNames
                    ? $"Upload a layout for: {JoinAnd(areaNames)}."
                    : $"Upload a layout for {areaNames.Count} areas: {string.Join(", ", areaNames.Take(MaxAreaNames))}, …");

            var texts = new (string rule, string text)[]
            {
                ("not-marked", "not marked on the layout"),
                ("not-decided", "with Sample or Visual not decided"),
                ("no-number", "without a sample or visual number"),
                ("duplicate-number", "using a number that is also used elsewhere"),
                ("missing-remarks", "marked done without remarks"),
                ("no-result", "without a result of check"),
                ("missing-photo", "without a photo"),
                ("photo-not-ticked", "with no photo selected for the report"),
                ("no-quantity", "with Result Yes but no quantity"),
                ("remark-conflict", "where the remarks and the result disagree"),
                ("visual-with-lab", "marked Visual but with a lab result"),
                ("vague-remarks", "with vague remarks"),
                ("defect-unsupported", "describing a defect without a photo"),
                ("followup-no-recommendation", "needing follow-up but without a recommendation"),
                ("no-location", "without equipment name or location"),
            };
            foreach (var (rule, text) in texts)
            {
                var items = quality.Issues.Where(i => i.Rule == rule && i.CheckpointId != null).ToList();
                if (items.Count == 0) continue;
                var names = items.Select(i => i.Label.Split(" · ")[0]).Distinct().ToList();
                var sample = string.Join(", ", names.Take(5)) + (names.Count > 5 ? ", …" : "");
                lines.Add($"{names.Count} checkpoint{S(names.Count)} {text} ({sample}).");
            }

            foreach (var info in quality.Issues.Where(i => i.Rule == "client-remarks"))
                lines.Add(info.Message);
            if (lines.Count == 0) return "No pending actions.";
            return string.Join("\n", lines.Select(l => "• " + l));
        }

        public static Summary Plain(Facts f, ReportQualityCheck.Result quality) => new()
        {
            KeyFindings = JoinParts(PlainOverview(f), FoundList(f)),
            Recommendations = JoinParts(PlainRecommendations(f), UsedRecommendationList(f)),
            PendingActions = PendingActions(quality),
        };

        // ---------- AI wording ----------

        /// <summary>The only information the AI is given.</summary>
        public static string FactsText(Facts f)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Checkpoints surveyed: {f.Checkpoints} ({f.Samples} sample, {f.Visuals} visual). Marked done: {f.Done}.");
            sb.AppendLine($"Not containing hazardous materials: {f.NotContained}. Below threshold: {f.BelowThreshold}. Without a result yet: {f.NoResult}.");
            if (f.Found.Count == 0) sb.AppendLine("Items with hazardous materials found: none.");
            else
            {
                sb.AppendLine($"Items with hazardous materials found: {f.Found.Count}. Materials found: {JoinAnd(f.FoundMaterials)}.");
                foreach (var line in FoundGroups(f)) sb.AppendLine("- " + line);
            }
            if (f.UsedRecommendations.Count > 0)
            {
                sb.AppendLine("Recommendations already written by the surveyors:");
                foreach (var u in f.UsedRecommendations) sb.AppendLine("- " + u.Text);
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Uses the AI paragraphs only when they add no number or hazardous
        /// material that is not in the facts, and name every material found.
        /// The item list, the surveyors' recommendations and the pending
        /// actions always come from the data.
        /// </summary>
        public static (Summary summary, bool aiOverviewUsed, bool aiRecommendationsUsed) WithAi(
            Facts f, ReportQualityCheck.Result quality, string? aiOverview, string? aiRecommendations)
        {
            var source = FactsText(f) + "\n" + PlainRecommendations(f);
            var overview = Clean(aiOverview);
            var recs = Clean(aiRecommendations);

            var overviewOk = overview.Length >= 20
                && !RemarkTextRules.AddsFacts(source, overview)
                && f.FoundMaterials.All(m => overview.Contains(FirstWord(m), StringComparison.OrdinalIgnoreCase));
            var recsOk = recs.Length >= 20 && !RemarkTextRules.AddsFacts(source, recs);

            var summary = new Summary
            {
                KeyFindings = JoinParts(overviewOk ? overview : PlainOverview(f), FoundList(f)),
                Recommendations = JoinParts(recsOk ? recs : PlainRecommendations(f), UsedRecommendationList(f)),
                PendingActions = PendingActions(quality),
            };
            return (summary, overviewOk, recsOk);
        }

        // ---------- helpers ----------

        public static string ResultKind(string? checkResult)
        {
            var s = Clean(checkResult).ToLowerInvariant();
            if (s.Length == 0 || s == "-" || s == "pending") return "empty";
            if (s.Contains("below threshold")) return "below";
            if (s == "yes" || s == "y" || s.Contains("above threshold")) return "found";
            if (s == "no" || s == "n" || s.StartsWith("no ") || s.StartsWith("not ")) return "no";
            return "other";
        }

        private static string Quantity(CheckpointInput c)
        {
            static string Num(string? v) => Regex.Match(Clean(v), @"\d+(\.\d+)?").Value;
            var total = Num(c.QuantityTotalKg);
            if (total.Length > 0) return $"{total} kg";
            var unit = Num(c.QuantityUnitKg);
            var no = Num(c.QuantityNo);
            if (unit.Length > 0 && no.Length > 0
                && decimal.TryParse(unit, NumberStyles.Number, CultureInfo.InvariantCulture, out var u)
                && decimal.TryParse(no, NumberStyles.Number, CultureInfo.InvariantCulture, out var n))
                return $"{(u * n).ToString("0.###", CultureInfo.InvariantCulture)} kg ({no} × {unit} kg)";
            if (no.Length > 0) return $"{no} no.";
            return "";
        }

        private static decimal? Kg(CheckpointInput c)
        {
            var q = Quantity(c);
            var m = Regex.Match(q, @"^(\d+(\.\d+)?) kg");
            return m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
        }

        private static string FirstWord(string material) => Regex.Match(material, @"[A-Za-z0-9]+").Value is { Length: > 0 } w ? w : material;

        private static string JoinParts(params string[] parts) => string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

        private static string JoinAnd(IReadOnlyList<string> items) => items.Count switch
        {
            0 => "",
            1 => items[0],
            _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
        };

        private static string S(int n) => n == 1 ? "" : "s";

        // Template placeholders left in the Excel, e.g. "Ref Gas (Mention type here)".
        private static readonly Regex Placeholder = new(
            @"\(?\s*mention\s+(the\s+)?type(\s+here)?\s*\)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Cleans a value for display: removes template placeholders and stray punctuation.</summary>
        public static string Text(string? value)
        {
            var t = Placeholder.Replace(value ?? "", " ");
            t = Regex.Replace(t, @"\(\s*\)", " ");
            t = Clean(t).Trim(',', ';', '-', ' ');
            return t is "-" or "." ? "" : t;
        }

        public static string Clean(string? value) => Regex.Replace((value ?? "").Trim(), @"\s+", " ");

        private static string Sentence(string text)
        {
            var t = Clean(text);
            if (t.Length == 0) return t;
            t = char.ToUpperInvariant(t[0]) + t[1..];
            return Regex.IsMatch(t, @"[.!?]$") ? t : t + ".";
        }
    }
}
