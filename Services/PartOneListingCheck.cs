using System.Globalization;
using System.Text.RegularExpressions;

namespace Survey_Certification_App.Services
{
    /// <summary>
    /// Read-only checks run before the IHM report is generated, so that the
    /// Part I tables (I-1 paints, I-2 equipment, I-3 structure) list the right
    /// items. No AI: fixed rules only. Nothing is changed or saved.
    ///
    /// Table I-2 is built from checkpoints whose "Result of check" is "Yes"
    /// (plus rows edited / added on the report page). These rules use the same
    /// test, so what they say matches what the report will print.
    /// </summary>
    public static class PartOneListingCheck
    {
        public const string Problem = "problem";
        public const string Warning = "warning";
        public const string Info = "info";

        public sealed class CheckpointInput
        {
            public int Id { get; init; }
            public string? SampleNo { get; init; }
            public string? TableType { get; init; }
            public string? HazardousMaterial { get; init; }
            public string? Location { get; init; }
            public string? EquipmentName { get; init; }
            public string? Component { get; init; }
            public string? UnitKg { get; init; }
            public string? QuantityNo { get; init; }
            public string? TotalKg { get; init; }
            public string? SamplingCheck { get; init; }
            public string? VisualCheck { get; init; }
            public string? CheckResult { get; init; }
        }

        /// <summary>A row saved on the report page for table I-2.</summary>
        public sealed class EquipmentRowInput
        {
            public int? CheckpointId { get; init; }
            public bool IsHidden { get; init; }
            public string? EquipmentName { get; init; }
            public string? Location { get; init; }
            public string? MaterialClassification { get; init; }
            public string? PartsWereUsed { get; init; }
            public string? UnitKg { get; init; }
            public string? QuantityNo { get; init; }
            public string? TotalKg { get; init; }
        }

        public sealed class SimpleRowInput
        {
            public string? Name { get; init; }
            public string? Location { get; init; }
            public string? MaterialClassification { get; init; }
            public string? Quantity { get; init; }
        }

        public sealed class Issue
        {
            public string Level { get; init; } = Info;
            public string Table { get; init; } = "";
            public string Code { get; init; } = "";
            public int? CheckpointId { get; init; }
            public string SampleNo { get; init; } = "";
            public string Item { get; init; } = "";
            public string Message { get; init; } = "";
        }

        public sealed class Summary
        {
            public int Checkpoints { get; init; }
            public int ListedInI2 { get; init; }
            public int NotContained { get; init; }
            public int BelowThreshold { get; init; }
            public int ResultMissing { get; init; }
            public int ManualI2Rows { get; init; }
            public int I1Rows { get; init; }
            public int I3Rows { get; init; }
        }

        public sealed class Result
        {
            public Summary Summary { get; init; } = new();
            public int Problems { get; init; }
            public int Warnings { get; init; }
            public List<Issue> Issues { get; init; } = new();
        }

        private static readonly string[] TableAWords = { "asbestos", "pcb", "polychlorinated biphenyl", "ods", "ozone", "cfc", "halon", "hcfc", "tbt", "tributyltin", "organotin", "cybutryne", "pfos" };
        private static readonly Regex PaintWords = new(@"\b(paint|paints|coating|coatings|primer|anti-?fouling|varnish)\b", RegexOptions.IgnoreCase);
        private static readonly Regex StructureWords = new(@"\b(hull|ship'?s structure|structural steel|shell plating)\b", RegexOptions.IgnoreCase);
        private static readonly Regex FoundWords = new(@"\b(contain(s|ing|ed)?|detected|present|found|above threshold)\b", RegexOptions.IgnoreCase);
        private static readonly Regex NegativeWords = new(@"\b(not detected|no |none|nil|absent|not contain|not present|not found|below threshold)", RegexOptions.IgnoreCase);

        /// <summary>Same test as the report: Result of check equals "Yes".</summary>
        public static bool IsListedResult(string? result) =>
            string.Equals((result ?? "").Trim(), "yes", StringComparison.OrdinalIgnoreCase);

        public static bool IsNo(string? result) =>
            string.Equals((result ?? "").Trim(), "no", StringComparison.OrdinalIgnoreCase);

        public static bool IsBelowThreshold(string? result) =>
            (result ?? "").Contains("below threshold", StringComparison.OrdinalIgnoreCase) ||
            (result ?? "").Contains("below the threshold", StringComparison.OrdinalIgnoreCase);

        public static bool IsBlank(string? value)
        {
            var v = (value ?? "").Trim();
            return v.Length == 0 || v == "-" || v == "--" || v.Equals("n/a", StringComparison.OrdinalIgnoreCase) || v.Equals("na", StringComparison.OrdinalIgnoreCase);
        }

        public static decimal? Number(string? value)
        {
            if (IsBlank(value)) return null;
            var m = Regex.Match(value!, @"-?\d+(?:[.,]\d+)?");
            if (!m.Success) return null;
            return decimal.TryParse(m.Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
        }

        private static bool IsTableA(string? material, string? tableType)
        {
            var t = (tableType ?? "").Trim();
            if (t.Equals("A", StringComparison.OrdinalIgnoreCase)) return true;
            var m = " " + (material ?? "").ToLowerInvariant() + " ";
            return TableAWords.Any(w => Regex.IsMatch(m, $@"[^a-z]{Regex.Escape(w)}[^a-z]"));
        }

        private static string Join(params string?[] parts) =>
            string.Join(", ", parts.Where(p => !IsBlank(p)).Select(p => p!.Trim()));

        public static Result Run(
            IReadOnlyList<CheckpointInput> checkpoints,
            IReadOnlyList<EquipmentRowInput> savedI2Rows,
            IReadOnlyList<SimpleRowInput> i1Rows,
            IReadOnlyList<SimpleRowInput> i3Rows)
        {
            var issues = new List<Issue>();
            var savedByCheckpoint = savedI2Rows
                .Where(x => x.CheckpointId.HasValue)
                .GroupBy(x => x.CheckpointId!.Value)
                .ToDictionary(g => g.Key, g => g.Last());

            int listed = 0, no = 0, below = 0, missing = 0;

            foreach (var cp in checkpoints)
            {
                var item = Join(cp.EquipmentName, cp.Component, cp.Location);
                var sample = (cp.SampleNo ?? "").Trim();
                void Add(string level, string table, string code, string message) => issues.Add(new Issue
                {
                    Level = level, Table = table, Code = code, CheckpointId = cp.Id,
                    SampleNo = sample, Item = item, Message = message,
                });

                var result = (cp.CheckResult ?? "").Trim();

                if (IsListedResult(result))
                {
                    savedByCheckpoint.TryGetValue(cp.Id, out var saved);
                    if (saved?.IsHidden == true)
                    {
                        Add(Problem, "I-2", "listed-but-removed",
                            "Result is 'Yes', but this row was removed from table I-2 on the report page. It will NOT be in the report. Restore the row, or change the Result if it is wrong.");
                        continue;
                    }
                    listed++;

                    var material = saved?.MaterialClassification ?? cp.HazardousMaterial;
                    var name = saved?.EquipmentName ?? cp.EquipmentName;
                    var parts = saved?.PartsWereUsed ?? cp.Component;
                    var location = saved?.Location ?? cp.Location;
                    var unit = saved?.UnitKg ?? cp.UnitKg;
                    var qty = saved?.QuantityNo ?? cp.QuantityNo;
                    var total = saved?.TotalKg ?? cp.TotalKg;

                    if (IsBlank(material))
                        Add(Problem, "I-2", "material-missing", "Listed in table I-2 but the hazardous material is empty.");
                    if (IsBlank(location))
                        Add(Warning, "I-2", "location-missing", "Listed in table I-2 but the location is empty.");
                    if (IsBlank(name) && IsBlank(parts))
                        Add(Warning, "I-2", "name-missing", "Listed in table I-2 but the equipment name and part are empty.");

                    var u = Number(unit); var n = Number(qty); var t = Number(total);
                    if (t is null && (u is null || n is null))
                        Add(Warning, "I-2", "quantity-missing", "Quantity is missing (Unit kg / No. / Total kg). Enter it, or the table shows '-'.");
                    else if (u is not null && n is not null && t is not null)
                    {
                        var expected = u.Value * n.Value;
                        if (Math.Abs(expected - t.Value) > Math.Max(0.01m, expected * 0.01m))
                            Add(Warning, "I-2", "total-mismatch",
                                $"Total kg is {t.Value.ToString(CultureInfo.InvariantCulture)}, but Unit kg × No. = {u.Value.ToString(CultureInfo.InvariantCulture)} × {n.Value.ToString(CultureInfo.InvariantCulture)} = {expected.ToString("0.###", CultureInfo.InvariantCulture)}.");
                    }

                    if (PaintWords.IsMatch(Join(name, parts, cp.EquipmentName, cp.Component)))
                        Add(Warning, "I-2", "looks-like-paint", "This looks like a paint / coating. Paints usually belong in table I-1, not I-2.");
                    else if (StructureWords.IsMatch(Join(name, parts, cp.EquipmentName, cp.Component)))
                        Add(Warning, "I-2", "looks-like-structure", "This looks like ship structure / hull. It usually belongs in table I-3, not I-2.");

                    if (IsTableA(material, cp.TableType))
                        Add(Info, "I-2", "table-a-found", "Table A material (e.g. asbestos, PCB, ODS) is listed as found. Please double-check the result and the lab report.");

                    if (IsBlank(cp.SamplingCheck) && IsBlank(cp.VisualCheck))
                        Add(Warning, "I-2", "procedure-missing", "Sample / Visual is not decided for this checkpoint.");
                    continue;
                }

                if (IsBlank(result))
                {
                    missing++;
                    Add(Warning, "-", "result-missing", "Result of check is empty, so this item is not in Part I. Enter 'Yes' or 'No'.");
                    continue;
                }
                if (IsNo(result)) { no++; continue; }
                if (IsBelowThreshold(result)) { below++; continue; }

                if (FoundWords.IsMatch(result) && !NegativeWords.IsMatch(result))
                {
                    Add(Problem, "I-2", "found-but-not-yes",
                        $"Result says \"{Short(result)}\", which reads as found, but it is not exactly 'Yes', so the item is NOT in table I-2. Change the Result to 'Yes' if it should be listed.");
                }
                else if (!NegativeWords.IsMatch(result))
                {
                    Add(Warning, "-", "result-unclear",
                        $"Result \"{Short(result)}\" is not 'Yes' or 'No', so the item is not in Part I. Please check it.");
                }
                else no++;
            }

            var manual = savedI2Rows.Where(x => !x.CheckpointId.HasValue && !x.IsHidden).ToList();
            foreach (var row in manual)
            {
                var item = Join(row.EquipmentName, row.PartsWereUsed, row.Location);
                if (string.IsNullOrEmpty(item) && IsBlank(row.MaterialClassification)) continue;
                if (IsBlank(row.MaterialClassification))
                    issues.Add(new Issue { Level = Problem, Table = "I-2", Code = "material-missing", Item = item, Message = "Row added on the report page has no hazardous material." });
                if (Number(row.TotalKg) is null && (Number(row.UnitKg) is null || Number(row.QuantityNo) is null))
                    issues.Add(new Issue { Level = Warning, Table = "I-2", Code = "quantity-missing", Item = item, Message = "Row added on the report page has no quantity." });
            }

            void CheckSimple(IReadOnlyList<SimpleRowInput> rows, string table)
            {
                foreach (var row in rows)
                {
                    var item = Join(row.Name, row.Location);
                    if (string.IsNullOrEmpty(item) && IsBlank(row.MaterialClassification) && IsBlank(row.Quantity)) continue;
                    if (IsBlank(row.MaterialClassification))
                        issues.Add(new Issue { Level = Problem, Table = table, Code = "material-missing", Item = item, Message = $"Row in table {table} has no hazardous material." });
                    if (IsBlank(row.Location))
                        issues.Add(new Issue { Level = Warning, Table = table, Code = "location-missing", Item = item, Message = $"Row in table {table} has no location." });
                    if (IsBlank(row.Quantity))
                        issues.Add(new Issue { Level = Warning, Table = table, Code = "quantity-missing", Item = item, Message = $"Row in table {table} has no quantity." });
                }
            }
            CheckSimple(i1Rows, "I-1");
            CheckSimple(i3Rows, "I-3");

            var order = new Dictionary<string, int> { [Problem] = 0, [Warning] = 1, [Info] = 2 };
            var sorted = issues
                .Select((x, i) => (x, i))
                .OrderBy(p => order[p.x.Level]).ThenBy(p => p.i)
                .Select(p => p.x)
                .ToList();

            return new Result
            {
                Summary = new Summary
                {
                    Checkpoints = checkpoints.Count,
                    ListedInI2 = listed,
                    NotContained = no,
                    BelowThreshold = below,
                    ResultMissing = missing,
                    ManualI2Rows = manual.Count,
                    I1Rows = i1Rows.Count(r => !IsBlank(r.Name) || !IsBlank(r.MaterialClassification)),
                    I3Rows = i3Rows.Count(r => !IsBlank(r.Name) || !IsBlank(r.MaterialClassification)),
                },
                Problems = sorted.Count(x => x.Level == Problem),
                Warnings = sorted.Count(x => x.Level == Warning),
                Issues = sorted,
            };
        }

        private static string Short(string value) => value.Length <= 60 ? value : value[..57] + "...";
    }
}
