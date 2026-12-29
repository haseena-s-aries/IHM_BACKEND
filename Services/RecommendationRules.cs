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
        public static RecommendationDraft? Check(string source, string? action, IEnumerable<string?>? steps, string? priority, bool requiresFollowUp)
        {
            var cleanAction = Sentence(action);
            if (cleanAction.Length < 8 || RemarkTextRules.AddsFacts(source, cleanAction)) cleanAction = "";

            var cleanSteps = (steps ?? Enumerable.Empty<string?>())
                .Select(s => Sentence(Regex.Replace(s ?? "", @"^\s*(\d+[.)]|[-•*])\s*", "")))
                .Where(s => s.Length >= 4 && !RemarkTextRules.AddsFacts(source, s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxSteps)
                .ToList();

            if (cleanAction.Length == 0 && cleanSteps.Count == 0) return null;
            if (cleanAction.Length == 0) cleanAction = cleanSteps[0];

            return new RecommendationDraft
            {
                Action = cleanAction,
                Steps = cleanSteps,
                Priority = NormalizePriority(priority),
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
