using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haa.Core.Formation;

public sealed class TeamSlotConfig
{
    /// <summary>1..6 (1 is always LEADER; 1..4 are front-line, 5..6 are sub/bench).</summary>
    public int Position { get; set; }
    public bool IsLeader => Position == 1;
    public bool IsSupport { get; set; }
    public string CharacterKey { get; set; } = "";
    public int VariantId { get; set; }
    public string LowStarElement { get; set; } = "";
    public string ArId { get; set; } = "";

    public bool HasCharacter => !IsSupport && !string.IsNullOrWhiteSpace(CharacterKey);
}

public sealed class SupportFilterBlock
{
    /// <summary>Python-style indentation depth (0..3). Same indent = same precedence level; deeper indent = grouped child block.</summary>
    public int Indent { get; set; }

    /// <summary>When true, combines with preceding sibling using OR (default sibling combiner is AND).</summary>
    public bool IsOr { get; set; }

    /// <summary>When true, negates this condition (or negates the indented child block when Field is empty).</summary>
    public bool IsNot { get; set; }

    /// <summary>Legacy combiner facade kept for backward compatibility (is | and | or | not).</summary>
    public string Logic
    {
        get => IsNot ? "not" : (IsOr ? "or" : "and");
        set
        {
            var s = (value ?? "").Trim().ToLowerInvariant();
            IsOr = s == "or";
            IsNot = s == "not";
        }
    }

    /// <summary>Empty string (pure group node) | character | ar | ar_effect | element | is_friend | Level | Skill | S.A.Lv | HP | ATK | AR_Lv | SLevel | SSkill | SHP | SATK</summary>
    public string Field { get; set; } = "ATK";

    /// <summary>eq | gte | gt | lte | lt</summary>
    public string Op { get; set; } = "gte";

    /// <summary>String value (character key, AR id, AR effect key, element, bool, or numeric string).</summary>
    public string Value { get; set; } = "7000";

    /// <summary>Optional variant id (0 = any variant) when Field == "character".</summary>
    public int VariantId { get; set; }

    /// <summary>Optional low-star element when Field == "character".</summary>
    public string Element { get; set; } = "";
}

public sealed class SupportRuleConfig
{
    public static readonly IReadOnlySet<string> NamedSearchLevels =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "free",
            "preferred",
            "major",
            "all",
            "custom",
        };

    private string _searchLevel = "preferred";
    private int? _searchLevelNumeric;

    /// <summary>True when search_level is an explicit numeric tab count (1..12) rather than a named mode.</summary>
    public bool IsNumericSearchLevel => _searchLevelNumeric.HasValue;

    /// <summary>
    /// Numeric 1..12 view of search_level (1 = FREE only, N = first N attribute tabs, 12 = all 12 tabs).
    /// Setting this switches search_level to an explicit numeric count (1..12).
    /// </summary>
    public int SearchLevelCount
    {
        get => _searchLevelNumeric ?? ParseSearchLevel(_searchLevel);
        set
        {
            var clamped = Math.Clamp(value, 1, 12);
            _searchLevelNumeric = clamped;
            _searchLevel = clamped.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Lossless search_level representation: named mode (free | preferred | major | all | custom)
    /// or numeric string ("1".."12"). Defaults to "preferred".
    /// </summary>
    public string SearchLevel
    {
        get => _searchLevelNumeric.HasValue
            ? _searchLevelNumeric.Value.ToString(CultureInfo.InvariantCulture)
            : _searchLevel;
        set
        {
            var normalized = NormalizeSearchLevel(value, out var numeric);
            _searchLevel = normalized;
            _searchLevelNumeric = numeric;
        }
    }

    public static string NormalizeSearchLevel(string? raw, out int? numeric)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
        {
            var clamped = Math.Clamp(n, 1, 12);
            numeric = clamped;
            return clamped.ToString(CultureInfo.InvariantCulture);
        }

        if (NamedSearchLevels.Contains(s))
        {
            numeric = null;
            return s;
        }

        numeric = null;
        return "preferred";
    }

    public static int ParseSearchLevel(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return Math.Clamp(n, 1, 12);
        return s switch
        {
            "free" => 1,
            "preferred" => 2,
            "major" => 10,
            "all" => 12,
            _ => 1,
        };
    }

    public static string NormalizeFieldName(string? rawField)
    {
        var text = (rawField ?? "").Trim();
        if (string.IsNullOrEmpty(text))
            return "";
        var low = text.ToLowerInvariant().Replace('.', '_');
        if (low is "character" or "char" or "name") return "character";
        if (low is "ar" or "ar_card" or "ar_name") return "ar";
        if (low is "ar_effect" or "ar_tag") return "ar_effect";
        if (low is "element" or "attr" or "attribute") return "element";
        if (low is "is_friend" or "isfriend" or "friend") return "is_friend";
        return SupportFormulaEvaluator.Aliases.TryGetValue(low, out var canonical) ? canonical : text;
    }

    private static bool IsInfo2Field(string field) =>
        string.Equals(field, "HP", StringComparison.OrdinalIgnoreCase)
        || string.Equals(field, "ATK", StringComparison.OrdinalIgnoreCase)
        || string.Equals(field, "SHP", StringComparison.OrdinalIgnoreCase)
        || string.Equals(field, "SATK", StringComparison.OrdinalIgnoreCase)
        || string.Equals(field, "SLevel", StringComparison.OrdinalIgnoreCase)
        || string.Equals(field, "SSkill", StringComparison.OrdinalIgnoreCase);

    public List<string> SearchElements { get; set; } = [];
    public int MaxPagesPerTab { get; set; } = 5;

    /// <summary>prefer_friend | only_friend | any</summary>
    public string FriendMode { get; set; } = "prefer_friend";

    /// <summary>AND | OR</summary>
    public string MatchLogic { get; set; } = "AND";
    public bool UseCustomFilterExpression { get; set; }
    public string FilterExpression { get; set; } = "";
    public List<SupportFilterBlock> Filters { get; set; } = [];

    /// <summary>atk | hp | level | skill | sa_lv | ar_lv | hp_plus_atk | weighted | composite | expression</summary>
    public string SortMode { get; set; } = "atk";
    public string SortExpression { get; set; } = "0.4 * HP + 0.6 * ATK";
    public Dictionary<string, double> SortWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SortDescending { get; set; } = true;

    /// <summary>best_score | highest_atk | best_partial | first | fail</summary>
    public string FallbackMode { get; set; } = "highest_atk";

    public static bool EvaluateFilterTree(IReadOnlyList<SupportFilterBlock> filters, Func<SupportFilterBlock, bool> leafEvaluator)
    {
        if (filters.Count == 0)
            return true;

        var roots = new List<FilterTreeNode>();
        var stack = new Stack<(int Indent, FilterTreeNode Node)>();
        foreach (var item in filters)
        {
            var indent = Math.Max(0, item.Indent);
            var node = new FilterTreeNode(item);
            while (stack.Count > 0 && stack.Peek().Indent >= indent)
                stack.Pop();
            if (stack.Count > 0)
                stack.Peek().Node.Children.Add(node);
            else
                roots.Add(node);
            stack.Push((indent, node));
        }

        return EvalBlock(roots, leafEvaluator);
    }

    private sealed class FilterTreeNode(SupportFilterBlock item)
    {
        public SupportFilterBlock Item { get; } = item;
        public List<FilterTreeNode> Children { get; } = [];
    }

    private static bool EvalBlock(List<FilterTreeNode> nodes, Func<SupportFilterBlock, bool> leafEvaluator)
    {
        bool? acc = null;
        foreach (var node in nodes)
        {
            var val = EvalNode(node, leafEvaluator);
            if (acc is null)
                acc = val;
            else if (node.Item.IsOr)
                acc = acc.Value || val;
            else
                acc = acc.Value && val;
        }
        return acc ?? true;
    }

    private static bool EvalNode(FilterTreeNode node, Func<SupportFilterBlock, bool> leafEvaluator)
    {
        var item = node.Item;
        var hasCond = !string.IsNullOrWhiteSpace(item.Field);
        if (hasCond)
        {
            var selfVal = leafEvaluator(item);
            if (item.IsNot)
                selfVal = !selfVal;
            if (node.Children.Count == 0)
                return selfVal;
            if (node.Children[0].Item.IsOr)
            {
                var combined = selfVal;
                foreach (var ch in node.Children)
                {
                    var cv = EvalNode(ch, leafEvaluator);
                    combined = ch.Item.IsOr ? (combined || cv) : (combined && cv);
                }
                return combined;
            }
            return selfVal && EvalBlock(node.Children, leafEvaluator);
        }

        if (node.Children.Count == 0)
            return true;
        var childVal = EvalBlock(node.Children, leafEvaluator);
        return item.IsNot ? !childVal : childVal;
    }

    public (bool NeedsInfo1, bool NeedsInfo2) GetRequiredInfoViews()
    {
        var needsInfo1 = false;
        var needsInfo2 = false;

        if (UseCustomFilterExpression && !string.IsNullOrWhiteSpace(FilterExpression))
        {
            var exprRes = SupportFilterExpressionEvaluator.Evaluate(FilterExpression);
            if (exprRes.UsedVariables.Contains("AR_Lv"))
                needsInfo1 = true;
            if (exprRes.UsedVariables.Any(IsInfo2Field))
                needsInfo2 = true;
        }
        else
        {
            foreach (var f in Filters)
            {
                var nf = NormalizeFieldName(f.Field);
                if (string.Equals(nf, "AR_Lv", StringComparison.OrdinalIgnoreCase))
                    needsInfo1 = true;
                else if (IsInfo2Field(nf))
                    needsInfo2 = true;
            }
        }

        switch (SortMode.ToLowerInvariant())
        {
            case "ar_lv" or "arlv":
                needsInfo1 = true;
                break;
            case "atk" or "hp" or "hp_plus_atk" or "composite":
                needsInfo2 = true;
                break;
            case "weighted":
                foreach (var (rawKey, weight) in SortWeights)
                {
                    if (weight == 0.0 || !double.IsFinite(weight))
                        continue;
                    var nf = NormalizeFieldName(rawKey);
                    if (string.Equals(nf, "AR_Lv", StringComparison.OrdinalIgnoreCase))
                        needsInfo1 = true;
                    else if (IsInfo2Field(nf))
                        needsInfo2 = true;
                }
                break;
            case "expression":
                if (!string.IsNullOrWhiteSpace(SortExpression))
                {
                    var eval = SupportFormulaEvaluator.Evaluate(SortExpression);
                    if (!eval.IsValid)
                    {
                        needsInfo2 = true;
                    }
                    else
                    {
                        if (eval.UsedVariables.Contains("AR_Lv"))
                            needsInfo1 = true;
                        if (eval.UsedVariables.Any(IsInfo2Field))
                            needsInfo2 = true;
                    }
                }
                break;
        }

        if (string.Equals(FallbackMode, "highest_atk", StringComparison.OrdinalIgnoreCase))
            needsInfo2 = true;

        if (!needsInfo1 && !needsInfo2)
            needsInfo2 = true;

        return (needsInfo1, needsInfo2);
    }

    public SupportRuleConfig Clone() => new()
    {
        SearchLevel = SearchLevel,
        SearchElements = [.. SearchElements],
        MaxPagesPerTab = MaxPagesPerTab,
        FriendMode = FriendMode,
        MatchLogic = MatchLogic,
        UseCustomFilterExpression = UseCustomFilterExpression,
        FilterExpression = FilterExpression,
        Filters = Filters.Select(f => new SupportFilterBlock
        {
            Indent = f.Indent,
            IsOr = f.IsOr,
            IsNot = f.IsNot,
            Field = f.Field,
            Op = f.Op,
            Value = f.Value,
            VariantId = f.VariantId,
            Element = f.Element,
        }).ToList(),
        SortMode = SortMode,
        SortExpression = SortExpression,
        SortWeights = new Dictionary<string, double>(SortWeights, StringComparer.OrdinalIgnoreCase),
        SortDescending = SortDescending,
        FallbackMode = FallbackMode,
    };
}

public sealed class TeamPresetDocument
{
    public string Name { get; set; } = "新建配队";
    public string Description { get; set; } = "";
    public int SchemaVersion { get; set; } = 2;
    public List<TeamSlotConfig> Slots { get; set; } = CreateDefaultSlots();
    public string Community { get; set; } = "";
    public SupportRuleConfig SupportRule { get; set; } = new();

    /// <summary>Preserved verbatim for compatibility with existing fight movement scripts.</summary>
    public JsonNode? FightNode { get; set; }

    public static List<TeamSlotConfig> CreateDefaultSlots(int supportPosition = 4) =>
    [
        new TeamSlotConfig { Position = 1, IsSupport = false },
        new TeamSlotConfig { Position = 2, IsSupport = supportPosition == 2 },
        new TeamSlotConfig { Position = 3, IsSupport = supportPosition == 3 },
        new TeamSlotConfig { Position = 4, IsSupport = supportPosition == 4 },
        new TeamSlotConfig { Position = 5, IsSupport = supportPosition == 5 },
        new TeamSlotConfig { Position = 6, IsSupport = supportPosition == 6 },
    ];

    public static TeamPresetDocument CreateDefault(string name = "新建配队") => new()
    {
        Name = name,
        Slots = CreateDefaultSlots(4),
        SupportRule = new SupportRuleConfig
        {
            SearchLevel = "preferred",
            MaxPagesPerTab = 5,
            FriendMode = "prefer_friend",
            MatchLogic = "AND",
            SortMode = "atk",
            FallbackMode = "highest_atk",
        },
    };

    public void SetSupportPosition(int targetPosition)
    {
        if (targetPosition < 2 || targetPosition > 6)
            return;
        var current = Slots.FirstOrDefault(s => s.IsSupport);
        var target = Slots.FirstOrDefault(s => s.Position == targetPosition);
        if (target is null || current == target)
            return;

        if (current is not null)
        {
            // Move existing character from target slot into old support slot so user doesn't lose their card!
            current.IsSupport = false;
            current.CharacterKey = target.CharacterKey;
            current.VariantId = target.VariantId;
            current.LowStarElement = target.LowStarElement;
            current.ArId = target.ArId;
        }

        target.IsSupport = true;
        target.CharacterKey = "";
        target.VariantId = 0;
        target.LowStarElement = "";
        target.ArId = "";
    }

    public static TeamPresetDocument FromJson(string json, string? fallbackName = null)
    {
        var doc = CreateDefault(fallbackName ?? "未命名配队");
        var root = JsonNode.Parse(json)?.AsObject()
            ?? throw new JsonException("配置根节点必须是 JSON 对象");

        if (root["meta"] is JsonObject meta)
        {
            var mName = meta["name"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(mName)) doc.Name = mName;
            doc.Description = meta["description"]?.GetValue<string>() ?? "";
            if (meta["schema_version"] is JsonValue sv && sv.TryGetValue<int>(out var ver))
                doc.SchemaVersion = ver;
        }

        doc.FightNode = root["fight"]?.DeepClone();

        if (root["team"] is JsonObject team)
        {
            // Reset slots before filling
            foreach (var s in doc.Slots)
            {
                s.IsSupport = false;
                s.CharacterKey = "";
                s.VariantId = 0;
                s.LowStarElement = "";
                s.ArId = "";
            }

            doc.Community = team["community"]?.GetValue<string>() ?? "";

            // Determine slot mapping following formation.py rules:
            // Keys in order: LEADER -> 1, numeric keys "2".."6" -> that position, SUPPORT -> position in key order
            int seqPos = 1;
            int supportPos = -1;
            JsonObject? supportObj = null;

            foreach (var kv in team)
            {
                if (string.Equals(kv.Key, "community", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kv.Value is not JsonObject obj)
                    continue;

                if (string.Equals(kv.Key, "LEADER", StringComparison.OrdinalIgnoreCase))
                {
                    FillSlot(doc.Slots[0], obj);
                }
                else if (string.Equals(kv.Key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                {
                    seqPos++;
                    var explicitPos = 0;
                    if (obj["position"] is JsonValue posVal)
                    {
                        if (posVal.TryGetValue<int>(out var ip)) explicitPos = ip;
                        else if (int.TryParse(posVal.ToString(), out var pp)) explicitPos = pp;
                    }
                    supportPos = explicitPos is >= 2 and <= 6 ? explicitPos : Math.Clamp(seqPos, 2, 6);
                    if (explicitPos is >= 2 and <= 6)
                        seqPos = Math.Max(seqPos, explicitPos);
                    supportObj = obj;
                }
                else if (int.TryParse(kv.Key, out var numPos) && numPos is >= 2 and <= 6)
                {
                    seqPos = Math.Max(seqPos + 1, numPos);
                    FillSlot(doc.Slots[numPos - 1], obj);
                }
            }

            if (supportPos < 2)
                supportPos = doc.Slots.Skip(1).FirstOrDefault(s => !s.HasCharacter)?.Position ?? 6;
            doc.Slots[supportPos - 1].IsSupport = true;
            doc.Slots[supportPos - 1].CharacterKey = "";
            doc.Slots[supportPos - 1].ArId = "";

            if (supportObj is not null)
                doc.SupportRule = ParseSupportRule(supportObj);
        }

        return doc;
    }

    public string ToJson(bool indented = true)
    {
        var root = new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["name"] = Name,
                ["description"] = Description,
                ["schema_version"] = 2,
            },
        };

        var teamObj = new JsonObject();
        foreach (var slot in Slots.OrderBy(s => s.Position))
        {
            if (slot.IsLeader)
            {
                if (slot.HasCharacter)
                    teamObj["LEADER"] = SerializeCharacterSlot(slot);
                continue;
            }

            if (slot.IsSupport)
            {
                teamObj["SUPPORT"] = SerializeSupportSlot(SupportRule, slot.Position);
                continue;
            }

            if (slot.HasCharacter)
                teamObj[slot.Position.ToString()] = SerializeCharacterSlot(slot);
        }

        if (!string.IsNullOrWhiteSpace(Community))
            teamObj["community"] = Community.Trim();

        root["team"] = teamObj;
        if (FightNode is not null)
            root["fight"] = FightNode.DeepClone();

        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return root.ToJsonString(options);
    }

    internal static void FillSlot(TeamSlotConfig slot, JsonObject obj)
    {
        slot.CharacterKey = obj["name"]?.GetValue<string>()?.Trim() ?? "";
        slot.LowStarElement = obj["element"]?.GetValue<string>()?.Trim() ?? "";
        if (obj["id"] is JsonValue idVal)
        {
            if (idVal.TryGetValue<int>(out var iv)) slot.VariantId = iv;
            else if (int.TryParse(idVal.ToString(), out var pv)) slot.VariantId = pv;
        }
        slot.ArId = obj["AR"]?.GetValue<string>()?.Trim() ?? "";
    }

    internal static JsonObject SerializeCharacterSlot(TeamSlotConfig slot)
    {
        var obj = new JsonObject
        {
            ["name"] = slot.CharacterKey.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(slot.LowStarElement))
        {
            obj["element"] = slot.LowStarElement.Trim();
        }
        else
        {
            obj["id"] = slot.VariantId > 0 ? slot.VariantId : 1;
        }
        if (!string.IsNullOrWhiteSpace(slot.ArId))
            obj["AR"] = slot.ArId.Trim();
        return obj;
    }

    internal static JsonObject SerializeSupportSlot(SupportRuleConfig rule, int position = 6)
    {
        var obj = new JsonObject
        {
            ["position"] = Math.Clamp(position, 2, 6),
        };

        // Populate legacy-compatible top-level keys from positive rule filters so older tools/summaries still read cleanly
        var charFilter = rule.Filters.FirstOrDefault(f =>
            string.Equals(f.Field, "character", StringComparison.OrdinalIgnoreCase) && !f.IsNot);
        if (charFilter is not null && !string.IsNullOrWhiteSpace(charFilter.Value))
        {
            obj["name"] = charFilter.Value.Trim();
            if (charFilter.VariantId > 0)
                obj["id"] = charFilter.VariantId;
        }
        var arFilter = rule.Filters.FirstOrDefault(f =>
            string.Equals(f.Field, "ar", StringComparison.OrdinalIgnoreCase) && !f.IsNot);
        if (arFilter is not null && !string.IsNullOrWhiteSpace(arFilter.Value))
            obj["AR"] = arFilter.Value.Trim();

        var filtersArr = new JsonArray();
        foreach (var f in rule.Filters)
        {
            var fo = new JsonObject
            {
                ["indent"] = Math.Clamp(f.Indent, 0, 6),
                ["or"] = f.IsOr,
                ["not"] = f.IsNot,
                ["field"] = f.Field,
            };

            if (!string.IsNullOrWhiteSpace(f.Field))
            {
                fo["op"] = f.Op;
                if (string.Equals(f.Field, "is_friend", StringComparison.OrdinalIgnoreCase))
                    fo["value"] = string.IsNullOrWhiteSpace(f.Value)
                        || string.Equals(f.Value, "true", StringComparison.OrdinalIgnoreCase)
                        || f.Value == "1";
                else if (f.Field is "Level" or "Skill" or "S.A.Lv" or "HP" or "ATK" or "AR_Lv" or "SLevel" or "SSkill" or "SHP" or "SATK")
                    fo["value"] = int.TryParse(f.Value, out var iv) ? iv : 0;
                else
                    fo["value"] = f.Value;

                if (string.Equals(f.Field, "character", StringComparison.OrdinalIgnoreCase))
                {
                    if (f.VariantId > 0) fo["variant_id"] = f.VariantId;
                    if (!string.IsNullOrWhiteSpace(f.Element)) fo["element"] = f.Element;
                }
            }
            filtersArr.Add(fo);
        }

        var elemsArr = new JsonArray();
        foreach (var e in rule.SearchElements.Distinct(StringComparer.OrdinalIgnoreCase))
            elemsArr.Add(e);

        var sortObj = new JsonObject
        {
            ["mode"] = rule.SortMode,
            ["expression"] = rule.SortExpression,
            ["descending"] = rule.SortDescending,
        };
        if (rule.SortWeights.Count > 0)
        {
            var weightsObj = new JsonObject();
            foreach (var kv in rule.SortWeights)
            {
                var key = SupportRuleConfig.NormalizeFieldName(kv.Key);
                if (!string.IsNullOrEmpty(key) && double.IsFinite(kv.Value))
                    weightsObj[key] = kv.Value;
            }
            if (weightsObj.Count > 0)
                sortObj["weights"] = weightsObj;
        }

        JsonNode searchLevelNode = rule.IsNumericSearchLevel
            ? JsonValue.Create(Math.Clamp(rule.SearchLevelCount, 1, 12))!
            : JsonValue.Create(rule.SearchLevel)!;

        obj["rule"] = new JsonObject
        {
            ["search_level"] = searchLevelNode,
            ["search_elements"] = elemsArr,
            ["max_pages_per_tab"] = Math.Clamp(rule.MaxPagesPerTab, 1, 11),
            ["friend_mode"] = rule.FriendMode,
            ["match_logic"] = rule.MatchLogic,
            ["custom_filter"] = rule.UseCustomFilterExpression,
            ["filter_expression"] = rule.FilterExpression ?? "",
            ["filters"] = filtersArr,
            ["sort"] = sortObj,
            ["fallback"] = NormalizeFallbackMode(rule.FallbackMode),
        };

        return obj;
    }

    internal static SupportRuleConfig ParseSupportRule(JsonObject supportObj)
    {
        if (supportObj["rule"] is JsonObject r)
        {
            var cfg = new SupportRuleConfig
            {
                MaxPagesPerTab = r["max_pages_per_tab"] is JsonValue mp && mp.TryGetValue<int>(out var mpv) ? Math.Clamp(mpv, 1, 11) : 4,
                FriendMode = r["friend_mode"]?.GetValue<string>() ?? "prefer_friend",
                MatchLogic = r["match_logic"]?.GetValue<string>() ?? "AND",
                UseCustomFilterExpression = r["custom_filter"] is JsonValue cfv && cfv.TryGetValue<bool>(out var cfb) && cfb,
                FilterExpression = r["filter_expression"]?.GetValue<string>() ?? "",
                FallbackMode = NormalizeFallbackMode(r["fallback"]?.GetValue<string>()),
            };

            if (r["search_level"] is JsonValue slVal)
            {
                if (slVal.TryGetValue<bool>(out _))
                    cfg.SearchLevelCount = 1;
                else if (slVal.TryGetValue<int>(out var slInt))
                    cfg.SearchLevelCount = Math.Clamp(slInt, 1, 12);
                else if (slVal.TryGetValue<string>(out var slStr))
                    cfg.SearchLevel = slStr;
                else
                    cfg.SearchLevel = slVal.ToString();
            }

            if (r["search_elements"] is JsonArray seArr)
            {
                foreach (var n in seArr)
                {
                    var s = n?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(s)) cfg.SearchElements.Add(s.Trim().ToLowerInvariant());
                }
            }

            if (r["filters"] is JsonArray fArr)
            {
                var defaultOr = string.Equals(cfg.MatchLogic, "OR", StringComparison.OrdinalIgnoreCase);
                for (int idx = 0; idx < fArr.Count; idx++)
                {
                    if (fArr[idx] is not JsonObject fo) continue;
                    var field = fo["field"]?.GetValue<string>() ?? "";
                    var indent = fo["indent"] is JsonValue indVal && indVal.TryGetValue<int>(out var indInt)
                        ? Math.Clamp(indInt, 0, 6)
                        : 0;

                    bool isOr;
                    bool isNot;
                    if (fo.ContainsKey("or") || fo.ContainsKey("not"))
                    {
                        isOr = fo["or"] is JsonValue ov && ov.TryGetValue<bool>(out var ob) && ob;
                        isNot = fo["not"] is JsonValue nv && nv.TryGetValue<bool>(out var nb) && nb;
                    }
                    else
                    {
                        var rawLogic = fo["logic"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(rawLogic))
                        {
                            var norm = NormalizeFilterLogic(rawLogic);
                            isOr = norm == "or";
                            isNot = norm == "not";
                        }
                        else
                        {
                            isOr = idx > 0 && defaultOr;
                            isNot = false;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(field) && !isOr && !isNot)
                        continue;

                    var op = fo["op"]?.GetValue<string>() ?? "gte";
                    var val = fo["value"]?.ToString() ?? "";
                    var vid = fo["variant_id"] is JsonValue vv && vv.TryGetValue<int>(out var vInt) ? vInt : 0;
                    var elem = fo["element"]?.GetValue<string>() ?? "";
                    cfg.Filters.Add(new SupportFilterBlock
                    {
                        Indent = indent,
                        IsOr = isOr,
                        IsNot = isNot,
                        Field = field,
                        Op = op,
                        Value = val,
                        VariantId = vid,
                        Element = elem,
                    });
                }
            }

            if (r["sort"] is JsonObject sObj)
            {
                cfg.SortMode = sObj["mode"]?.GetValue<string>() ?? "atk";
                cfg.SortExpression = sObj["expression"]?.GetValue<string>() ?? "0.4 * HP + 0.6 * ATK";
                cfg.SortDescending = sObj["descending"] is not JsonValue dv || !dv.TryGetValue<bool>(out var db) || db;
                if (sObj["weights"] is JsonObject wObj)
                {
                    foreach (var kv in wObj)
                    {
                        var key = SupportRuleConfig.NormalizeFieldName(kv.Key);
                        if (string.IsNullOrEmpty(key)) continue;
                        if (kv.Value is JsonValue jv)
                        {
                            if (jv.TryGetValue<bool>(out var bVal))
                                cfg.SortWeights[key] = bVal ? 1.0 : 0.0;
                            else if (jv.TryGetValue<double>(out var dVal) && double.IsFinite(dVal))
                                cfg.SortWeights[key] = dVal;
                            else if (double.TryParse(jv.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                                cfg.SortWeights[key] = parsed;
                        }
                    }
                }
            }

            return cfg;
        }

        // Convert legacy v1 SUPPORT object into equivalent v2 visual rule
        var legacy = new SupportRuleConfig
        {
            SearchLevel = "preferred",
            MaxPagesPerTab = 4,
            FriendMode = "prefer_friend",
            MatchLogic = "AND",
            SortMode = "atk",
            FallbackMode = "highest_atk",
        };

        var name = supportObj["name"]?.GetValue<string>()?.Trim();
        var id = supportObj["id"] is JsonValue idv && idv.TryGetValue<int>(out var idInt) ? idInt : 0;
        if (!string.IsNullOrWhiteSpace(name))
        {
            legacy.Filters.Add(new SupportFilterBlock
            {
                Logic = legacy.Filters.Count == 0 ? "is" : "and",
                Field = "character",
                Op = "eq",
                Value = name,
                VariantId = id,
            });
        }

        var ar = supportObj["AR"]?.GetValue<string>()?.Trim();
        if (!string.IsNullOrWhiteSpace(ar))
        {
            legacy.Filters.Add(new SupportFilterBlock
            {
                Logic = legacy.Filters.Count == 0 ? "is" : "and",
                Field = "ar",
                Op = "eq",
                Value = ar,
            });
        }

        string[] numKeys = ["Level", "Skill", "S.A.Lv", "HP", "ATK", "SLevel", "SSkill", "SHP", "SATK"];
        foreach (var k in numKeys)
        {
            if (supportObj[k] is JsonValue nv && int.TryParse(nv.ToString(), out var threshold) && threshold > 0)
            {
                legacy.Filters.Add(new SupportFilterBlock
                {
                    Logic = legacy.Filters.Count == 0 ? "is" : "and",
                    Field = k,
                    Op = "gte",
                    Value = threshold.ToString(),
                });
            }
        }

        return legacy;
    }

    public static string SaveUserPreset(string appRoot, string fileName, TeamPresetDocument doc)
    {
        var safe = SanitizePresetFileName(fileName);
        var userDir = Path.Combine(Path.GetFullPath(appRoot), "data", "auto_combat");
        Directory.CreateDirectory(userDir);
        var fullPath = Path.Combine(userDir, safe);
        var tmp = fullPath + ".tmp";
        File.WriteAllText(tmp, doc.ToJson(indented: true));
        File.Move(tmp, fullPath, overwrite: true);
        return fullPath;
    }

    public static bool DeleteUserPreset(string appRoot, string fullPath)
    {
        var userDir = Path.GetFullPath(Path.Combine(appRoot, "data", "auto_combat"));
        var target = Path.GetFullPath(fullPath);
        if (!target.StartsWith(userDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
            return false;
        File.Delete(target);
        return true;
    }

    public static string NormalizeFallbackMode(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "best_score" or "highest_atk" or "best_partial" or "first" or "fail" => s,
            _ => "highest_atk",
        };
    }

    public static string NormalizeFilterLogic(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "is" or "and" or "or" or "not" => s,
            _ => "and",
        };
    }

    public static string SanitizePresetFileName(string raw)
    {
        var name = Path.GetFileName((raw ?? "").Trim());
        foreach (var ch in Path.GetInvalidFileNameChars())
            name = name.Replace(ch, '_');
        if (string.IsNullOrWhiteSpace(name))
            name = "team_preset";
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            name += ".json";
        return name;
    }
}
