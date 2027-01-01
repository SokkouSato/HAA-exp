using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Haa.Core.Formation;
using Haa.Core.Interface;

namespace Haa.Core.Tests;

internal static class FormationTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        runner.Add("Formation.CatalogLoadsRealCharactersAndAr", () => CatalogLoadsRealCharactersAndAr(repoRoot));
        runner.Add("Formation.FormulaEvaluatorValidAndInvalid", FormulaEvaluatorValidAndInvalid);
        runner.Add("Formation.TeamPresetLegacyRoundTripAndSupportSwap", () => TeamPresetLegacyRoundTripAndSupportSwap(repoRoot));
        runner.Add("Formation.ShareCodecEncodeDecodeRoundTrip", ShareCodecEncodeDecodeRoundTrip);
        runner.Add("Formation.ShareCodecRejectsOversizedAndGzipBombPayloads", ShareCodecRejectsOversizedAndGzipBombPayloads);
        runner.Add("Formation.FightActionValidatorAcceptsValidAndRejectsInvalid", FightActionValidatorAcceptsValidAndRejectsInvalid);
        runner.Add("Formation.IndentedRuleTreeEvaluatorMatchesPythonSemantics", IndentedRuleTreeEvaluatorMatchesPythonSemantics);
        runner.Add("Formation.CustomRegexFilterExpressionEvaluator", CustomRegexFilterExpressionEvaluator);
        runner.Add("Formation.CustomRegexFilterRejectsPathologicalAndUnsafePatterns", CustomRegexFilterRejectsPathologicalAndUnsafePatterns);
        runner.Add("Formation.ExpressionParserLengthAndRecursionDepthLimits", ExpressionParserLengthAndRecursionDepthLimits);
        runner.Add("Formation.FormulaEvaluatorGoldenSuiteMatchesPythonSemantics", () => FormulaEvaluatorGoldenSuiteMatchesPythonSemantics(repoRoot));
        runner.Add("Formation.SupportRuleContractGoldenSuiteMatchesPythonSemantics", () => SupportRuleContractGoldenSuiteMatchesPythonSemantics(repoRoot));
        runner.Add("Formation.CatalogIconIndexMatchesOriginalParserItemForItem", () => CatalogIconIndexMatchesOriginalParserItemForItem(repoRoot));
        runner.Add("Formation.CatalogIconIndexFallbackOnMissingOrPartialMiss", CatalogIconIndexFallbackOnMissingOrPartialMiss);
        runner.Add("Formation.CatalogFallsBackToAvatarAtlasWhenLooseIconsPruned", CatalogFallsBackToAvatarAtlasWhenLooseIconsPruned);
        runner.Add("Formation.CatalogLoadLatencyP95Under30Ms", () => CatalogLoadLatencyP95Under30Ms(repoRoot));
        runner.Add("Formation.ThreeIndependentDomains_SerializeStrictValidateAndRoundTrip", ThreeIndependentDomains_SerializeStrictValidateAndRoundTrip);
        runner.Add("Formation.StrictImportValidator_RejectsWrongTypeBadVersionMissingFieldsAndIllegalValues", StrictImportValidator_RejectsWrongTypeBadVersionMissingFieldsAndIllegalValues);
        runner.Add("Formation.LegacyPresetMigration_SplitsCoupledFileIntoThreeDomainsIdempotently", LegacyPresetMigration_SplitsCoupledFileIntoThreeDomainsIdempotently);
    }

    private static void CatalogLoadsRealCharactersAndAr(string repoRoot)
    {
        var catalog = FormationCatalog.Load(repoRoot);

        Assert.True(catalog.Characters.Count >= 700, $"Expected >= 700 character entries, got {catalog.Characters.Count}");
        Assert.True(catalog.ArCards.Count >= 250, $"Expected >= 250 AR entries, got {catalog.ArCards.Count}");
        Assert.True(catalog.Communities.Count >= 18, $"Expected >= 18 communities, got {catalog.Communities.Count}");
        Assert.Equal(12, catalog.SupportElements.Count);

        var masakado = catalog.FindCharacter("masakado", 2);
        Assert.NotNull(masakado);
        Assert.True(File.Exists(masakado!.IconPath), $"Expected masakado icon to exist: {masakado.IconPath}");

        var coinAr = catalog.FindAr("ar_andvari_alberich");
        Assert.NotNull(coinAr);
        Assert.True(coinAr!.HasDropBoost, "Expected ar_andvari_alberich to carry drop-boost effect");
        Assert.True(File.Exists(coinAr.IconPath), $"Expected AR icon to exist: {coinAr.IconPath}");
    }

    private static void FormulaEvaluatorValidAndInvalid()
    {
        var ok = SupportFormulaEvaluator.Evaluate("0.4 * HP + 0.6 * ATK");
        Assert.True(ok.IsValid, ok.Error);
        Assert.True(Math.Abs(ok.Score - 8400.0) < 0.001, $"Expected 8400, got {ok.Score}");
        Assert.True(ok.UsedVariables.Contains("HP") && ok.UsedVariables.Contains("ATK"));

        var abbrevFormula = SupportFormulaEvaluator.Evaluate("ATK + 500 * ARLV + LV + SKL + SA + FRD * 10");
        Assert.True(abbrevFormula.IsValid, abbrevFormula.Error);
        Assert.True(abbrevFormula.UsedVariables.Contains("AR_Lv"));
        Assert.True(abbrevFormula.UsedVariables.Contains("S.A.Lv"));
        Assert.True(abbrevFormula.UsedVariables.Contains("is_friend"));

        var badSpecialDot = SupportFormulaEvaluator.Evaluate("S.A.Lv + 10");
        Assert.False(badSpecialDot.IsValid, "Variable with dots must be rejected in favor of standard aliases");

        var underscoreAlias = SupportFormulaEvaluator.Evaluate("AR_Lv * 10");
        Assert.True(underscoreAlias.IsValid, underscoreAlias.Error);
        Assert.True(Math.Abs(underscoreAlias.Score - 500.0) < 0.001, $"Expected 500, got {underscoreAlias.Score}");
        Assert.True(underscoreAlias.UsedVariables.Contains("AR_Lv"));

        var bad = SupportFormulaEvaluator.Evaluate("0.4 * UNKNOWN + 1");
        Assert.False(bad.IsValid, "Unknown variable should fail validation");
    }

    private static void FormulaEvaluatorGoldenSuiteMatchesPythonSemantics(string repoRoot)
    {
        var goldenPath = Path.Combine(repoRoot, "tests", "shared", "support_formula_golden.json");
        Assert.True(File.Exists(goldenPath), $"Golden suite missing: {goldenPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(goldenPath));
        var root = doc.RootElement;
        var tolerance = root.GetProperty("tolerance").GetDouble();

        var defaultStats = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("defaultStats").EnumerateObject())
            defaultStats[prop.Name] = prop.Value.GetDouble();

        // 1. Verify exact alias table parity (23 entries).
        var expectedAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("expectedAliases").EnumerateObject())
            expectedAliases[prop.Name] = prop.Value.GetString() ?? "";

        Assert.Equal(expectedAliases.Count, SupportFormulaEvaluator.Aliases.Count);
        foreach (var (alias, canonical) in expectedAliases)
        {
            Assert.True(SupportFormulaEvaluator.Aliases.TryGetValue(alias, out var actualCanonical), $"Missing alias: {alias}");
            Assert.Equal(canonical, actualCanonical);
        }

        // 2. Verify every golden case.
        var cases = root.GetProperty("cases");
        int total = 0;
        int passed = 0;
        var failures = new List<string>();

        foreach (var c in cases.EnumerateArray())
        {
            total++;
            var id = c.GetProperty("id").GetString() ?? $"case_{total}";
            var expr = c.GetProperty("expr").GetString() ?? "";
            var expectValid = c.GetProperty("valid").GetBoolean();

            Dictionary<string, double> stats = defaultStats;
            if (c.TryGetProperty("stats", out var statsEl))
            {
                stats = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in statsEl.EnumerateObject())
                    stats[p.Name] = p.Value.GetDouble();
            }

            var res = SupportFormulaEvaluator.Evaluate(expr, stats);
            if (res.IsValid != expectValid)
            {
                failures.Add($"{id}: expr='{expr}' expected valid={expectValid}, got valid={res.IsValid} (err='{res.Error}', score={res.Score})");
                continue;
            }

            if (expectValid)
            {
                var expectedScore = c.GetProperty("expected").GetDouble();
                if (Math.Abs(res.Score - expectedScore) > tolerance)
                {
                    failures.Add($"{id}: expr='{expr}' expected score={expectedScore}, got {res.Score}");
                    continue;
                }
                if (expectedScore == 0.0 && double.IsNegative(res.Score))
                {
                    failures.Add($"{id}: expr='{expr}' produced negative zero -0.0");
                    continue;
                }
                if (c.TryGetProperty("usedVariables", out var usedEl))
                {
                    var expectedUsed = new HashSet<string>(
                        usedEl.EnumerateArray().Select(e => e.GetString() ?? ""),
                        StringComparer.OrdinalIgnoreCase);
                    if (!expectedUsed.SetEquals(res.UsedVariables))
                    {
                        failures.Add($"{id}: expr='{expr}' expected used=[{string.Join(",", expectedUsed)}], got [{string.Join(",", res.UsedVariables)}]");
                        continue;
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(res.Error))
            {
                failures.Add($"{id}: expr='{expr}' invalid result missing error message");
                continue;
            }

            passed++;
        }

        int mismatches = total - passed;
        Console.WriteLine($"[Metric 3.2/GoldenFormula] cases={total} passed={passed} mismatches={mismatches}");
        Assert.Equal(0, mismatches);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void TeamPresetLegacyRoundTripAndSupportSwap(string repoRoot)
    {
        const string legacyJson = """
        {
          "team": {
            "LEADER": { "name": "amduscias", "id": 3, "AR": "ar_kyouma_salomon" },
            "2": { "name": "sanzo", "id": 2 },
            "3": { "name": "moritaka", "id": 4 },
            "SUPPORT": { "name": "masakado", "id": 2 },
            "community": "summoners"
          },
          "fight": {
            "pos": { "1": [1, 2] },
            "action": { "0": { "char": 1, "action": ["S"] } }
          }
        }
        """;
        var doc = TeamPresetDocument.FromJson(legacyJson, "default");

        Assert.Equal(6, doc.Slots.Count);
        Assert.Equal("amduscias", doc.Slots[0].CharacterKey);
        Assert.Equal(3, doc.Slots[0].VariantId);
        Assert.Equal("ar_kyouma_salomon", doc.Slots[0].ArId);
        Assert.True(doc.Slots[3].IsSupport, "Slot 4 should be SUPPORT");
        Assert.Equal("summoners", doc.Community);
        Assert.NotNull(doc.FightNode);

        // Swap support from slot 4 to slot 2; slot 2's sanzo moves into slot 4
        doc.SetSupportPosition(2);
        Assert.True(doc.Slots[1].IsSupport);
        Assert.False(doc.Slots[3].IsSupport);
        Assert.Equal("sanzo", doc.Slots[3].CharacterKey);
        Assert.Equal("", doc.Slots[1].ArId);

        // Configure v2 rule with AR_Lv + HP/ATK formula + indented OR/NOT + fallback and verify Info1+Info2 detection
        doc.SupportRule.SearchLevel = "all";
        doc.SupportRule.Filters.Clear();
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 0, Field = "character", Op = "eq", Value = "masakado", VariantId = 2 });
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 1, IsOr = true, Field = "character", Op = "eq", Value = "horkeukamui" });
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 0, Field = "AR_Lv", Op = "gte", Value = "20" });
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Indent = 0, IsNot = true, Field = "element", Op = "eq", Value = "fire" });
        doc.SupportRule.SortMode = "expression";
        doc.SupportRule.SortExpression = "0.4 * HP + 0.6 * ATK";
        doc.SupportRule.FallbackMode = "best_score";
        var (info1, info2) = doc.SupportRule.GetRequiredInfoViews();
        Assert.True(info1 && info2, "Rule using both AR_Lv and HP/ATK should require both Info1 and Info2");

        var serialized = doc.ToJson();
        var reloaded = TeamPresetDocument.FromJson(serialized);
        Assert.True(reloaded.Slots[1].IsSupport);
        Assert.Equal(12, reloaded.SupportRule.SearchLevelCount);
        Assert.Equal("all", reloaded.SupportRule.SearchLevel);
        Assert.False(reloaded.SupportRule.IsNumericSearchLevel);
        Assert.Equal(4, reloaded.SupportRule.Filters.Count);
        Assert.Equal(0, reloaded.SupportRule.Filters[0].Indent);
        Assert.Equal(1, reloaded.SupportRule.Filters[1].Indent);
        Assert.True(reloaded.SupportRule.Filters[1].IsOr);
        Assert.True(reloaded.SupportRule.Filters[3].IsNot);
        Assert.Equal("expression", reloaded.SupportRule.SortMode);
        Assert.Equal("best_score", reloaded.SupportRule.FallbackMode);
        Assert.NotNull(reloaded.FightNode);

        // Sparse bench slot test: empty slots 2 & 3, SUPPORT at slot 4, character in bench slot 5 ("替补位1")
        var sparse = TeamPresetDocument.CreateDefault("替补测试");
        sparse.Slots[0].CharacterKey = "moritaka";
        sparse.Slots[0].VariantId = 4;
        sparse.SetSupportPosition(4);
        sparse.Slots[4].CharacterKey = "horkeukamui";
        sparse.Slots[4].VariantId = 2;

        var sparseJson = sparse.ToJson();
        var sparseReloaded = TeamPresetDocument.FromJson(sparseJson);
        Assert.True(sparseReloaded.Slots[3].IsSupport, "SUPPORT position 4 must be preserved even when slots 2 & 3 are empty");
        Assert.Equal("", sparseReloaded.Slots[1].CharacterKey);
        Assert.Equal("", sparseReloaded.Slots[2].CharacterKey);
        Assert.Equal("horkeukamui", sparseReloaded.Slots[4].CharacterKey);
        Assert.Equal(2, sparseReloaded.Slots[4].VariantId);
    }

    private static void ShareCodecEncodeDecodeRoundTrip()
    {
        var doc = TeamPresetDocument.CreateDefault("平将门速刷");
        doc.Slots[0].CharacterKey = "sanzo";
        doc.Slots[0].VariantId = 2;
        doc.Slots[0].ArId = "ar_andvari_alberich";
        doc.SupportRule.SearchLevel = "all";
        doc.SupportRule.Filters.Add(new SupportFilterBlock { Field = "character", Op = "eq", Value = "masakado", VariantId = 2 });

        var code = TeamShareCodec.Encode(doc);
        Assert.True(code.StartsWith(TeamShareCodec.Prefix, StringComparison.Ordinal));
        Assert.True(code.Length < 800, $"Expected compact share code, got len={code.Length}");

        var decoded = TeamShareCodec.Decode(code);
        Assert.Equal("平将门速刷", decoded.Name);
        Assert.Equal("sanzo", decoded.Slots[0].CharacterKey);
        Assert.Equal("ar_andvari_alberich", decoded.Slots[0].ArId);
        Assert.Equal("masakado", decoded.SupportRule.Filters[0].Value);
    }

    private static string EncodeRawGzipShareCode(byte[] utf8Bytes)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(utf8Bytes, 0, utf8Bytes.Length);
        var b64 = Convert.ToBase64String(ms.ToArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return TeamShareCodec.Prefix + b64;
    }

    private static void ShareCodecRejectsOversizedAndGzipBombPayloads()
    {
        // 1. Gzip decompression bomb: compact HAA-TEAM-v1 share code expanding to >2 MiB
        const int paddingBytes = 2 * 1024 * 1024;
        var bombJson = "{\"meta\":{\"name\":\"canary-test\"}}" + new string(' ', paddingBytes);
        var bombCode = EncodeRawGzipShareCode(Encoding.UTF8.GetBytes(bombJson));
        Assert.True(bombCode.Length < TeamShareCodec.MaxRawInputChars, $"Expected compact bomb share code, got len={bombCode.Length}");

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<FormatException>(() => TeamShareCodec.Decode(bombCode), "Expected 2 MiB gzip bomb to throw FormatException");
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(allocDelta < 4 * 1024 * 1024, $"Expected bounded allocation on gzip bomb rejection, got {allocDelta} bytes");

        // 2. Exact boundary: MaxDecompressedBytes + 1 must fail, while valid payload within limit succeeds
        const string baseJson = "{\"meta\":{\"name\":\"boundary-ok\"}}";
        var baseBytes = Encoding.UTF8.GetBytes(baseJson);
        var overLimitBytes = new byte[TeamShareCodec.MaxDecompressedBytes + 1];
        Buffer.BlockCopy(baseBytes, 0, overLimitBytes, 0, baseBytes.Length);
        Array.Fill(overLimitBytes, (byte)' ', baseBytes.Length, overLimitBytes.Length - baseBytes.Length);
        var overLimitCode = EncodeRawGzipShareCode(overLimitBytes);
        Assert.Throws<FormatException>(() => TeamShareCodec.Decode(overLimitCode), "Expected payload of MaxDecompressedBytes + 1 to throw FormatException");

        var atLimitBytes = new byte[TeamShareCodec.MaxDecompressedBytes];
        Buffer.BlockCopy(baseBytes, 0, atLimitBytes, 0, baseBytes.Length);
        Array.Fill(atLimitBytes, (byte)' ', baseBytes.Length, atLimitBytes.Length - baseBytes.Length);
        var atLimitCode = EncodeRawGzipShareCode(atLimitBytes);
        var atLimitDecoded = TeamShareCodec.Decode(atLimitCode);
        Assert.Equal("boundary-ok", atLimitDecoded.Name);

        // 3. Oversized raw JSON string exceeding MaxRawInputChars
        var oversizedRawJson = "{\"meta\":{\"name\":\"too-large\"}" + new string(' ', TeamShareCodec.MaxRawInputChars) + "}";
        Assert.Throws<FormatException>(() => TeamShareCodec.Decode(oversizedRawJson), "Expected oversized raw JSON to throw FormatException");

        // 4. Oversized share code string exceeding MaxRawInputChars
        var oversizedShareCode = TeamShareCodec.Prefix + new string('A', TeamShareCodec.MaxRawInputChars);
        Assert.Throws<FormatException>(() => TeamShareCodec.Decode(oversizedShareCode), "Expected oversized share code to throw FormatException");

        // 5. Compressed byte payload exceeding MaxCompressedBytes while raw char length stays within MaxRawInputChars
        var largeCompressed = new byte[TeamShareCodec.MaxCompressedBytes + 1];
        var largeCompressedCode = TeamShareCodec.Prefix + Convert.ToBase64String(largeCompressed).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.True(largeCompressedCode.Length <= TeamShareCodec.MaxRawInputChars);
        Assert.Throws<FormatException>(() => TeamShareCodec.Decode(largeCompressedCode), "Expected compressed payload > MaxCompressedBytes to throw FormatException");
    }

    private static void FightActionValidatorAcceptsValidAndRejectsInvalid()
    {
        Assert.True(FightActionValidator.Validate("").IsValid);
        var ok = FightActionValidator.Validate(FightActionValidator.DefaultTemplate);
        Assert.True(ok.IsValid, ok.Error);
        Assert.NotNull(ok.ParsedNode);

        Assert.False(FightActionValidator.Validate("{ bad json").IsValid);
        Assert.False(FightActionValidator.Validate("""{"pos":{"1":[0,0]},"action":{"0":{"char":1,"action":["X"]}}}""").IsValid);
        Assert.False(FightActionValidator.Validate("""{"pos":{"1":[0,0]},"action":{"0":{"char":4,"action":["U"]}}}""").IsValid);
        Assert.False(FightActionValidator.Validate("""{"pos":{"1":[0,0]},"action":{"0":{"char":1,"action":["U"]}},"extra":1}""").IsValid);
    }

    private static void IndentedRuleTreeEvaluatorMatchesPythonSemantics()
    {
        // A OR (B AND C)
        var aOrBc = new List<SupportFilterBlock>
        {
            new() { Indent = 0, Field = "A" },
            new() { Indent = 0, IsOr = true, Field = "B" },
            new() { Indent = 1, Field = "C" },
        };
        Assert.True(SupportRuleConfig.EvaluateFilterTree(aOrBc, f => f.Field == "A"));
        Assert.False(SupportRuleConfig.EvaluateFilterTree(aOrBc, f => f.Field == "B"));
        Assert.True(SupportRuleConfig.EvaluateFilterTree(aOrBc, f => f.Field is "B" or "C"));

        // (A OR B) AND C
        var abAndC = new List<SupportFilterBlock>
        {
            new() { Indent = 0, Field = "A" },
            new() { Indent = 1, IsOr = true, Field = "B" },
            new() { Indent = 0, Field = "C" },
        };
        Assert.False(SupportRuleConfig.EvaluateFilterTree(abAndC, f => f.Field == "A"));
        Assert.True(SupportRuleConfig.EvaluateFilterTree(abAndC, f => f.Field is "B" or "C"));

        // (A OR B) AND (C OR D)
        var abAndCd = new List<SupportFilterBlock>
        {
            new() { Indent = 0, Field = "A" },
            new() { Indent = 1, IsOr = true, Field = "B" },
            new() { Indent = 0, Field = "C" },
            new() { Indent = 1, IsOr = true, Field = "D" },
        };
        Assert.True(SupportRuleConfig.EvaluateFilterTree(abAndCd, f => f.Field is "B" or "D"));
        Assert.False(SupportRuleConfig.EvaluateFilterTree(abAndCd, f => f.Field is "A" or "B"));

        // NOT (A OR B)
        var notGroup = new List<SupportFilterBlock>
        {
            new() { Indent = 0, IsNot = true, Field = "" },
            new() { Indent = 1, Field = "A" },
            new() { Indent = 1, IsOr = true, Field = "B" },
        };
        Assert.False(SupportRuleConfig.EvaluateFilterTree(notGroup, f => f.Field == "B"));
        Assert.True(SupportRuleConfig.EvaluateFilterTree(notGroup, _ => false));
    }

    private static void CustomRegexFilterExpressionEvaluator()
    {
        var cand = new Dictionary<string, object>
        {
            ["character"] = "horkeukamui",
            ["ar"] = "ar_andvari_alberich",
            ["ar_effect"] = "coin",
            ["element"] = "water",
            ["ATK"] = 8200.0,
            ["HP"] = 7500.0,
            ["Level"] = 70.0,
            ["AR_Lv"] = 25.0,
            ["is_friend"] = 1.0,
        };

        var r1 = SupportFilterExpressionEvaluator.Evaluate("(ATK >= 8000 && !(HP < 7000)) || LV >= 90", cand);
        Assert.True(r1.IsValid && r1.Matched, r1.Error);

        var r2 = SupportFilterExpressionEvaluator.Evaluate("CHAR ~= \"masakado|horkeukamui\" && AREFF ~= \"coin|flower\" && ARLV >= 20", cand);
        Assert.True(r2.IsValid && r2.Matched, r2.Error);
        Assert.True(r2.UsedVariables.Contains("AR_Lv"));

        var r3 = SupportFilterExpressionEvaluator.Evaluate("CHAR ~= \"^masakado$\" && ATK >= 8000", cand);
        Assert.True(r3.IsValid && !r3.Matched);

        // Reject invalid regex & dotted variable names; accept underscore aliases matching Python
        var badRx = SupportFilterExpressionEvaluator.Evaluate("CHAR ~= \"[unclosed\"", cand);
        Assert.False(badRx.IsValid);
        var okUnderscore = SupportFilterExpressionEvaluator.Evaluate("AR_Lv >= 10", cand);
        Assert.True(okUnderscore.IsValid && okUnderscore.Matched, okUnderscore.Error);
        var badDotted = SupportFilterExpressionEvaluator.Evaluate("S.A.Lv >= 10", cand);
        Assert.False(badDotted.IsValid);

        // Round-trip custom_filter & filter_expression in TeamPresetDocument
        var doc = TeamPresetDocument.CreateDefault("正则测试");
        doc.SupportRule.UseCustomFilterExpression = true;
        doc.SupportRule.FilterExpression = "CHAR ~= \"masakado\" && ARLV >= 10";
        var (info1, info2) = doc.SupportRule.GetRequiredInfoViews();
        Assert.True(info1 && info2);

        var reloaded = TeamPresetDocument.FromJson(doc.ToJson());
        Assert.True(reloaded.SupportRule.UseCustomFilterExpression);
        Assert.Equal("CHAR ~= \"masakado\" && ARLV >= 10", reloaded.SupportRule.FilterExpression);
    }

    private static void SupportRuleContractGoldenSuiteMatchesPythonSemantics(string repoRoot)
    {
        var goldenPath = Path.Combine(repoRoot, "tests", "shared", "support_rule_contract_golden.json");
        Assert.True(File.Exists(goldenPath), $"Golden contract missing: {goldenPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(goldenPath));
        var root = doc.RootElement;
        var tolerance = root.GetProperty("tolerance").GetDouble();

        // 1. Verify exact numeric & string alias table parity with SupportFormulaEvaluator and Python.
        var expectedNumericAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("expectedNumericAliases").EnumerateObject())
            expectedNumericAliases[prop.Name] = prop.Value.GetString() ?? "";

        Assert.Equal(expectedNumericAliases.Count, SupportFilterExpressionEvaluator.NumericAliases.Count);
        foreach (var (alias, canonical) in expectedNumericAliases)
        {
            Assert.True(SupportFilterExpressionEvaluator.NumericAliases.TryGetValue(alias, out var actual), $"Missing numeric alias: {alias}");
            Assert.Equal(canonical, actual);
        }

        var expectedStringAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("expectedStringAliases").EnumerateObject())
            expectedStringAliases[prop.Name] = prop.Value.GetString() ?? "";

        Assert.Equal(expectedStringAliases.Count, SupportFilterExpressionEvaluator.StringAliases.Count);
        foreach (var (alias, canonical) in expectedStringAliases)
        {
            Assert.True(SupportFilterExpressionEvaluator.StringAliases.TryGetValue(alias, out var actual), $"Missing string alias: {alias}");
            Assert.Equal(canonical, actual);
        }

        // 2. Verify CreateDefault emits semantic search_level = "preferred".
        var defaultDoc = TeamPresetDocument.CreateDefault("默认测试");
        Assert.Equal("preferred", defaultDoc.SupportRule.SearchLevel);
        Assert.False(defaultDoc.SupportRule.IsNumericSearchLevel);
        using (var defaultJson = JsonDocument.Parse(defaultDoc.ToJson()))
        {
            var slProp = defaultJson.RootElement.GetProperty("team").GetProperty("SUPPORT").GetProperty("rule").GetProperty("search_level");
            Assert.Equal(JsonValueKind.String, slProp.ValueKind);
            Assert.Equal("preferred", slProp.GetString());
        }

        int total = 0;
        int passed = 0;
        var failures = new List<string>();

        // 3. Verify searchLevelCases round-trip parity.
        foreach (var c in root.GetProperty("searchLevelCases").EnumerateArray())
        {
            total++;
            var id = c.GetProperty("id").GetString() ?? $"sl_{total}";
            var expectedSl = c.GetProperty("expectedSearchLevel").GetString() ?? "";
            var expectedIsNum = c.GetProperty("expectedIsNumeric").GetBoolean();
            var expectedCount = c.GetProperty("expectedSearchLevelCount").GetInt32();
            var expectedElems = c.GetProperty("expectedSearchElements").EnumerateArray().Select(e => e.GetString() ?? "").ToList();

            var presetJson = $$"""
            {
              "team": {
                "SUPPORT": {
                  "position": 4,
                  "rule": {{c.GetProperty("rule").GetRawText()}}
                }
              }
            }
            """;

            var parsed = TeamPresetDocument.FromJson(presetJson);
            var roundTrippedJson = parsed.ToJson();
            var reloaded = TeamPresetDocument.FromJson(roundTrippedJson);

            using var rtDoc = JsonDocument.Parse(roundTrippedJson);
            var slEl = rtDoc.RootElement.GetProperty("team").GetProperty("SUPPORT").GetProperty("rule").GetProperty("search_level");

            if (reloaded.SupportRule.SearchLevel != expectedSl ||
                reloaded.SupportRule.IsNumericSearchLevel != expectedIsNum ||
                reloaded.SupportRule.SearchLevelCount != expectedCount ||
                !reloaded.SupportRule.SearchElements.SequenceEqual(expectedElems, StringComparer.OrdinalIgnoreCase) ||
                (expectedIsNum && slEl.ValueKind != JsonValueKind.Number) ||
                (!expectedIsNum && slEl.ValueKind != JsonValueKind.String))
            {
                failures.Add($"{id}: expected sl='{expectedSl}' (num={expectedIsNum}, cnt={expectedCount}, elems=[{string.Join(",", expectedElems)}]), got sl='{reloaded.SupportRule.SearchLevel}' (num={reloaded.SupportRule.IsNumericSearchLevel}, cnt={reloaded.SupportRule.SearchLevelCount}, elems=[{string.Join(",", reloaded.SupportRule.SearchElements)}], jsonKind={slEl.ValueKind})");
                continue;
            }
            passed++;
        }

        // 4. Verify sortWeightsAndInfoViewCases round-trip & Info1/Info2 detection parity.
        foreach (var c in root.GetProperty("sortWeightsAndInfoViewCases").EnumerateArray())
        {
            total++;
            var id = c.GetProperty("id").GetString() ?? $"sw_{total}";
            var expectedMode = c.GetProperty("expectedSortMode").GetString() ?? "atk";
            var expectedDesc = c.GetProperty("expectedDescending").GetBoolean();
            var expectedInfo1 = c.GetProperty("expectedNeedsInfo1").GetBoolean();
            var expectedInfo2 = c.GetProperty("expectedNeedsInfo2").GetBoolean();
            var expectedWeights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in c.GetProperty("expectedWeights").EnumerateObject())
                expectedWeights[p.Name] = p.Value.GetDouble();

            var presetJson = $$"""
            {
              "team": {
                "SUPPORT": {
                  "position": 4,
                  "rule": {{c.GetProperty("rule").GetRawText()}}
                }
              }
            }
            """;

            var parsed = TeamPresetDocument.FromJson(presetJson);
            var reloaded = TeamPresetDocument.FromJson(parsed.ToJson());
            var (actualInfo1, actualInfo2) = reloaded.SupportRule.GetRequiredInfoViews();

            bool weightsMatch = reloaded.SupportRule.SortWeights.Count == expectedWeights.Count
                && expectedWeights.All(kv =>
                    reloaded.SupportRule.SortWeights.TryGetValue(kv.Key, out var av)
                    && Math.Abs(av - kv.Value) <= tolerance);

            if (!string.Equals(reloaded.SupportRule.SortMode, expectedMode, StringComparison.OrdinalIgnoreCase) ||
                reloaded.SupportRule.SortDescending != expectedDesc ||
                !weightsMatch ||
                actualInfo1 != expectedInfo1 ||
                actualInfo2 != expectedInfo2)
            {
                failures.Add($"{id}: expected mode='{expectedMode}', desc={expectedDesc}, info=({expectedInfo1},{expectedInfo2}), weightsMatch={weightsMatch}; got mode='{reloaded.SupportRule.SortMode}', desc={reloaded.SupportRule.SortDescending}, info=({actualInfo1},{actualInfo2})");
                continue;
            }
            passed++;
        }

        // 5. Verify TeamShareCodec lossless round-trip for custom search_level + search_elements + sort.weights.
        {
            total++;
            var shareDoc = TeamPresetDocument.CreateDefault("分享契约测试");
            shareDoc.SupportRule.SearchLevel = "custom";
            shareDoc.SupportRule.SearchElements = ["dark", "world"];
            shareDoc.SupportRule.FriendMode = "only_friend";
            shareDoc.SupportRule.SortMode = "weighted";
            shareDoc.SupportRule.SortDescending = false;
            shareDoc.SupportRule.SortWeights["AR_Lv"] = 50.0;
            shareDoc.SupportRule.SortWeights["ATK"] = 0.6;
            shareDoc.SupportRule.FallbackMode = "fail";

            var code = TeamShareCodec.Encode(shareDoc);
            var decoded = TeamShareCodec.Decode(code);
            var (sInfo1, sInfo2) = decoded.SupportRule.GetRequiredInfoViews();
            if (!code.StartsWith(TeamShareCodec.Prefix, StringComparison.Ordinal) ||
                decoded.SupportRule.SearchLevel != "custom" ||
                decoded.SupportRule.IsNumericSearchLevel ||
                !decoded.SupportRule.SearchElements.SequenceEqual(["dark", "world"]) ||
                decoded.SupportRule.FriendMode != "only_friend" ||
                decoded.SupportRule.SortMode != "weighted" ||
                decoded.SupportRule.SortDescending ||
                Math.Abs(decoded.SupportRule.SortWeights["AR_Lv"] - 50.0) > tolerance ||
                Math.Abs(decoded.SupportRule.SortWeights["ATK"] - 0.6) > tolerance ||
                !sInfo1 || !sInfo2)
            {
                failures.Add("share_codec_contract_roundtrip failed");
            }
            else
            {
                passed++;
            }
        }

        // 6. Verify filterExpressionCases parity.
        var defaultCand = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in root.GetProperty("defaultFilterCandidate").EnumerateObject())
        {
            defaultCand[prop.Name] = prop.Value.ValueKind == JsonValueKind.Number
                ? prop.Value.GetDouble()
                : (object)(prop.Value.GetString() ?? "");
        }

        foreach (var c in root.GetProperty("filterExpressionCases").EnumerateArray())
        {
            total++;
            var id = c.GetProperty("id").GetString() ?? $"fx_{total}";
            var expr = c.GetProperty("expr").GetString() ?? "";
            var expectValid = c.GetProperty("valid").GetBoolean();

            var cand = new Dictionary<string, object>(defaultCand, StringComparer.OrdinalIgnoreCase);
            if (c.TryGetProperty("candidateOverrides", out var ovEl))
            {
                foreach (var prop in ovEl.EnumerateObject())
                {
                    cand[prop.Name] = prop.Value.ValueKind == JsonValueKind.Number
                        ? prop.Value.GetDouble()
                        : (object)(prop.Value.GetString() ?? "");
                }
            }

            var res = SupportFilterExpressionEvaluator.Evaluate(expr, cand);
            if (res.IsValid != expectValid)
            {
                failures.Add($"{id}: expr='{expr}' expected valid={expectValid}, got valid={res.IsValid} (err='{res.Error}')");
                continue;
            }
            if (expectValid)
            {
                var expectMatched = c.GetProperty("matched").GetBoolean();
                if (res.Matched != expectMatched)
                {
                    failures.Add($"{id}: expr='{expr}' expected matched={expectMatched}, got {res.Matched}");
                    continue;
                }
                if (c.TryGetProperty("usedVariables", out var usedEl))
                {
                    var expectedUsed = new HashSet<string>(
                        usedEl.EnumerateArray().Select(e => e.GetString() ?? ""),
                        StringComparer.OrdinalIgnoreCase);
                    if (!expectedUsed.SetEquals(res.UsedVariables))
                    {
                        failures.Add($"{id}: expr='{expr}' expected used=[{string.Join(",", expectedUsed)}], got [{string.Join(",", res.UsedVariables)}]");
                        continue;
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(res.Error))
            {
                failures.Add($"{id}: expr='{expr}' invalid result missing error message");
                continue;
            }

            passed++;
        }

        int mismatches = total - passed;
        Console.WriteLine($"[GoldenSupportRuleContract] cases={total} passed={passed} mismatches={mismatches}");
        Assert.Equal(0, mismatches);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void CustomRegexFilterRejectsPathologicalAndUnsafePatterns()
    {
        // Preset JSON import + GetRequiredInfoViews with catastrophic backtracking pattern must not throw
        const string redosPresetJson = """
        {
          "team": {
            "LEADER": { "name": "masakado", "id": 2 },
            "SUPPORT": {
              "rule": {
                "custom_filter": true,
                "filter_expression": "AR ~= \"((.+)+)+!$\""
              }
            }
          }
        }
        """;

        var sw = Stopwatch.StartNew();
        var doc = TeamPresetDocument.FromJson(redosPresetJson);
        _ = doc.SupportRule.GetRequiredInfoViews();
        var evalRes = SupportFilterExpressionEvaluator.Evaluate(doc.SupportRule.FilterExpression);
        sw.Stop();

        Assert.False(evalRes.IsValid, "Pathological nested-quantifier regex must be marked invalid");
        Assert.False(string.IsNullOrWhiteSpace(evalRes.Error), "Invalid regex must report a clear error message");
        Assert.True(sw.ElapsedMilliseconds < 200, $"Expected fast rejection, took {sw.ElapsedMilliseconds} ms");

        // Reject nested quantifiers, alternation-in-repeat, backreferences, lookarounds, over-length, and malformed regexes
        var overLengthPattern = new string('a', SupportFilterExpressionEvaluator.MaxRegexPatternLength + 1);
        var unsafePatterns = new[]
        {
            "AR ~= \"((.+)+)+!$\"",
            "AR !~ \"((.+)+)+!$\"",
            "CHAR ~= \"(a+)+$\"",
            "CHAR ~= \"(a?){20}a{20}\"",
            "CHAR ~= \"(a|aa)+$\"",
            "CHAR ~= \"(a)\\\\1\"",
            "CHAR ~= \"(?=masakado)masakado\"",
            "CHAR ~= \"[unclosed\"",
            $"CHAR ~= \"{overLengthPattern}\"",
        };
        foreach (var expr in unsafePatterns)
        {
            var res = SupportFilterExpressionEvaluator.Evaluate(expr);
            Assert.False(res.IsValid, $"Expected pattern to be rejected: {expr}");
            Assert.False(res.Matched, $"Rejected pattern must not match: {expr}");
            Assert.False(string.IsNullOrWhiteSpace(res.Error), $"Rejected pattern must include error message: {expr}");
        }

        // Preserve valid community patterns including alternation, anchors, optional prefix, char classes, and !~
        var maxLenPattern = new string('a', SupportFilterExpressionEvaluator.MaxRegexPatternLength);
        var validCases = new (string Expr, bool ExpectedMatch)[]
        {
            ("CHAR ~= \"masakado|horkeukamui\"", true),
            ("CHAR !~ \"horkeukamui|kimunkamui\"", true),
            ("AR ~= \"^ar_.*alberich$\"", true),
            ("AREFF ~= \"^(?:coin|flower)$\"", true),
            ("AR ~= \"^(?:ar_)?(andvari_alberich|other)$\"", true),
            ("CHAR ~= \"[a-z0-9_+]+\"", true),
            ($"CHAR ~= \"{maxLenPattern}\"", false),
        };
        foreach (var (expr, expectedMatch) in validCases)
        {
            var res = SupportFilterExpressionEvaluator.Evaluate(expr);
            Assert.True(res.IsValid, $"Expected valid expression '{expr}', got error: {res.Error}");
            Assert.Equal(expectedMatch, res.Matched, $"Unexpected match result for '{expr}'");
        }
    }

    private static void ExpressionParserLengthAndRecursionDepthLimits()
    {
        // Shared constants
        Assert.Equal(4096, SupportFilterExpressionEvaluator.MaxExpressionLength);
        Assert.Equal(64, SupportFilterExpressionEvaluator.MaxRecursionDepth);
        Assert.Equal(4096, SupportFormulaEvaluator.MaxExpressionLength);
        Assert.Equal(64, SupportFormulaEvaluator.MaxRecursionDepth);

        // 1. Filter evaluator: deeply nested parens & chained unary '!' (both > length limit and within length limit)
        var filterDeepParens50k = new string('(', 50000) + "FRD" + new string(')', 50000);
        var resFilter50k = SupportFilterExpressionEvaluator.Evaluate(filterDeepParens50k);
        Assert.False(resFilter50k.IsValid, "50,000 nested parens must fail cleanly");
        Assert.False(string.IsNullOrWhiteSpace(resFilter50k.Error));

        var filterDeepNot20k = new string('!', 20000) + "FRD";
        var resFilterNot20k = SupportFilterExpressionEvaluator.Evaluate(filterDeepNot20k);
        Assert.False(resFilterNot20k.IsValid, "20,000 chained '!' must fail cleanly");
        Assert.False(string.IsNullOrWhiteSpace(resFilterNot20k.Error));

        var filterDeepParensWithinLen = new string('(', 100) + "FRD" + new string(')', 100);
        var resFilter100 = SupportFilterExpressionEvaluator.Evaluate(filterDeepParensWithinLen);
        Assert.False(resFilter100.IsValid, "100 nested parens within length cap must fail depth check");
        Assert.False(string.IsNullOrWhiteSpace(resFilter100.Error));

        var filterDeepNotWithinLen = new string('!', 2000) + "FRD";
        var resFilterNot2k = SupportFilterExpressionEvaluator.Evaluate(filterDeepNotWithinLen);
        Assert.False(resFilterNot2k.IsValid, "2,000 chained '!' within length cap must fail depth check");
        Assert.False(string.IsNullOrWhiteSpace(resFilterNot2k.Error));

        // Filter boundary: depth 64 allowed, depth 65 rejected
        var filterOkDepth = new string('(', 63) + "FRD" + new string(')', 63);
        var resFilterOk = SupportFilterExpressionEvaluator.Evaluate(filterOkDepth);
        Assert.True(resFilterOk.IsValid && resFilterOk.Matched, resFilterOk.Error);

        var filterOverDepth = new string('(', 64) + "FRD" + new string(')', 64);
        Assert.False(SupportFilterExpressionEvaluator.Evaluate(filterOverDepth).IsValid);

        var filterOkNot = new string('!', 62) + "FRD";
        var resFilterOkNot = SupportFilterExpressionEvaluator.Evaluate(filterOkNot);
        Assert.True(resFilterOkNot.IsValid && resFilterOkNot.Matched, resFilterOkNot.Error);

        var filterOverNot = new string('!', 64) + "FRD";
        Assert.False(SupportFilterExpressionEvaluator.Evaluate(filterOverNot).IsValid);

        // 2. Formula evaluator: deeply nested parens, chained '-', and nested abs(...)
        var formulaDeepParens50k = new string('(', 50000) + "1" + new string(')', 50000);
        var resFormula50k = SupportFormulaEvaluator.Evaluate(formulaDeepParens50k);
        Assert.False(resFormula50k.IsValid, "50,000 nested parens in formula must fail cleanly");
        Assert.False(string.IsNullOrWhiteSpace(resFormula50k.Error));

        var formulaDeepMinus20k = new string('-', 20000) + "1";
        var resFormulaMinus20k = SupportFormulaEvaluator.Evaluate(formulaDeepMinus20k);
        Assert.False(resFormulaMinus20k.IsValid, "20,000 chained '-' in formula must fail cleanly");
        Assert.False(string.IsNullOrWhiteSpace(resFormulaMinus20k.Error));

        var formulaDeepMinus2k = new string('-', 2000) + "1";
        var resFormulaMinus2k = SupportFormulaEvaluator.Evaluate(formulaDeepMinus2k);
        Assert.False(resFormulaMinus2k.IsValid, "2,000 chained '-' within length cap must fail depth check");
        Assert.False(string.IsNullOrWhiteSpace(resFormulaMinus2k.Error));

        var formulaDeepAbs = string.Concat(Enumerable.Repeat("abs(", 100)) + "1" + new string(')', 100);
        var resFormulaAbs = SupportFormulaEvaluator.Evaluate(formulaDeepAbs);
        Assert.False(resFormulaAbs.IsValid, "100 nested abs(...) must fail depth check");
        Assert.False(string.IsNullOrWhiteSpace(resFormulaAbs.Error));

        // Formula boundary: depth 64 allowed, depth 65 rejected
        var formulaOkParens = new string('(', 63) + "1" + new string(')', 63);
        var resFormulaOk = SupportFormulaEvaluator.Evaluate(formulaOkParens);
        Assert.True(resFormulaOk.IsValid && Math.Abs(resFormulaOk.Score - 1.0) < 1e-9, resFormulaOk.Error);

        var formulaOverParens = new string('(', 64) + "1" + new string(')', 64);
        Assert.False(SupportFormulaEvaluator.Evaluate(formulaOverParens).IsValid);

        var formulaOkAbs = string.Concat(Enumerable.Repeat("abs(", 63)) + "1" + new string(')', 63);
        var resFormulaOkAbs = SupportFormulaEvaluator.Evaluate(formulaOkAbs);
        Assert.True(resFormulaOkAbs.IsValid && Math.Abs(resFormulaOkAbs.Score - 1.0) < 1e-9, resFormulaOkAbs.Error);

        var formulaOkAbsNeg = string.Concat(Enumerable.Repeat("abs(", 62)) + "-1" + new string(')', 62);
        var resFormulaOkAbsNeg = SupportFormulaEvaluator.Evaluate(formulaOkAbsNeg);
        Assert.True(resFormulaOkAbsNeg.IsValid && Math.Abs(resFormulaOkAbsNeg.Score - 1.0) < 1e-9, resFormulaOkAbsNeg.Error);

        var formulaOverAbs = string.Concat(Enumerable.Repeat("abs(", 64)) + "1" + new string(')', 64);
        Assert.False(SupportFormulaEvaluator.Evaluate(formulaOverAbs).IsValid);

        // 3. High-level share code decode + GetRequiredInfoViews must not crash
        var srcFilterDoc = TeamPresetDocument.CreateDefault("depth_test_filter");
        srcFilterDoc.SupportRule.UseCustomFilterExpression = true;
        srcFilterDoc.SupportRule.FilterExpression = filterDeepParens50k;
        var decodedFilterDoc = TeamShareCodec.Decode(TeamShareCodec.Encode(srcFilterDoc));
        var filterViews = decodedFilterDoc.SupportRule.GetRequiredInfoViews();
        Assert.True(filterViews.NeedsInfo2);

        var srcFormulaDoc = TeamPresetDocument.CreateDefault("depth_test_formula");
        srcFormulaDoc.SupportRule.SortMode = "expression";
        srcFormulaDoc.SupportRule.SortExpression = formulaDeepParens50k;
        var decodedFormulaDoc = TeamShareCodec.Decode(TeamShareCodec.Encode(srcFormulaDoc));
        var formulaViews = decodedFormulaDoc.SupportRule.GetRequiredInfoViews();
        Assert.True(formulaViews.NeedsInfo2);
    }

    private static void AssertCatalogParity(FormationCatalog expected, FormationCatalog actual)
    {
        Assert.Equal(expected.Characters.Count, actual.Characters.Count);
        for (int i = 0; i < expected.Characters.Count; i++)
        {
            var e = expected.Characters[i];
            var a = actual.Characters[i];
            Assert.Equal(e.Key, a.Key);
            Assert.Equal(e.VariantId, a.VariantId);
            Assert.Equal(e.LowStarElement, a.LowStarElement);
            Assert.Equal(e.IsLowStar, a.IsLowStar);
            Assert.Equal(e.Rarity, a.Rarity);
            Assert.Equal(e.Element, a.Element);
            Assert.Equal(e.Weapon, a.Weapon);
            Assert.Equal(e.DisplayNameZh, a.DisplayNameZh);
            Assert.Equal(e.DisplayNameJp, a.DisplayNameJp);
            Assert.Equal(e.DisplayNameEn, a.DisplayNameEn);
            Assert.Equal(e.UniqueId, a.UniqueId);
            Assert.Equal(e.IconPath, a.IconPath);
            Assert.True(e.Aliases.SequenceEqual(a.Aliases), $"Aliases mismatch for {e.UniqueId}");
        }

        Assert.Equal(expected.ArCards.Count, actual.ArCards.Count);
        for (int i = 0; i < expected.ArCards.Count; i++)
        {
            var e = expected.ArCards[i];
            var a = actual.ArCards[i];
            Assert.Equal(e.Id, a.Id);
            Assert.Equal(e.DisplayNameJp, a.DisplayNameJp);
            Assert.Equal(e.Rarity, a.Rarity);
            Assert.Equal(e.IconPath, a.IconPath);
            Assert.True(e.Tags.SequenceEqual(a.Tags), $"Tags mismatch for AR {e.Id}");
            Assert.Equal(e.Effects.Count, a.Effects.Count);
            foreach (var kv in e.Effects)
            {
                Assert.True(a.Effects.TryGetValue(kv.Key, out var av), $"Missing AR effect {kv.Key} on {e.Id}");
                Assert.Equal(kv.Value, av);
            }
        }

        Assert.Equal(expected.Communities.Count, actual.Communities.Count);
        for (int i = 0; i < expected.Communities.Count; i++)
        {
            var e = expected.Communities[i];
            var a = actual.Communities[i];
            Assert.Equal(e.Id, a.Id);
            Assert.Equal(e.DisplayNameZh, a.DisplayNameZh);
            Assert.Equal(e.DisplayNameEn, a.DisplayNameEn);
            Assert.Equal(e.IconPath, a.IconPath);
        }

        Assert.Equal(expected.SupportElements.Count, actual.SupportElements.Count);
        for (int i = 0; i < expected.SupportElements.Count; i++)
        {
            var e = expected.SupportElements[i];
            var a = actual.SupportElements[i];
            Assert.Equal(e.Key, a.Key);
            Assert.Equal(e.LabelZh, a.LabelZh);
            Assert.Equal(e.IconPath, a.IconPath);
            Assert.Equal(e.SupportTabIconPath, a.SupportTabIconPath);
        }

        Assert.Equal(expected.ArEffectLabels.Count, actual.ArEffectLabels.Count);
        foreach (var kv in expected.ArEffectLabels)
        {
            Assert.True(actual.ArEffectLabels.TryGetValue(kv.Key, out var av));
            Assert.Equal(kv.Value, av);
        }
    }

    private static void CatalogIconIndexMatchesOriginalParserItemForItem(string repoRoot)
    {
        var indexPath = Path.Combine(repoRoot, "assets", "index", FormationCatalog.IconIndexFileName);
        Assert.True(File.Exists(indexPath), $"Expected prebuilt icon index at {indexPath}");

        // Verify zero absolute or traversal paths inside catalog_icons.json
        int absolutePaths = 0;
        using (var fs = File.OpenRead(indexPath))
        using (var doc = JsonDocument.Parse(fs))
        {
            void CheckRelPath(string? rel)
            {
                if (string.IsNullOrEmpty(rel)) return;
                if (rel.Contains('\\') || rel.Contains(':') || rel.StartsWith('/') || Path.IsPathRooted(rel) || rel.Split('/').Contains(".."))
                    absolutePaths++;
            }

            foreach (var sec in new[] { "characters", "ar", "communities" })
            {
                if (doc.RootElement.TryGetProperty(sec, out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in obj.EnumerateObject())
                        CheckRelPath(prop.Value.GetString());
                }
            }
            if (doc.RootElement.TryGetProperty("support_elements", out var supObj) && supObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in supObj.EnumerateObject())
                {
                    CheckRelPath(prop.Value.GetProperty("element").GetString());
                    CheckRelPath(prop.Value.GetProperty("support").GetString());
                }
            }
        }
        Assert.Equal(0, absolutePaths);

        var indexed = FormationCatalog.Load(repoRoot, useIconIndex: true);
        var legacy = FormationCatalog.Load(repoRoot, useIconIndex: false);

        Assert.True(indexed.LoadStats.UsedIconIndex, "Expected indexed load to use catalog_icons.json");
        Assert.Equal(0, indexed.LoadStats.FallbackScans);
        Assert.True(indexed.LoadStats.IndexHits >= 1300, $"Expected >= 1300 index hits, got {indexed.LoadStats.IndexHits}");
        Assert.False(legacy.LoadStats.UsedIconIndex);
        Assert.True(legacy.LoadStats.FallbackScans >= 1300);

        AssertCatalogParity(legacy, indexed);

        Console.WriteLine(
            $"    [Metric 3.1/CatalogParity] chars={indexed.Characters.Count} ar={indexed.ArCards.Count} " +
            $"communities={indexed.Communities.Count} supportElements={indexed.SupportElements.Count} " +
            $"mismatches=0 absolutePaths={absolutePaths}");
    }

    private static void CatalogIconIndexFallbackOnMissingOrPartialMiss()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-cat-fb-{Guid.NewGuid():N}");
        try
        {
            var idxDir = Path.Combine(tempRoot, "assets", "index");
            var imgDir = Path.Combine(tempRoot, "assets", "resource", "base", "image");
            Directory.CreateDirectory(idxDir);
            Directory.CreateDirectory(Path.Combine(imgDir, "character", "alpha", "01", "default"));
            Directory.CreateDirectory(Path.Combine(imgDir, "character", "beta", "02", "skin1"));
            Directory.CreateDirectory(Path.Combine(imgDir, "character", "gamma", "fire", "default"));
            Directory.CreateDirectory(Path.Combine(imgDir, "ar"));
            Directory.CreateDirectory(Path.Combine(imgDir, "fight", "community"));
            Directory.CreateDirectory(Path.Combine(imgDir, "fight", "element"));
            Directory.CreateDirectory(Path.Combine(imgDir, "fight", "support"));

            File.WriteAllBytes(Path.Combine(imgDir, "character", "alpha", "01", "default", "icon_alpha01.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "character", "beta", "02", "skin1", "icon_beta02.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "character", "gamma", "fire", "default", "icon_gamma_fire.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "ar", "ar_one.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "ar", "ar_two.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "fight", "community", "community_agents.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "fight", "element", "element_fire.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(imgDir, "fight", "support", "support_fire.png"), [1, 2, 3]);

            File.WriteAllText(Path.Combine(idxDir, "characters.json"), """
            {
              "alpha": { "01": { "rarity": 5, "element": "fire", "weapon": "slash", "path": "character/alpha/01" } },
              "beta":  { "02": { "rarity": 4, "element": "water", "weapon": "magic", "path": "character/beta/02" } }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "characters_lowstar.json"), """
            {
              "gamma": { "rarity": 2, "weapon": "shoot", "fire": { "path": "character/gamma/fire" } }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "ar.json"), """
            {
              "ar_one": { "jp_rawname": "One", "rarity": 4, "path": "ar/ar_one.png" },
              "ar_two": { "jp_rawname": "Two", "rarity": 3, "path": "ar/ar_two.png" }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "ui.json"), """
            {
              "community": { "agents": "fight/community/community_agents.png" }
            }
            """);

            var baseline = FormationCatalog.Load(tempRoot, useIconIndex: false);

            // 1. Missing index -> transparent fallback to original parser
            var missingIdx = FormationCatalog.Load(tempRoot, useIconIndex: true);
            Assert.False(missingIdx.LoadStats.UsedIconIndex);
            AssertCatalogParity(baseline, missingIdx);

            // 2. Corrupt index -> transparent fallback to original parser
            var iconIndexPath = Path.Combine(idxDir, FormationCatalog.IconIndexFileName);
            File.WriteAllText(iconIndexPath, "{ not valid json");
            var corruptIdx = FormationCatalog.Load(tempRoot, useIconIndex: true);
            Assert.False(corruptIdx.LoadStats.UsedIconIndex);
            AssertCatalogParity(baseline, corruptIdx);

            // 3. Partial index (beta:02 omitted, ar_two omitted, gamma:fire poisoned with absolute path) -> hits + per-item fallback
            File.WriteAllText(iconIndexPath, """
            {
              "schema_version": 1,
              "characters": {
                "alpha:01": "character/alpha/01/default/icon_alpha01.png",
                "gamma:fire": "C:/unsafe/absolute.png"
              },
              "ar": {
                "ar_one": "ar/ar_one.png"
              },
              "communities": {
                "agents": "fight/community/community_agents.png"
              },
              "support_elements": {
                "fire": { "element": "fight/element/element_fire.png", "support": "fight/support/support_fire.png" }
              }
            }
            """);
            var partialIdx = FormationCatalog.Load(tempRoot, useIconIndex: true);
            Assert.True(partialIdx.LoadStats.UsedIconIndex);
            Assert.True(partialIdx.LoadStats.IndexHits >= 4, $"Expected >= 4 index hits, got {partialIdx.LoadStats.IndexHits}");
            Assert.True(partialIdx.LoadStats.FallbackScans >= 3, $"Expected >= 3 fallback scans for misses/unsafe path, got {partialIdx.LoadStats.FallbackScans}");
            AssertCatalogParity(baseline, partialIdx);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void CatalogFallsBackToAvatarAtlasWhenLooseIconsPruned()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-cat-atlas-{Guid.NewGuid():N}");
        try
        {
            var idxDir = Path.Combine(tempRoot, "assets", "index");
            var imgDir = Path.Combine(tempRoot, "assets", "resource", "base", "image");
            Directory.CreateDirectory(idxDir);
            Directory.CreateDirectory(imgDir);

            File.WriteAllText(Path.Combine(idxDir, "characters.json"), """
            {
              "alpha": { "01": { "rarity": 5, "element": "fire", "weapon": "slash", "path": "character/alpha/01" } },
              "beta":  { "02": { "rarity": 4, "element": "water", "weapon": "magic", "path": "character/beta/02" } }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "characters_lowstar.json"), """
            {
              "gamma": { "rarity": 2, "weapon": "shoot", "fire": { "path": "character/gamma/fire" } }
            }
            """);
            File.WriteAllText(Path.Combine(idxDir, "ar.json"), """
            {
              "ar_one": { "jp_rawname": "One", "rarity": 4, "path": "ar/ar_one.png" }
            }
            """);
            // Mirrors the pruned atlas build: the index keys survive with empty values.
            File.WriteAllText(Path.Combine(idxDir, FormationCatalog.IconIndexFileName), """
            {
              "schema_version": 1,
              "characters": { "alpha:01": "", "beta:02": "", "gamma:fire": "" },
              "ar": { "ar_one": "" }
            }
            """);
            var pngPath = Path.Combine(idxDir, FormationCatalog.AvatarAtlasPngFileName);
            File.WriteAllBytes(pngPath, [1, 2, 3]);
            File.WriteAllText(Path.Combine(idxDir, FormationCatalog.AvatarAtlasManifestFileName), """
            {
              "schema_version": 1,
              "atlas_png": "avatars_atlas.png",
              "tile_w": 8,
              "tile_h": 8,
              "characters": { "alpha:01": [0, 0], "beta:02": [1, 0], "gamma:fire": [2, 0] },
              "ar": { "ar_one": [3, 0] }
            }
            """);

            var catalog = FormationCatalog.Load(tempRoot, useIconIndex: true);

            Assert.True(catalog.Characters.Count >= 3, $"Expected >= 3 characters, got {catalog.Characters.Count}");
            var expectedPrefix = $"{FormationCatalog.AtlasIconPathPrefix}{pngPath}";
            var alpha = catalog.Characters.First(c => c.UniqueId == "alpha:01");
            Assert.True(alpha.IconPath == $"{expectedPrefix}|0|0|8|8", $"Unexpected alpha icon: {alpha.IconPath}");
            var beta = catalog.Characters.First(c => c.UniqueId == "beta:02");
            Assert.True(beta.IconPath == $"{expectedPrefix}|1|0|8|8", $"Unexpected beta icon: {beta.IconPath}");
            var gamma = catalog.Characters.First(c => c.UniqueId == "gamma:fire");
            Assert.True(gamma.IconPath == $"{expectedPrefix}|2|0|8|8", $"Unexpected gamma icon: {gamma.IconPath}");
            var arOne = catalog.ArCards.First(a => a.Id == "ar_one");
            Assert.True(arOne.IconPath == $"{expectedPrefix}|3|0|8|8", $"Unexpected AR icon: {arOne.IconPath}");

            // A character missing from the atlas manifest keeps an empty icon.
            File.WriteAllText(Path.Combine(idxDir, "characters.json"), """
            {
              "alpha": { "01": { "rarity": 5, "element": "fire", "weapon": "slash", "path": "character/alpha/01" } },
              "delta": { "01": { "rarity": 5, "element": "dark", "weapon": "slash", "path": "character/delta/01" } }
            }
            """);
            var reloaded = FormationCatalog.Load(tempRoot, useIconIndex: true);
            var delta = reloaded.Characters.FirstOrDefault(c => c.UniqueId == "delta:01");
            Assert.NotNull(delta);
            Assert.True(delta!.IconPath == "", $"Expected an empty icon for the un-atlased delta, got: {delta.IconPath}");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void CatalogLoadLatencyP95Under30Ms(string repoRoot)
    {
        // Warm up JIT & OS file cache cleanly
        _ = FormationCatalog.Load(repoRoot);
        _ = FormationCatalog.Load(repoRoot);

        const int runs = 40;
        var samples = new List<double>(runs);
        FormationCatalog? last = null;
        for (int i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            last = FormationCatalog.Load(repoRoot);
            sw.Stop();
            Assert.True(last.LoadStats.UsedIconIndex, "Catalog load must use prebuilt icon index");
            Assert.Equal(0, last.LoadStats.FallbackScans);
            Assert.True(last.Characters.Count >= 1000);
            Assert.True(last.ArCards.Count >= 250);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        var p50 = samples[(int)Math.Ceiling(0.50 * runs) - 1];
        var p95 = samples[(int)Math.Ceiling(0.95 * runs) - 1];
        var max = samples[^1];

        Console.WriteLine(
            $"    [Metric 3.1/CatalogLoad] runs={runs} p50={p50:F2}ms p95={p95:F2}ms max={max:F2}ms " +
            $"chars={last!.Characters.Count} ar={last.ArCards.Count} indexHits={last.LoadStats.IndexHits} fallbackScans={last.LoadStats.FallbackScans}");

        Assert.True(p95 <= 30.0, $"Expected FormationCatalog.Load p95 <= 30.0 ms, got p95={p95:F2} ms (p50={p50:F2} ms, max={max:F2} ms)");
    }

    private static void ThreeIndependentDomains_SerializeStrictValidateAndRoundTrip()
    {
        // 1. Formation domain
        var form = FormationPresetDocument.CreateDefault("火系速刷编队");
        form.Description = "队长+替补";
        form.Community = "summoners";
        form.Slots[0].CharacterKey = "moritaka";
        form.Slots[0].VariantId = 4;
        form.Slots[0].ArId = "ar_andvari_alberich";
        form.SetSupportPosition(3);

        var formCode = PresetShareCodec.EncodeFormation(form);
        Assert.True(formCode.StartsWith(FormationPresetDocument.SharePrefix, StringComparison.Ordinal));
        var decodedForm = PresetShareCodec.DecodeFormation(formCode);
        Assert.Equal("火系速刷编队", decodedForm.Name);
        Assert.Equal("summoners", decodedForm.Community);
        Assert.Equal("moritaka", decodedForm.Slots[0].CharacterKey);
        Assert.True(decodedForm.Slots[2].IsSupport);

        // 2. Support strategy domain (emits Python-compatible team.SUPPORT.rule)
        var sup = SupportStrategyDocument.CreateDefault("高攻助战策略");
        sup.SupportRule.SearchLevelCount = 6;
        sup.SupportRule.MaxPagesPerTab = 4;
        sup.SupportRule.Filters.Add(new SupportFilterBlock { Field = "ATK", Op = "gte", Value = "8000" });
        sup.SupportRule.SortMode = "expression";
        sup.SupportRule.SortExpression = "0.4 * HP + 0.6 * ATK";

        var supCode = PresetShareCodec.EncodeSupport(sup);
        Assert.True(supCode.StartsWith(SupportStrategyDocument.SharePrefix, StringComparison.Ordinal));
        var decodedSup = PresetShareCodec.DecodeSupport(supCode);
        Assert.Equal("高攻助战策略", decodedSup.Name);
        Assert.Equal(6, decodedSup.SupportRule.SearchLevelCount);
        Assert.Equal(4, decodedSup.SupportRule.MaxPagesPerTab);
        Assert.Equal(1, decodedSup.SupportRule.Filters.Count);
        Assert.Contains("\"SUPPORT\"", decodedSup.ToJson());

        // 3. Auto combat domain (both official and custom script modes)
        var official = CombatStrategyDocument.CreateDefault("官方自动四倍速");
        official.Mode = "official";
        official.AutoSkill = true;
        official.Speed4x = true;
        var officialJson = official.ToJson();
        Assert.False(officialJson.Contains("\"fight\""), "Official combat mode must omit fight node so Python enters official auto.");
        var decodedOfficial = PresetShareCodec.DecodeCombat(PresetShareCodec.EncodeCombat(official));
        Assert.Equal("official", decodedOfficial.Mode);
        Assert.True(decodedOfficial.AutoSkill);
        Assert.True(decodedOfficial.Speed4x);

        var scriptDoc = CombatStrategyDocument.CreateDefault("脚本速刷");
        scriptDoc.Mode = "script";
        scriptDoc.FightNode = FightActionValidator.Validate(FightActionValidator.DefaultTemplate).ParsedNode;
        var decodedScript = PresetShareCodec.DecodeCombat(PresetShareCodec.EncodeCombat(scriptDoc));
        Assert.Equal("script", decodedScript.Mode);
        Assert.NotNull(decodedScript.FightNode);
    }

    private static void StrictImportValidator_RejectsWrongTypeBadVersionMissingFieldsAndIllegalValues()
    {
        var formJson = FormationPresetDocument.CreateDefault("编队A").ToJson();
        var supJson = SupportStrategyDocument.CreateDefault("助战B").ToJson();
        var cmbJson = CombatStrategyDocument.CreateDefault("战斗C").ToJson();

        // Cross-domain JSON & share code mismatches must fail with clear Chinese errors
        var cross1 = PresetShareCodec.ValidateImport(PresetDomainKind.Support, formJson);
        Assert.False(cross1.IsValid);
        Assert.Contains("类型不匹配", cross1.Error);

        var cross2 = PresetShareCodec.ValidateImport(PresetDomainKind.Combat, supJson);
        Assert.False(cross2.IsValid);
        Assert.Contains("类型不匹配", cross2.Error);

        var cross3 = PresetShareCodec.ValidateImport(PresetDomainKind.Formation, cmbJson);
        Assert.False(cross3.IsValid);
        Assert.Contains("类型不匹配", cross3.Error);

        var crossCode = PresetShareCodec.ValidateImport(
            PresetDomainKind.Formation,
            PresetShareCodec.EncodeSupport(SupportStrategyDocument.CreateDefault("错配分享码")));
        Assert.False(crossCode.IsValid);
        Assert.Contains("类型不匹配", crossCode.Error);

        // Missing meta.type, unsupported version, empty name, unknown top-level key
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Formation, """{"meta":{"schema_version":3,"name":"x"},"team":{}}""").IsValid);
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Formation, """{"meta":{"type":"formation","schema_version":99,"name":"x"},"team":{}}""").IsValid);
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Formation, """{"meta":{"type":"formation","schema_version":3,"name":""},"team":{}}""").IsValid);
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Formation, """{"meta":{"type":"formation","schema_version":3,"name":"x"},"team":{},"extra":1}""").IsValid);

        // Illegal support values (out-of-range search_level / bad regex / bad sort mode)
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Support, """
            {"meta":{"type":"support","schema_version":3,"name":"bad"},"team":{"SUPPORT":{"rule":{"search_level":99}}}}
            """).IsValid);
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Support, """
            {"meta":{"type":"support","schema_version":3,"name":"bad"},"team":{"SUPPORT":{"rule":{"custom_filter":true,"filter_expression":"CHAR ~= \"[bad\""}}}}
            """).IsValid);

        // Illegal combat values (script mode without fight, invalid combat mode)
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Combat, """
            {"meta":{"type":"combat","schema_version":3,"name":"bad"},"combat":{"mode":"script"}}
            """).IsValid);
        Assert.False(PresetShareCodec.ValidateImport(PresetDomainKind.Combat, """
            {"meta":{"type":"combat","schema_version":3,"name":"bad"},"combat":{"mode":"unknown_mode"}}
            """).IsValid);
    }

    private static void LegacyPresetMigration_SplitsCoupledFileIntoThreeDomainsIdempotently()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"haa-legacy-split-{Guid.NewGuid():N}");
        try
        {
            var autoDir = Path.Combine(tmp, "data", "auto_combat");
            Directory.CreateDirectory(autoDir);
            var legacyPath = Path.Combine(autoDir, "legacy_farm.json");
            File.WriteAllText(legacyPath, """
            {
              "meta": { "name": "旧版混合方案", "schema_version": 2 },
              "team": {
                "LEADER": { "name": "moritaka", "id": 4 },
                "SUPPORT": {
                  "position": 4,
                  "rule": {
                    "search_level": 4,
                    "max_pages_per_tab": 5,
                    "filters": [{ "indent": 0, "or": false, "not": false, "field": "ATK", "op": "gte", "value": 7500 }],
                    "sort": { "mode": "atk", "descending": true },
                    "fallback": "highest_atk"
                  }
                }
              },
              "fight": {
                "pos": { "1": [0, 0] },
                "action": { "0": { "char": 1, "action": ["U"] } }
              }
            }
            """);

            var first = PresetRepository.MigrateLegacyPresets(tmp);
            Assert.Equal(1, first.MigratedFormationCount);
            Assert.Equal(1, first.MigratedSupportCount);
            Assert.Equal(1, first.MigratedCombatCount);
            Assert.True(File.Exists(legacyPath), "Original legacy file must never be deleted.");
            Assert.True(File.Exists(Path.Combine(autoDir, "formations", "legacy_farm.json")));
            Assert.True(File.Exists(Path.Combine(autoDir, "supports", "legacy_farm.json")));
            Assert.True(File.Exists(Path.Combine(autoDir, "combats", "legacy_farm.json")));

            // Second run is strictly idempotent (0 new migrations)
            var second = PresetRepository.MigrateLegacyPresets(tmp);
            Assert.Equal(0, second.MigratedFormationCount);
            Assert.Equal(0, second.MigratedSupportCount);
            Assert.Equal(0, second.MigratedCombatCount);

            // Domain listing deduplicates migrated legacy file so each domain lists exactly 1 item
            var formList = PresetRepository.ListPresetsByDomain(tmp, PresetDomainKind.Formation);
            var supList = PresetRepository.ListPresetsByDomain(tmp, PresetDomainKind.Support);
            var cmbList = PresetRepository.ListPresetsByDomain(tmp, PresetDomainKind.Combat);
            Assert.Equal(1, formList.Count);
            Assert.Equal("formations/legacy_farm.json", formList[0].RelativePath);
            Assert.Equal(1, supList.Count);
            Assert.Equal("supports/legacy_farm.json", supList[0].RelativePath);
            Assert.Equal(1, cmbList.Count);
            Assert.Equal("combats/legacy_farm.json", cmbList[0].RelativePath);
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
    }
}
