using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Fixed (non-AI) rules applied to every AI remark suggestion, so a small
    /// model can tidy the wording but cannot lose, move or add facts.
    /// </summary>
    internal static class RemarkTextRules
    {
        // Ship abbreviations, expanded as whole words (case-insensitive).
        private static readonly (Regex Pattern, string Text)[] Abbreviations = new (string, string)[]
        {
            (@"e\.?c\.?r", "engine control room"),
            (@"e\.?r", "engine room"),
            (@"p\.?s|p/s", "port side"),
            (@"s\.?b|s/b|stbd|stb", "starboard"),
            (@"fwd|frwd", "forward"),
            (@"fr|frm", "frame"),
            (@"aux", "auxiliary"),
            (@"btm|bttm", "bottom"),
            (@"comp|compt|cmpt", "compartment"),
            (@"w\.?t", "watertight"),
            (@"m\.?e", "main engine"),
            (@"a\.?e", "auxiliary engine"),
            (@"bhd|b/h", "bulkhead"),
            (@"rm", "room"),
            (@"acc|accom", "accommodation"),
            (@"gen", "generator"),
            (@"insul", "insulation"),
            (@"pls|plz", "please"),
        }.Select(a => (new Regex($@"(?<![\w/])(?:{a.Item1})(?![\w/])", RegexOptions.IgnoreCase | RegexOptions.Compiled), a.Item2)).ToArray();

        private static readonly string[] Acronyms =
        {
            "UPS", "VIP", "OK", "PCB", "PCBs", "ODS", "HBCDD", "PFOS", "TBT", "IHM", "LED", "HVAC", "CO2", "R-404A", "R404A",
        };

        private static readonly HashSet<string> DefectWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "damage", "damaged", "crack", "cracked", "cracks", "broken", "break", "leak", "leaking", "leakage",
            "corroded", "corrosion", "rust", "rusty", "rusted", "peeling", "peeled", "flaking", "loose",
            "missing", "swollen", "bulging", "worn", "torn", "burnt", "burned", "defective", "deteriorated",
            "dented", "bent", "wet", "fibres", "fibers", "exposed", "detached", "failed",
        };

        private static readonly HashSet<string> NegationWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "no", "not", "nil", "without", "none",
        };

        private static readonly HashSet<string> LocationWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "room", "side", "deck", "frame", "near", "below", "above", "under", "behind", "beside", "forward",
            "aft", "port", "starboard", "compartment", "cabin", "platform", "corner", "centre", "center",
            "inside", "outside", "between", "bottom", "top", "level", "flat", "store", "space", "area",
        };

        private static readonly HashSet<string> HazardWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "asbestos", "pcb", "pcbs", "mercury", "lead", "cadmium", "chromium", "ods", "hbcdd", "pfos",
            "tbt", "radioactive", "pbb", "pbde", "pcn", "sccp", "chlorinated", "hexavalent",
        };

        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "the", "of", "is", "are", "was", "were", "be", "been", "and", "with", "to", "at", "in",
            "on", "it", "its", "has", "have", "there", "this", "that", "seen", "observed", "noted", "found",
            "kept", "located", "placed", "fitted", "installed", "area", "affected", "please", "check",
            "some", "any", "very", "also", "just",
        };

        public static string Expand(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var result = text;
            foreach (var (pattern, replacement) in Abbreviations)
                result = pattern.Replace(result, replacement);
            result = Regex.Replace(result, @"\bside\s+side\b", "side", RegexOptions.IgnoreCase);
            foreach (var acronym in Acronyms)
                result = Regex.Replace(result, $@"(?<![\w-]){acronym}(?![\w-])", acronym, RegexOptions.IgnoreCase);
            result = Regex.Replace(result, @"\s{2,}", " ");
            return result.Trim();
        }

        public static List<string> Clauses(string text) =>
            Regex.Split(text ?? "", @"[,;\n]|\.\s+|\.$|\bbut\b|\balso\b", RegexOptions.IgnoreCase)
                .Select(c => c.Trim(' ', '.', '-'))
                .Where(c => c.Length > 0)
                .ToList();

        public static List<string> Tokens(string text) =>
            Regex.Matches((text ?? "").ToLowerInvariant(), @"[a-z0-9][a-z0-9\-]*")
                .Select(m => m.Value)
                .ToList();

        private static string Stem(string token) =>
            token.Length > 3 && token.EndsWith('s') && !token.EndsWith("ss") ? token[..^1] : token;

        private static HashSet<string> ContentTokens(string text) =>
            Tokens(text).Where(t => !StopWords.Contains(t)).Select(Stem).ToHashSet();

        /// <summary>Share of <paramref name="source"/>'s content words found in <paramref name="target"/>.</summary>
        public static double Coverage(string source, string target)
        {
            var wanted = ContentTokens(source);
            if (wanted.Count == 0) return 1;
            var have = ContentTokens(target);
            return wanted.Count(have.Contains) / (double)wanted.Count;
        }

        public static bool HasDefect(string clause)
        {
            var tokens = Tokens(clause);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (!DefectWords.Contains(tokens[i])) continue;
                var negated = tokens.Skip(Math.Max(0, i - 2)).Take(Math.Min(2, i)).Any(NegationWords.Contains);
                if (!negated) return true;
            }
            return false;
        }

        public static bool IsLocationOnly(string clause) =>
            !HasDefect(clause) && Tokens(clause).Count(LocationWords.Contains) >= 2;

        /// <summary>Location Remarks: split into location clauses and finding clauses.</summary>
        public static (List<string> Location, List<string> Findings) SplitLocationRemarks(string expanded)
        {
            var location = new List<string>();
            var findings = new List<string>();
            foreach (var clause in Clauses(expanded))
                (HasDefect(clause) ? findings : location).Add(clause);
            return (location, findings);
        }

        /// <summary>Remarks: split into finding clauses and location-only clauses.</summary>
        public static (List<string> Findings, List<string> Location) SplitRemarks(string expanded)
        {
            var clauses = Clauses(expanded);
            var findings = new List<string>();
            var location = new List<string>();
            if (clauses.Count < 2)
                return (clauses, location);

            foreach (var clause in clauses)
                (IsLocationOnly(clause) ? location : findings).Add(clause);
            if (findings.Count == 0)
            {
                // Everything looked like a location: leave Remarks as it is.
                return (clauses, new List<string>());
            }
            return (findings, location);
        }

        /// <summary>True when the suggestion adds a number or hazard word the surveyor never wrote.</summary>
        public static bool AddsFacts(string source, string suggestion)
        {
            var have = Tokens(source).Select(Stem).ToHashSet();
            return Tokens(suggestion).Select(Stem).Any(t =>
                !have.Contains(t) && (Regex.IsMatch(t, @"\d") || HazardWords.Contains(t)));
        }

        /// <summary>"battery kept in engine room ..." -> "engine room ...".</summary>
        public static string LocationPhrase(string clause)
        {
            var m = Regex.Match(clause, @"\b(?:kept|located|placed|fitted|installed|stored|mounted|is|are)\s+(?:in|at|on|inside|near|below|above|under)\s+(.+)$", RegexOptions.IgnoreCase);
            return m.Success && m.Groups[1].Value.Trim().Length > 0 ? m.Groups[1].Value.Trim() : clause;
        }

        public static string Frame(string text)
        {
            var m = Regex.Match(text ?? "", @"\bframe\s*(?:no\.?\s*)?(\d+[a-z]?)\b", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : "";
        }

        public static string Side(string text)
        {
            var t = (text ?? "").ToLowerInvariant();
            if (Regex.IsMatch(t, @"\bport\b")) return "Port side";
            if (Regex.IsMatch(t, @"\bstarboard\b")) return "Starboard";
            if (Regex.IsMatch(t, @"\b(centre|center)\s*line\b")) return "Centre line";
            return "";
        }

        /// <summary>Keeps a model-filled detail only if its words are in the source.</summary>
        public static string Supported(string value, string source)
        {
            var v = (value ?? "").Trim();
            return v.Length > 0 && Coverage(v, source) >= 0.99 ? v : "";
        }

        public static string RemoveFrame(string value)
        {
            var text = Regex.Replace(value ?? "", @"\s*,?\s*\b(frame|fr)\s*(no\.?\s*)?\d+[a-z]?\b", "", RegexOptions.IgnoreCase).Trim(' ', ',', '.');
            // The chip is already labelled "Near", so drop a leading "near (the)".
            return Regex.Replace(text, @"^((near|next to|close to|beside)\s+)?(the\s+)?", "", RegexOptions.IgnoreCase).Trim();
        }
    }
}
