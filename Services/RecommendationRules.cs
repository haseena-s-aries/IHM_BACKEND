using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Fixed rules around the AI recommendation draft: when one is needed, and
    /// which parts of the AI answer can be shown. The AI never decides alone.
    /// </summary>
    public static class RecommendationRules
    {
        public static readonly string[] Priorities = { "High", "Medium", "Low" };
        public const int MaxSteps = 6;

        public sealed class RecommendationDraft
        {
            public string Action { get; set; } = "";
            public List<string> Steps { get; set; } = new();
            public string Priority { get; set; } = "Medium";
            public bool RequiresFollowUp { get; set; }
        }

        /// <summary>A recommendation is only suggested when the remarks describe a defect.</summary>
        public static bool Needed(string? remarks, string? locationRemarks) =>
            RemarkTextRules.HasDefect(string.Join(". ", new[] { remarks, locationRemarks }.Where(s => !string.IsNullOrWhiteSpace(s))));

        public static string NormalizePriority(string? value)
        {
            var v = (value ?? "").Trim();
            return Priorities.FirstOrDefault(p => p.Equals(v, StringComparison.OrdinalIgnoreCase)) ?? "Medium";
        }

        /// <summary>
        /// Keeps only the parts of the AI answer that add no number or hazard
        /// missing from <paramref name="source"/>. Returns null when nothing usable is left.
        /// </summary>
        // A model sometimes echoes a schema field as a step ("RequiresFollowUp: true.").
        private static readonly Regex FieldEcho = new(
            @"^\s*(action|steps?|priority|severity|requires\s*follow\s*-?\s*up|follow\s*-?\s*up(\s*required)?)\s*[:=]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Words that justify High priority when no hazardous material was found.
        private static readonly Regex Severe = new(
            @"\b(leak\w*|electrolyte|fire|burn\w*|smok(e|ing)\s+(from|coming|seen|observed)|spark\w*|exposed\s+(wire|wiring|cable)s?|live\s+(wire|cable)|fuel|gas|spill\w*|crumbl\w*|friable|swollen|bulg\w*|short\s*circuit|overheat\w*)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SafeWorkWords = new(
            @"\b(competent|qualified|licen[cs]ed|authori[sz]ed|specialist|contractor|IHM|safe[\s-]handling|safety procedure)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <param name="foundHazard">Hazardous material whose Result of check is Yes, otherwise null.</param>
        public static RecommendationDraft? Check(string source, string? action, IEnumerable<string?>? steps, string? priority, bool requiresFollowUp,
            string? foundHazard = null)
        {
            var cleanAction = Sentence(action);
            if (cleanAction.Length < 8 || RemarkTextRules.AddsFacts(source, cleanAction)) cleanAction = "";

            var cleanSteps = (steps ?? Enumerable.Empty<string?>())
                .Select(s => Sentence(Regex.Replace(s ?? "", @"^\s*(\d+[.)]|[-•*])\s*", "")))
                .Where(s => s.Length >= 4 && !FieldEcho.IsMatch(s) && !RemarkTextRules.AddsFacts(source, s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxSteps)
                .ToList();
            if (FieldEcho.IsMatch(cleanAction)) cleanAction = "";

            if (cleanAction.Length == 0 && cleanSteps.Count == 0) return null;
            if (cleanAction.Length == 0) cleanAction = cleanSteps[0];

            var hazard = Normalize(foundHazard);
            var finalPriority = NormalizePriority(priority);
            // High only for a found hazardous material or a real safety risk in the remarks.
            var remarksOnly = string.Join(" ", source.Split('\n')
                .Where(l => l.StartsWith("Remarks:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Location remarks:", StringComparison.OrdinalIgnoreCase)));
            if (finalPriority == "High" && hazard.Length == 0 && !Severe.IsMatch(remarksOnly)) finalPriority = "Medium";

            if (hazard.Length > 0)
            {
                // Work on an item with a hazardous material always starts with safe handling.
                if (!cleanSteps.Concat(new[] { cleanAction }).Any(s => SafeWorkWords.IsMatch(s)))
                {
                    cleanSteps.Insert(0, $"{hazard} was found in this item: carry out the work only through competent personnel following the ship's IHM and safe-handling procedures, and dispose of removed material at an authorised facility.");
                    if (cleanSteps.Count > MaxSteps) cleanSteps.RemoveAt(cleanSteps.Count - 1);
                }
                requiresFollowUp = true;
            }

            return new RecommendationDraft
            {
                Action = cleanAction,
                Steps = cleanSteps,
                Priority = finalPriority,
                RequiresFollowUp = requiresFollowUp,
            };
        }

        public static List<string> SplitSteps(string? steps) =>
            (steps ?? "").Replace("\r", "").Split('\n')
                .Select(s => Regex.Replace(s, @"^\s*(\d+[.)]|[-•*])\s*", "").Trim())
                .Where(s => s.Length > 0)
                .ToList();

        public static string Normalize(string? value) => Regex.Replace((value ?? "").Trim(), @"\s+", " ");

        private static string Sentence(string? text)
        {
            var t = Normalize(text);
            if (t.Length == 0) return t;
            t = char.ToUpperInvariant(t[0]) + t[1..];
            return Regex.IsMatch(t, @"[.!?]$") ? t : t + ".";
        }
    }
}
