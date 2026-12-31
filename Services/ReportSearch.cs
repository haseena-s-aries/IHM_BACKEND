using System.Globalization;
using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Natural-language report search: the filter model, a rule-based parser
    /// (used when the AI is unavailable), validation of AI filters, and the
    /// in-memory matching and grouping. No database access here.
    /// </summary>
    public static class ReportSearch
    {
        public static readonly string[] Targets = { "checkpoints", "recommendations", "pending", "reports" };
        public static readonly string[] Results = { "found", "notFound", "below", "empty" };
        public static readonly string[] Priorities = { "High", "Medium", "Low" };

        /// <summary>Kinds of pending action, mapped to the report quality check rules.</summary>
        public static readonly Dictionary<string, (string Label, string[] Rules)> PendingTypes = new()
        {
            ["notMarked"] = ("Not marked on layout", new[] { "not-marked" }),
            ["noLayout"] = ("Layout not uploaded", new[] { "area-layout-missing" }),
            ["noPhoto"] = ("Missing photo", new[] { "missing-photo", "photo-not-ticked" }),
            ["noQuantity"] = ("Missing quantity", new[] { "no-quantity" }),
            ["sampleNumber"] = ("Sample/visual number", new[] { "no-number", "duplicate-number" }),
            ["notDecided"] = ("S/V not decided", new[] { "not-decided" }),
            ["noResult"] = ("Result missing", new[] { "no-result" }),
            ["remarks"] = ("Remarks missing or vague", new[] { "missing-remarks", "vague-remarks" }),
        };

        public sealed class Filters
        {
            /// <summary>checkpoints | recommendations | pending | reports</summary>
            public string Target { get; set; } = "checkpoints";
            /// <summary>Words that must all appear (each with its synonyms), e.g. "corrosion".</summary>
            public List<string> Keywords { get; set; } = new();
            /// <summary>Hazardous material, e.g. "Asbestos", "Lead", "PCB".</summary>
            public string? Material { get; set; }
            /// <summary>found | notFound | below | empty</summary>
            public string? Result { get; set; }
            /// <summary>Recommendation priority: High | Medium | Low.</summary>
            public string? Priority { get; set; }
            /// <summary>true = open recommendations (follow-up needed).</summary>
            public bool? FollowUp { get; set; }
            /// <summary>Vessel name or IMO number.</summary>
            public string? Vessel { get; set; }
            public string? JobNumber { get; set; }
            /// <summary>Area or location, e.g. "engine room".</summary>
            public string? Area { get; set; }
            /// <summary>S (sample) | V (visual)</summary>
            public string? SampleType { get; set; }
            /// <summary>Checkpoint field that must be empty: remarks | locationRemarks.</summary>
            public string? EmptyField { get; set; }
            /// <summary>Kind of pending action (see PendingTypes), e.g. notMarked.</summary>
            public string? PendingType { get; set; }
            /// <summary>Survey date range, yyyy-MM-dd.</summary>
            public string? From { get; set; }
            public string? To { get; set; }

            [System.Text.Json.Serialization.JsonIgnore]
            public DateTime? FromDate => ParseDate(From);
            [System.Text.Json.Serialization.JsonIgnore]
            public DateTime? ToDate => ParseDate(To);

            [System.Text.Json.Serialization.JsonIgnore]
            public bool HasCheckpointFilters =>
                Keywords.Count > 0 || Material != null || Result != null || Priority != null
                || FollowUp != null || Area != null || SampleType != null || EmptyField != null;
        }

        // ---------------------------------------------------------------- validation

        /// <summary>Cleans filters from the AI or the page so only allowed values remain.</summary>
        public static Filters Normalize(Filters? f)
        {
            f ??= new Filters();
            var target = Targets.FirstOrDefault(t => string.Equals(t, (f.Target ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            var result = Results.FirstOrDefault(r => string.Equals(r, (f.Result ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            var priority = Priorities.FirstOrDefault(p => string.Equals(p, (f.Priority ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
            var sample = (f.SampleType ?? "").Trim().ToUpperInvariant() switch
            {
                "S" or "SAMPLE" or "SAMPLING" => "S",
                "V" or "VISUAL" => "V",
                _ => null,
            };
            var material = Short(f.Material, 40);
            if (material != null && Regex.IsMatch(material, @"^(any|all|none|hazardous( material)?s?|hazmat)$", RegexOptions.IgnoreCase))
                material = null;

            var keywords = (f.Keywords ?? new())
                .SelectMany(k => Regex.Split(k ?? "", @"[,;]"))
                .Select(k => Short(k, 40))
                .Where(k => k != null && Regex.IsMatch(k, @"\p{L}|\d"))
                .Select(k => k!.ToLowerInvariant())
                .Where(k => !StopWords.Contains(k))
                .Where(k => material == null || !string.Equals(k, material, StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .Take(6)
                .ToList();

            var from = ParseDate(f.From);
            var to = ParseDate(f.To);
            if (from != null && to != null && from > to) (from, to) = (to, from);

            var clean = new Filters
            {
                Target = target ?? "checkpoints",
                Keywords = keywords,
                Material = material,
                Result = result,
                Priority = priority,
                FollowUp = f.FollowUp,
                Vessel = Short(Regex.Replace(f.Vessel ?? "", @"^\s*(m\.?v\.?|mt|imo)\s*[:#]?\s*", "", RegexOptions.IgnoreCase), 80),
                JobNumber = Short(Regex.Replace(f.JobNumber ?? "", @"^\s*job\s*[:#]?\s*", "", RegexOptions.IgnoreCase), 40),
                Area = Short(f.Area, 60),
                SampleType = sample,
                EmptyField = (f.EmptyField ?? "").Trim().ToLowerInvariant() switch
                {
                    "remarks" => "remarks",
                    "locationremarks" or "location remarks" or "siteremarks" or "site remarks" => "locationRemarks",
                    _ => null,
                },
                PendingType = PendingTypes.Keys.FirstOrDefault(k => string.Equals(k, (f.PendingType ?? "").Trim(), StringComparison.OrdinalIgnoreCase)),
                From = from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                To = to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            };
            // Asking for priority or open items means recommendations.
            if (clean.Target == "checkpoints" && (clean.Priority != null || clean.FollowUp != null))
                clean.Target = "recommendations";
            // Empty remarks fields are a checkpoint search (covers every checkpoint, not only Done ones).
            if (clean.EmptyField != null)
            {
                if (clean.PendingType == "remarks") clean.PendingType = null;
                if (clean.PendingType == null && clean.Target == "pending") clean.Target = "checkpoints";
                clean.Keywords.RemoveAll(k => Regex.IsMatch(k, @"^(empty|blank|remarks?|location|site|missing|without)$"));
            }
            if (clean.PendingType != null) { clean.Target = "pending"; clean.Keywords.Clear(); clean.EmptyField = null; }
            if (clean.Target == "reports" && clean.HasCheckpointFilters) clean.Target = "checkpoints";
            return clean;
        }

        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "show", "list", "find", "get", "give", "all", "any", "every", "the", "a", "an", "of", "with", "without", "in", "on",
            "at", "for", "to", "and", "or", "which", "what", "where", "who", "that", "have", "has", "had", "is", "are", "was",
            "were", "there", "me", "my", "our", "please", "vessel", "vessels", "ship", "ships", "report", "reports",
            "checkpoint", "checkpoints", "recommendation", "recommendations", "open", "pending", "action", "actions",
            "item", "items", "found", "issue", "issues", "survey", "surveys", "job", "jobs", "ihm", "high", "medium", "low",
            "priority", "follow", "followup", "follow-up", "needed", "required", "last", "this", "month", "year", "week",
            "today", "from", "since", "between", "containing", "contain", "contains", "onboard", "board",
        };

        // ---------------------------------------------------------------- rule-based parser

        private static readonly (string Pattern, string Material)[] KnownMaterials =
        {
            (@"asbestos", "Asbestos"),
            (@"\bpcbs?\b|polychlorinated", "PCB"),
            (@"\bods\b|ozone", "ODS"),
            (@"\btbt\b|organotin|anti-?fouling", "TBT"),
            (@"\bpfos\b", "PFOS"),
            (@"\bhbcdd?\b", "HBCDD"),
            (@"\blead\b", "Lead"),
            (@"mercury", "Mercury"),
            (@"cadmium", "Cadmium"),
            (@"chromium|\bcr ?vi\b", "Chromium"),
            (@"radioactive", "Radioactive"),
            (@"\bpbbs?\b|\bpbdes?\b", "PBB"),
            (@"chlorinated paraffin|\bsccp\b", "Chlorinated paraffins"),
        };

        /// <summary>Simple rules when the AI is not available: keywords plus common words.</summary>
        public static Filters ParseWithRules(string question, DateTime today)
        {
            var q = " " + (question ?? "").Trim() + " ";
            var lower = q.ToLowerInvariant();
            var f = new Filters();

            foreach (var (pattern, material) in KnownMaterials)
                if (Regex.IsMatch(lower, pattern)) { f.Material = material; break; }

            if (Regex.IsMatch(lower, @"pending action|not marked|unmarked|marking|layout|not uploaded|missing (photo|layout|quantit|sample|number|marker)|without (a )?(photo|quantity|number)|no (photo|quantity|sample number)|quality|incomplete|not decided"))
                f.Target = "pending";
            else if (Regex.IsMatch(lower, @"recommendation|follow[- ]?up|priority|\bopen\b"))
                f.Target = "recommendations";

            f.EmptyField =
                Regex.IsMatch(lower, @"(empty|blank|no|without|missing) (location|site) remark|(location|site) remarks? (is |are )?(empty|blank|missing)") ? "locationRemarks"
                : Regex.IsMatch(lower, @"(empty|blank|without|missing) remark|\bno remark|remarks? (is |are )?(empty|blank|missing)") ? "remarks"
                : null;
            f.PendingType = f.EmptyField != null ? null :
                Regex.IsMatch(lower, @"layout (is )?not uploaded|no layout|layout missing|without (a )?layout|missing layout") ? "noLayout"
                : Regex.IsMatch(lower, @"not marked|unmarked|no mark|without mark|marking (is )?missing") ? "notMarked"
                : Regex.IsMatch(lower, @"(no|without|missing) (\w+ )?(photo|image|picture)|photo(s)? (not|missing)|not ticked") ? "noPhoto"
                : Regex.IsMatch(lower, @"(no|without|missing) (\w+ )?quantit|quantit\w* (missing|empty)") ? "noQuantity"
                : Regex.IsMatch(lower, @"(no|without|missing|duplicate) (sample |visual )?number|number (missing|not entered)") ? "sampleNumber"
                : Regex.IsMatch(lower, @"not decided|undecided") ? "notDecided"
                : Regex.IsMatch(lower, @"(no|without|missing) result|result (missing|empty)") ? "noResult"
                : Regex.IsMatch(lower, @"(no|without|missing|empty|vague) remark") ? "remarks"
                : null;
            if (f.PendingType != null) f.Target = "pending";
            if (f.PendingType != "notDecided")
            {
                var vis = Regex.IsMatch(lower, @"\bvisual"); var smp = Regex.IsMatch(lower, @"\bsamples?\b|\bsampling\b");
                if (vis != smp) f.SampleType = vis ? "V" : "S";
            }

            if (Regex.IsMatch(lower, @"\bopen\b|follow[- ]?up (needed|required)|needs? follow[- ]?up|pending recommendation")) f.FollowUp = true;
            var pr = Regex.Match(lower, @"\b(high|medium|low)[- ]priority|priority[: ]+(high|medium|low)\b");
            if (pr.Success)
                f.Priority = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(pr.Groups[1].Success && pr.Groups[1].Value.Length > 0 ? pr.Groups[1].Value : pr.Groups[2].Value);

            if (Regex.IsMatch(lower, @"below threshold")) f.Result = "below";
            else if (f.Material != null && Regex.IsMatch(lower, @"\b(no|not|without|free)\b")) f.Result = "notFound";
            else if (f.Material != null) f.Result = "found";

            var imo = Regex.Match(q, @"\b(?:imo\s*[:#]?\s*)?(\d{7})\b", RegexOptions.IgnoreCase);
            if (imo.Success) f.Vessel = imo.Groups[1].Value;
            var mv = Regex.Match(q, @"\b(?:m\.?v\.?|mt|vessel)\s+([A-Z0-9][\w\-]*(?:\s+[A-Z0-9][\w\-]*){0,3})", RegexOptions.None);
            if (!imo.Success && mv.Success) f.Vessel = mv.Groups[1].Value.Trim();

            if (Regex.IsMatch(lower, @"engine room|\ber\b")) f.Area = "engine room";

            if (Regex.IsMatch(lower, @"last month"))
            {
                var first = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
                f.From = first.ToString("yyyy-MM-dd"); f.To = first.AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd");
            }
            else if (Regex.IsMatch(lower, @"this month"))
            {
                f.From = new DateTime(today.Year, today.Month, 1).ToString("yyyy-MM-dd"); f.To = today.ToString("yyyy-MM-dd");
            }
            else if (Regex.IsMatch(lower, @"this year"))
            {
                f.From = new DateTime(today.Year, 1, 1).ToString("yyyy-MM-dd"); f.To = today.ToString("yyyy-MM-dd");
            }
            var year = Regex.Match(lower, @"\b(?:in|during|of)\s+(20\d\d)\b");
            if (year.Success) { f.From = $"{year.Groups[1].Value}-01-01"; f.To = $"{year.Groups[1].Value}-12-31"; }

            var removed = Regex.Replace(lower, @"engine room|below threshold|last month|this month|this year|high priority|medium priority|low priority|follow[- ]?up|pending action", " ");
            foreach (var (pattern, _) in KnownMaterials) removed = Regex.Replace(removed, pattern, " ");
            if (f.Vessel != null) removed = removed.Replace(f.Vessel.ToLowerInvariant(), " ");
            f.Keywords = Regex.Matches(removed, @"[\p{L}][\p{L}\-]{2,}")
                .Select(m => m.Value)
                .Where(w => !StopWords.Contains(w) && !Regex.IsMatch(w, @"^(m\.?v|mt|imo|no|not|free)$"))
                .Distinct()
                .Take(4)
                .ToList();
            return Normalize(f);
        }

        /// <summary>
        /// Rules path: if the question names one of the user's vessels, use it as the
        /// vessel filter and drop its words from the keywords.
        /// </summary>
        public static Filters ApplyKnownVessel(Filters f, string question, IEnumerable<string> vesselNames)
        {
            if (f.Vessel != null) return f;
            static string Norm(string s) => " " + Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\d]+", " ").Trim() + " ";
            var q = Norm(question);
            var hit = vesselNames
                .Where(n => !string.IsNullOrWhiteSpace(n) && Norm(n).Trim().Length >= 3)
                .OrderByDescending(n => n.Length)
                .FirstOrDefault(n => q.Contains(Norm(n)));
            if (hit == null) return f;
            var words = Norm(hit).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            f.Vessel = hit.Trim();
            f.Keywords = f.Keywords.Where(k => !words.Contains(k.ToLowerInvariant())).ToList();
            return f;
        }

        // ---------------------------------------------------------------- matching

        public sealed class CheckpointRow
        {
            public int Id { get; set; }
            public int JobId { get; set; }
            public int AreaId { get; set; }
            public string? AreaName { get; set; }
            public string? SampleNo { get; set; }
            public string? SamplingCheck { get; set; }
            public string? VisualCheck { get; set; }
            public string? EquipmentName { get; set; }
            public string? Component { get; set; }
            public string? Location { get; set; }
            public string? Description { get; set; }
            public string? HazardousMaterial { get; set; }
            public string? CheckResult { get; set; }
            public string? Remarks { get; set; }
            public string? LocationRemarks { get; set; }
            public string? RecAction { get; set; }
            public string? RecSteps { get; set; }
            public string? RecPriority { get; set; }
            public bool? RecFollowUp { get; set; }
        }

        private static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
        {
            ["corrosion"] = new[] { "corros", "rust" },
            ["corroded"] = new[] { "corros", "rust" },
            ["rust"] = new[] { "rust", "corros" },
            ["rusty"] = new[] { "rust", "corros" },
            ["crack"] = new[] { "crack", "fractur" },
            ["cracked"] = new[] { "crack", "fractur" },
            ["cracks"] = new[] { "crack", "fractur" },
            ["leak"] = new[] { "leak", "seep", "drip" },
            ["leakage"] = new[] { "leak", "seep", "drip" },
            ["leaking"] = new[] { "leak", "seep", "drip" },
            ["paint"] = new[] { "paint", "coating" },
            ["coating"] = new[] { "coating", "paint" },
            ["peeling"] = new[] { "peel", "flak" },
            ["damage"] = new[] { "damag", "broken", "torn" },
            ["damaged"] = new[] { "damag", "broken", "torn" },
            ["broken"] = new[] { "broken", "damag", "crack" },
            ["deformation"] = new[] { "deform", "bent", "dent" },
            ["deformed"] = new[] { "deform", "bent", "dent" },
            ["bent"] = new[] { "bent", "deform" },
            ["missing"] = new[] { "missing" },
            ["swollen"] = new[] { "swollen", "bulg" },
            ["insulation"] = new[] { "insulation", "lagging" },
            ["lagging"] = new[] { "lagging", "insulation" },
            ["battery"] = new[] { "batter" },
            ["batteries"] = new[] { "batter" },
            ["gasket"] = new[] { "gasket" },
            ["ladder"] = new[] { "ladder" },
        };

        private static string[] Terms(string keyword)
        {
            if (Synonyms.TryGetValue(keyword, out var s)) return s;
            // Simple stem: "pipes" -> "pipe", "leaks" -> "leak".
            var k = keyword.ToLowerInvariant();
            if (k.Length > 4 && k.EndsWith("es") && !k.EndsWith("ses")) return new[] { k[..^2], k };
            if (k.Length > 3 && k.EndsWith("s") && !k.EndsWith("ss")) return new[] { k[..^1] };
            return new[] { k };
        }

        private static bool HasWordStart(string text, string term) =>
            Regex.IsMatch(text, @"(?<![\p{L}\d])" + Regex.Escape(term), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool MatchesKeywords(string text, IReadOnlyList<string> keywords) =>
            keywords.All(k => Terms(k).Any(t => HasWordStart(text, t)));

        public static bool MatchesMaterial(string? material, string wanted)
        {
            var m = material ?? "";
            if (m.Length == 0) return false;
            var hit = KnownMaterials.FirstOrDefault(x => string.Equals(x.Material, wanted, StringComparison.OrdinalIgnoreCase));
            return hit.Pattern != null
                ? Regex.IsMatch(m, hit.Pattern, RegexOptions.IgnoreCase) || HasWordStart(m, wanted)
                : HasWordStart(m, wanted);
        }

        private static string SearchText(CheckpointRow c) => string.Join(" \n ",
            c.Remarks, c.LocationRemarks, c.EquipmentName, c.Component, c.Description, c.Location,
            c.AreaName, c.HazardousMaterial, c.RecAction, c.RecSteps);

        public static bool IsSample(CheckpointRow c) =>
            Regex.IsMatch((c.SampleNo ?? "").Trim(), @"^S", RegexOptions.IgnoreCase) || !string.IsNullOrWhiteSpace(c.SamplingCheck);

        public static bool IsVisual(CheckpointRow c) =>
            Regex.IsMatch((c.SampleNo ?? "").Trim(), @"^V", RegexOptions.IgnoreCase) || (!IsSample(c) && !string.IsNullOrWhiteSpace(c.VisualCheck));

        /// <summary>Checkpoint rows that match the filters (target checkpoints or recommendations).</summary>
        public static IEnumerable<CheckpointRow> Match(Filters f, IEnumerable<CheckpointRow> rows)
        {
            foreach (var c in rows)
            {
                var hasRec = !string.IsNullOrWhiteSpace(c.RecAction);
                if (f.Target == "recommendations" && !hasRec) continue;
                if (f.Priority != null && !(hasRec && string.Equals(c.RecPriority, f.Priority, StringComparison.OrdinalIgnoreCase))) continue;
                if (f.FollowUp != null && !(hasRec && (c.RecFollowUp ?? false) == f.FollowUp.Value)) continue;
                if (f.Material != null && !MatchesMaterial(c.HazardousMaterial, f.Material)) continue;
                if (f.Result != null && !ResultMatches(c.CheckResult, f.Result)) continue;
                if (f.SampleType == "S" && !IsSample(c)) continue;
                if (f.SampleType == "V" && !IsVisual(c)) continue;
                if (f.EmptyField == "remarks" && !string.IsNullOrWhiteSpace(c.Remarks)) continue;
                if (f.EmptyField == "locationRemarks" && !string.IsNullOrWhiteSpace(c.LocationRemarks)) continue;
                if (f.Area != null && !MatchesKeywords(string.Join(" ", c.AreaName, c.Location, c.LocationRemarks),
                        Regex.Split(f.Area.ToLowerInvariant(), @"\s+").Where(w => w.Length > 1).ToList())) continue;
                if (f.Keywords.Count > 0 && !MatchesKeywords(SearchText(c), f.Keywords)) continue;
                yield return c;
            }
        }

        public static bool ResultMatches(string? checkResult, string wanted) => wanted switch
        {
            "found" => ReportSummaryBuilder.ResultKind(checkResult) == "found",
            "notFound" => ReportSummaryBuilder.ResultKind(checkResult) == "no",
            "below" => ReportSummaryBuilder.ResultKind(checkResult) == "below",
            "empty" => ReportSummaryBuilder.ResultKind(checkResult) == "empty",
            _ => true,
        };

        /// <summary>Pending actions from the report quality check that match the filters.</summary>
        public static IEnumerable<ReportQualityCheck.Issue> MatchIssues(Filters f, IEnumerable<ReportQualityCheck.Issue> issues)
        {
            var rules = f.PendingType != null && PendingTypes.TryGetValue(f.PendingType, out var t) ? t.Rules : null;
            foreach (var i in issues)
            {
                if (i.Level == "info") continue;
                if (rules != null && !rules.Contains(i.Rule)) continue;
                var text = i.Label + " " + i.Message;
                if (f.Area != null && !MatchesKeywords(text, Regex.Split(f.Area.ToLowerInvariant(), @"\s+").Where(w => w.Length > 1).ToList())) continue;
                // The kind already says what is wanted; keywords then only add noise.
                if (rules == null && f.Keywords.Count > 0 && !MatchesKeywords(text, f.Keywords)) continue;
                yield return i;
            }
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>Short readable description of the filters, e.g. for a notice.</summary>
        public static List<string> Describe(Filters f)
        {
            var list = new List<string>
            {
                f.Target switch
                {
                    "recommendations" => "Recommendations",
                    "pending" => "Pending actions",
                    "reports" => "Reports",
                    _ => "Checkpoints",
                },
            };
            list.AddRange(f.Keywords.Select(k => $"\"{k}\""));
            if (f.Material != null) list.Add("Material: " + f.Material);
            if (f.Result != null) list.Add(f.Result switch
            {
                "found" => "Result: found",
                "notFound" => "Result: not found",
                "below" => "Result: below threshold",
                _ => "Result: empty",
            });
            if (f.Priority != null) list.Add("Priority: " + f.Priority);
            if (f.FollowUp == true) list.Add("Open (follow-up needed)");
            if (f.FollowUp == false) list.Add("No follow-up");
            if (f.Vessel != null) list.Add("Vessel: " + f.Vessel);
            if (f.JobNumber != null) list.Add("Job: " + f.JobNumber);
            if (f.Area != null) list.Add("Area: " + f.Area);
            if (f.SampleType != null) list.Add(f.SampleType == "S" ? "Samples" : "Visual");
            if (f.PendingType != null) list.Add(PendingTypes[f.PendingType].Label);
            if (f.EmptyField != null) list.Add(f.EmptyField == "remarks" ? "Remarks empty" : "Location remarks empty");
            if (f.From != null || f.To != null) list.Add($"Date: {f.From ?? "…"} to {f.To ?? "…"}");
            return list;
        }

        public static string Snippet(string? text, int max = 180)
        {
            var s = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
            return s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
        }

        private static string? Short(string? value, int max)
        {
            var s = Regex.Replace((value ?? "").Trim(), @"\s+", " ");
            if (s.Length == 0) return null;
            return s.Length > max ? s[..max].Trim() : s;
        }

        private static DateTime? ParseDate(string? value) =>
            DateTime.TryParseExact((value ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d : null;
    }
}
