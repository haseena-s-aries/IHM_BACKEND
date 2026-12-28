using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Report quality checker: fixed rules (no AI) run before the IHM report is
    /// generated. Read-only: it only lists problems, it never changes data and
    /// never blocks report generation.
    /// </summary>
    public static class ReportQualityCheck
    {
        public sealed class CheckpointInput
        {
            public int Id { get; set; }
            public int AreaId { get; set; }
            public string? AreaName { get; set; }
            public int? SourceRowNumber { get; set; }
            public string? SampleNo { get; set; }
            public string? SamplingCheck { get; set; }
            public string? VisualCheck { get; set; }
            public string? EquipmentName { get; set; }
            public string? Component { get; set; }
            public string? Location { get; set; }
            public string? HazardousMaterial { get; set; }
            public string? CheckResult { get; set; }
            public string? QuantityUnitKg { get; set; }
            public string? QuantityNo { get; set; }
            public string? QuantityTotalKg { get; set; }
            public string? Remarks { get; set; }
            public string? LocationRemarks { get; set; }
            public bool IsDone { get; set; }
            public int PhotoCount { get; set; }
            public int PhotosTickedForReport { get; set; }
            public int MarkerCount { get; set; }
            /// <summary>Latest AI suggestion used for Remarks, if the saved text is still that suggestion.</summary>
            public bool AiFollowUpWithoutRecommendation { get; set; }
        }

        public sealed class AreaInput
        {
            public int AreaId { get; set; }
            public string? AreaName { get; set; }
            /// <summary>Own area layout or an assigned machinery layout.</summary>
            public bool HasOwnLayout { get; set; }
            /// <summary>A common "Full GA layout" exists for the job (used when the area has none).</summary>
            public bool HasCommonLayout { get; set; }
        }

        public sealed class Issue
        {
            public string Level { get; set; } = "warning"; // problem | warning | info
            public string Rule { get; set; } = "";
            public int? CheckpointId { get; set; }
            public int? AreaId { get; set; }
            public string Label { get; set; } = "";
            public string Message { get; set; } = "";
        }

        public sealed class Result
        {
            public int Checkpoints { get; set; }
            public int Problems { get; set; }
            public int Warnings { get; set; }
            public int Infos { get; set; }
            public List<Issue> Issues { get; set; } = new();
        }

        private static readonly Regex EnteredNumber = new(@"^([SV])[\s\-]?0*(\d+)([A-Z]?)$", RegexOptions.IgnoreCase);

        // Whole-remark texts that say nothing useful.
        private static readonly HashSet<string> VagueRemarks = new(StringComparer.OrdinalIgnoreCase)
        {
            "ok", "okay", "fine", "good", "same", "same as above", "as above", "nil", "na", "n/a", "-", "--", ".",
            "checked", "done", "yes", "no", "etc", "tbc", "to be checked", "later", "pending", "x", "?",
        };

        private static readonly Regex VagueWords = new(@"\?|\betc\b|\btbc\b|\bto be (checked|confirmed)\b|\bnot sure\b|\bmaybe\b",
            RegexOptions.IgnoreCase);

        private static readonly Regex NoHazard = new(
            @"\b(no|not|nil|without)\s+(any\s+)?(asbestos|mercury|pcbs?|lead|cadmium|chromium|ods|hbcdd|pfos|tbt|radioactive|pbb|pbde|pcn|sccp)\b",
            RegexOptions.IgnoreCase);

        public static Result Run(IReadOnlyList<CheckpointInput> checkpoints, int unreadClientRemarks,
            IReadOnlyList<AreaInput>? areas = null)
        {
            areas ??= Array.Empty<AreaInput>();
            var issues = new List<Issue>();
            void Add(string level, string rule, CheckpointInput? c, string message) => issues.Add(new Issue
            {
                Level = level,
                Rule = rule,
                CheckpointId = c?.Id,
                AreaId = c?.AreaId,
                Label = c is null ? "" : Label(c),
                Message = message,
            });

            // Duplicate numbers (S1 and S01 count as the same number).
            var numbered = checkpoints
                .Select(c => (c, key: NumberKey(c.SampleNo)))
                .Where(x => x.key is not null)
                .GroupBy(x => x.key!)
                .Where(g => g.Count() > 1);
            foreach (var group in numbered)
            {
                var others = group.Select(x => Describe(x.c)).ToList();
                foreach (var (c, _) in group)
                    Add("problem", "duplicate-number", c,
                        $"Number {Clean(c.SampleNo).ToUpperInvariant()} is used on {group.Count()} checkpoints ({string.Join("; ", others)}).");
            }

            // Area layouts (only areas that have checkpoints).
            var areasWithCheckpoints = checkpoints.Select(c => c.AreaId).ToHashSet();
            var areaById = areas.ToDictionary(a => a.AreaId);
            foreach (var area in areas.Where(a => areasWithCheckpoints.Contains(a.AreaId) && !a.HasOwnLayout))
            {
                var name = Clean(area.AreaName).Length > 0 ? Clean(area.AreaName) : $"Area {area.AreaId}";
                issues.Add(new Issue
                {
                    Level = area.HasCommonLayout ? "warning" : "problem",
                    Rule = "area-layout-missing",
                    AreaId = area.AreaId,
                    Label = $"Area: {name}",
                    Message = area.HasCommonLayout
                        ? "No layout uploaded for this area. Markings use the common Full GA layout."
                        : "No layout uploaded for this area, so its checkpoints cannot be marked.",
                });
            }

            foreach (var c in checkpoints)
            {
                var isVisual = IsVisual(c.VisualCheck);
                var isSample = !isVisual && IsSample(c.SamplingCheck);
                var result = ResultKind(c.CheckResult);
                var remarks = Clean(c.Remarks);
                var allRemarks = $"{remarks}. {Clean(c.LocationRemarks)}";

                // ---- Mandatory fields ----
                if (!isVisual && !isSample)
                    Add("problem", "not-decided", c, "Sample or Visual is not decided.");
                else if (NumberKey(c.SampleNo) is null)
                    Add("problem", "no-number", c, $"No {(isVisual ? "visual" : "sample")} number entered (e.g. {(isVisual ? "V01" : "S01")}).");

                if (result == "empty")
                    Add(c.IsDone ? "problem" : "warning", "no-result", c,
                        c.IsDone ? "Marked Done, but Result of check is empty." : "Result of check is empty.");

                if (Clean(c.EquipmentName).Length == 0 && Clean(c.Location).Length == 0)
                    Add("warning", "no-location", c, "Equipment name and Location are both empty.");

                // ---- Remarks ----
                if (c.IsDone && remarks.Length == 0)
                    Add("problem", "missing-remarks", c, "Marked Done, but Remarks is empty.");
                else if (remarks.Length > 0 && (VagueRemarks.Contains(remarks.Trim(' ', '.')) || VagueWords.IsMatch(remarks)))
                    Add("warning", "vague-remarks", c, $"Remark \"{Short(remarks)}\" is vague or unconfirmed. Describe what was seen.");

                // ---- Marking on the layout ----
                if (c.MarkerCount == 0)
                {
                    var noLayout = areaById.TryGetValue(c.AreaId, out var a) && !a.HasOwnLayout && !a.HasCommonLayout;
                    Add("problem", "not-marked", c, noLayout
                        ? "Not marked on the layout (this area has no layout uploaded yet)."
                        : "Not marked on the layout.");
                }

                // ---- Photos ----
                var photoWarned = true;
                if (isSample && c.PhotoCount == 0)
                    Add("warning", "missing-photo", c, "Sample checkpoint has no photo.");
                else if (result == "yes" && c.PhotoCount == 0)
                    Add("warning", "missing-photo", c, "Result is Yes, but no photo is attached.");
                else if (result == "yes" && c.PhotosTickedForReport == 0)
                    Add("warning", "photo-not-ticked", c, "Result is Yes, but no photo is ticked for the report.");
                else
                    photoWarned = false;

                // ---- Defect without a photo ----
                if (c.PhotoCount == 0 && !photoWarned && RemarkTextRules.HasDefect(allRemarks))
                    Add("warning", "defect-unsupported", c,
                        $"Remarks describe a defect (\"{Short(DefectClause(allRemarks))}\"), but no photo is attached.");

                // ---- Conflicting values ----
                if (result == "yes" && !HasQuantity(c))
                    Add("warning", "no-quantity", c, "Result is Yes, but the quantity is empty.");

                var noHazard = NoHazard.Match(allRemarks);
                if (result == "yes" && noHazard.Success)
                    Add("warning", "remark-conflict", c, $"Remarks say \"{noHazard.Value}\", but Result of check is Yes.");

                if (isVisual && Regex.IsMatch(Clean(c.CheckResult), @"mg\s*/\s*kg|ppm", RegexOptions.IgnoreCase))
                    Add("warning", "visual-with-lab", c, "Visual checkpoint has a lab result (mg/kg). Should it be a Sample?");

                if (c.AiFollowUpWithoutRecommendation)
                    Add("warning", "followup-no-recommendation", c,
                        "The AI suggestion used for Remarks said follow-up is needed, but the saved remark has no recommendation.");
            }

            if (unreadClientRemarks > 0)
                issues.Add(new Issue
                {
                    Level = "info",
                    Rule = "client-remarks",
                    Message = $"{unreadClientRemarks} client remark{(unreadClientRemarks == 1 ? "" : "s")} on this report {(unreadClientRemarks == 1 ? "has" : "have")} not been read yet.",
                });

            var order = new Dictionary<string, int> { ["problem"] = 0, ["warning"] = 1, ["info"] = 2 };
            var rowOf = checkpoints.ToDictionary(c => c.Id, c => c.SourceRowNumber ?? int.MaxValue);
            var sorted = issues
                .OrderBy(i => order[i.Level])
                .ThenBy(i => i.CheckpointId is null && i.AreaId is not null ? 0 : 1)
                .ThenBy(i => i.CheckpointId is int id && rowOf.TryGetValue(id, out var row) ? row : int.MaxValue)
                .ThenBy(i => i.CheckpointId ?? 0)
                .ToList();

            return new Result
            {
                Checkpoints = checkpoints.Count,
                Problems = sorted.Count(i => i.Level == "problem"),
                Warnings = sorted.Count(i => i.Level == "warning"),
                Infos = sorted.Count(i => i.Level == "info"),
                Issues = sorted,
            };
        }

        private static string Clean(string? value) => Regex.Replace((value ?? "").Trim(), @"\s+", " ");

        private static string Short(string value) => value.Length <= 60 ? value : value[..57] + "...";

        private static string? NumberKey(string? sampleNo)
        {
            var m = EnteredNumber.Match(Clean(sampleNo));
            return m.Success ? $"{m.Groups[1].Value.ToUpperInvariant()}{int.Parse(m.Groups[2].Value)}{m.Groups[3].Value.ToUpperInvariant()}" : null;
        }

        private static string Label(CheckpointInput c)
        {
            var number = NumberKey(c.SampleNo) is null ? "" : Clean(c.SampleNo).ToUpperInvariant();
            var name = Clean(c.EquipmentName);
            if (Clean(c.Component).Length > 0) name = name.Length > 0 ? $"{name} · {Clean(c.Component)}" : Clean(c.Component);
            var head = number.Length > 0 ? number : c.SourceRowNumber is int row ? $"Excel row {row}" : $"Checkpoint {c.Id}";
            return name.Length > 0 ? $"{head} · {name}" : head;
        }

        private static string Describe(CheckpointInput c)
        {
            var name = Clean(c.EquipmentName);
            var area = Clean(c.AreaName);
            return string.Join(", ", new[] { name, area }.Where(x => x.Length > 0)) is { Length: > 0 } s ? s : $"checkpoint {c.Id}";
        }

        private static bool IsVisual(string? v)
        {
            var s = Clean(v).ToUpperInvariant().Replace(" ", "");
            return s == "V" || s.StartsWith("VISUAL");
        }

        private static bool IsSample(string? v)
        {
            var s = Clean(v).ToUpperInvariant().Replace(" ", "");
            return s == "S" || s.StartsWith("SAMPL");
        }

        /// <summary>yes | no | below | empty | other</summary>
        private static string ResultKind(string? checkResult)
        {
            var s = Clean(checkResult).ToLowerInvariant();
            if (s.Length == 0 || s == "-" || s == "pending") return "empty";
            if (s == "yes" || s == "y") return "yes";
            if (s == "no" || s == "n" || s.StartsWith("no ") || s.StartsWith("not ")) return "no";
            if (s.Contains("below threshold")) return "below";
            return "other";
        }

        private static bool HasQuantity(CheckpointInput c)
        {
            static bool Has(string? v) => Regex.IsMatch(Clean(v), @"\d");
            return Has(c.QuantityTotalKg) || (Has(c.QuantityUnitKg) && Has(c.QuantityNo));
        }

        private static string DefectClause(string text) =>
            RemarkTextRules.Clauses(text).FirstOrDefault(RemarkTextRules.HasDefect) ?? text;
    }
}
