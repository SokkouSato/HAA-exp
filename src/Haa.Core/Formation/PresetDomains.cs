using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haa.Core.Formation;

public enum PresetDomainKind
{
    Formation,
    Support,
    Combat
}

public sealed record PresetImportValidationResult(
    bool IsValid,
    string Error,
    string Summary,
    PresetDomainKind Domain,
    string NormalizedJson);

public static class PresetSchemaValidator
{
    public const int CurrentSchemaVersion = 3;
    public const int MinSupportedSchemaVersion = 1;
    public const int MaxSupportedSchemaVersion = 3;

    internal static string WriteUserPresetFile(
        string appRoot,
        string subdirectory,
        string fileNameOrRelativeSubPath,
        string json)
    {
        var normalized = (fileNameOrRelativeSubPath ?? "").Replace('\\', '/').TrimStart('/');
        var domainPrefix = subdirectory + "/";
        if (normalized.StartsWith(domainPrefix, StringComparison.OrdinalIgnoreCase))
            normalized = normalized[domainPrefix.Length..];

        var subDirPart = Path.GetDirectoryName(normalized)?.Replace('\\', '/').Trim('/') ?? "";
        var safeName = TeamPresetDocument.SanitizePresetFileName(Path.GetFileName(normalized));
        var baseDir = Path.GetFullPath(Path.Combine(Path.GetFullPath(appRoot), "data", "auto_combat", subdirectory));
        var targetDir = string.IsNullOrWhiteSpace(subDirPart)
            ? baseDir
            : Path.GetFullPath(Path.Combine(baseDir, subDirPart));
        if (!targetDir.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
            targetDir = baseDir;

        Directory.CreateDirectory(targetDir);
        var fullPath = Path.Combine(targetDir, safeName);
        var tmp = fullPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, fullPath, overwrite: true);
        return fullPath;
    }

    public static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> ValidTeamKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "LEADER", "2", "3", "4", "5", "6", "SUPPORT", "community"
    };

    private static readonly HashSet<string> ValidFilterFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "character", "ar", "ar_effect", "element", "is_friend",
        "Level", "Skill", "S.A.Lv", "HP", "ATK", "AR_Lv",
        "SLevel", "SSkill", "SHP", "SATK"
    };

    private static readonly HashSet<string> NumericFilterFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Level", "Skill", "S.A.Lv", "HP", "ATK", "AR_Lv",
        "SLevel", "SSkill", "SHP", "SATK"
    };

    private static readonly HashSet<string> ValidFilterOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq", "gte", "gt", "lte", "lt"
    };

    private static readonly HashSet<string> ValidFriendModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "prefer_friend", "only_friend", "any"
    };

    private static readonly HashSet<string> ValidMatchLogics = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR"
    };

    private static readonly HashSet<string> ValidSortModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "atk", "hp", "level", "skill", "sa_lv", "ar_lv",
        "hp_plus_atk", "weighted", "composite", "expression"
    };

    private static readonly HashSet<string> ValidFallbackModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "best_score", "highest_atk", "best_partial", "first", "fail"
    };

    private static readonly HashSet<string> ValidCombatModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "official", "script"
    };

    public static string GetDomainLabelZh(PresetDomainKind domain) => domain switch
    {
        PresetDomainKind.Formation => "自定义编队",
        PresetDomainKind.Support => "助战策略",
        PresetDomainKind.Combat => "自动战斗",
        _ => "未知配置"
    };

    public static string GetDomainTypeId(PresetDomainKind domain) => domain switch
    {
        PresetDomainKind.Formation => FormationPresetDocument.TypeId,
        PresetDomainKind.Support => SupportStrategyDocument.TypeId,
        PresetDomainKind.Combat => CombatStrategyDocument.TypeId,
        _ => ""
    };

    public static string GetDomainSubdirectory(PresetDomainKind domain) => domain switch
    {
        PresetDomainKind.Formation => FormationPresetDocument.Subdirectory,
        PresetDomainKind.Support => SupportStrategyDocument.Subdirectory,
        PresetDomainKind.Combat => CombatStrategyDocument.Subdirectory,
        _ => ""
    };

    public static JsonObject ParseRootObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("配置内容为空");

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"JSON 语法错误：{ex.Message}");
        }

        if (parsed is not JsonObject root)
            throw new FormatException("配置根节点必须是 JSON 对象");

        return root;
    }

    public static (string Name, string Description, int SchemaVersion) ValidateMeta(
        JsonObject root,
        PresetDomainKind expectedDomain,
        string? fallbackName)
    {
        if (root["meta"] is not JsonObject meta)
            throw new FormatException("缺少必填字段 meta（需包含 type、schema_version、name）");

        var expectedType = GetDomainTypeId(expectedDomain);
        if (meta["type"] is not JsonValue typeVal ||
            typeVal.GetValueKind() != JsonValueKind.String ||
            !typeVal.TryGetValue<string>(out var actualType) ||
            string.IsNullOrWhiteSpace(actualType))
        {
            throw new FormatException($"缺少配置类型标识 meta.type（期望 \"{expectedType}\"）");
        }

        actualType = actualType.Trim();
        if (!string.Equals(actualType, expectedType, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException(
                $"配置类型不匹配：当前模块仅支持「{GetDomainLabelZh(expectedDomain)} ({expectedType})」，导入内容类型为「{actualType}」");
        }

        if (meta["schema_version"] is not JsonValue verVal ||
            verVal.GetValueKind() != JsonValueKind.Number ||
            !verVal.TryGetValue<int>(out var version) ||
            version < MinSupportedSchemaVersion ||
            version > MaxSupportedSchemaVersion)
        {
            throw new FormatException(
                $"schema_version 无效或不受支持（需为 {MinSupportedSchemaVersion}~{MaxSupportedSchemaVersion} 的整数）");
        }

        string name = "";
        if (meta["name"] is JsonValue nameVal)
        {
            if (nameVal.GetValueKind() != JsonValueKind.String || !nameVal.TryGetValue<string>(out var parsedName))
                throw new FormatException("meta.name 必须是字符串");
            name = (parsedName ?? "").Trim();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            if (!string.IsNullOrWhiteSpace(fallbackName))
                name = fallbackName.Trim();
            else
                throw new FormatException("缺少必填字段 meta.name（名称不能为空）");
        }

        string description = "";
        if (meta["description"] is JsonNode descNode)
        {
            if (descNode is not JsonValue dv || dv.GetValueKind() != JsonValueKind.String || !dv.TryGetValue<string>(out var parsedDesc))
                throw new FormatException("meta.description 必须是字符串");
            description = parsedDesc ?? "";
        }

        return (name, description, version);
    }

    public static void ValidateAllowedTopLevelKeys(JsonObject root, params string[] allowedKeys)
    {
        var allowed = new HashSet<string>(allowedKeys, StringComparer.Ordinal);
        foreach (var kv in root)
        {
            if (!allowed.Contains(kv.Key))
                throw new FormatException($"包含不支持的顶层字段 \"{kv.Key}\"（仅允许：{string.Join("、", allowedKeys)}）");
        }
    }

    public static void ValidateFormationTeamObject(JsonObject team)
    {
        foreach (var kv in team)
        {
            if (!ValidTeamKeys.Contains(kv.Key))
                throw new FormatException($"team 包含不支持的字段 \"{kv.Key}\"");

            if (string.Equals(kv.Key, "community", StringComparison.OrdinalIgnoreCase))
            {
                if (kv.Value is not JsonValue cv || cv.GetValueKind() != JsonValueKind.String)
                    throw new FormatException("team.community 必须是字符串");
                continue;
            }

            if (kv.Value is not JsonObject slotObj)
                throw new FormatException($"team[\"{kv.Key}\"] 必须是 JSON 对象");

            if (string.Equals(kv.Key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
            {
                if (slotObj["position"] is JsonNode posNode)
                {
                    if (posNode is not JsonValue pv ||
                        pv.GetValueKind() != JsonValueKind.Number ||
                        !pv.TryGetValue<int>(out var pos) ||
                        pos is < 2 or > 6)
                    {
                        throw new FormatException("team.SUPPORT.position 必须是 2~6 的整数");
                    }
                }
                continue;
            }

            if (slotObj["name"] is not JsonValue nv ||
                nv.GetValueKind() != JsonValueKind.String ||
                !nv.TryGetValue<string>(out var charName) ||
                string.IsNullOrWhiteSpace(charName))
            {
                throw new FormatException($"team[\"{kv.Key}\"] 缺少非空角色名 name");
            }

            var hasElement = slotObj["element"] is JsonValue ev &&
                             ev.GetValueKind() == JsonValueKind.String &&
                             !string.IsNullOrWhiteSpace(ev.GetValue<string>());

            if (slotObj["id"] is JsonNode idNode)
            {
                if (idNode is not JsonValue iv ||
                    iv.GetValueKind() != JsonValueKind.Number ||
                    !iv.TryGetValue<int>(out var variantId) ||
                    variantId <= 0)
                {
                    throw new FormatException($"team[\"{kv.Key}\"].id 必须是正整数");
                }
            }
            else if (!hasElement)
            {
                throw new FormatException($"team[\"{kv.Key}\"] 缺少正整数 id 或低星属性 element");
            }

            if (slotObj["AR"] is JsonNode arNode)
            {
                if (arNode is not JsonValue arv || arv.GetValueKind() != JsonValueKind.String)
                    throw new FormatException($"team[\"{kv.Key}\"].AR 必须是字符串");
            }
        }
    }

    public static void ValidateSupportRuleObject(JsonObject rule)
    {
        if (rule["search_level"] is JsonNode slNode)
        {
            if (slNode is not JsonValue slVal)
                throw new FormatException("rule.search_level 必须是 1~12 的整数或预设模式名称");

            if (slVal.GetValueKind() == JsonValueKind.Number)
            {
                if (!slVal.TryGetValue<int>(out var n) || n is < 1 or > 12)
                    throw new FormatException("rule.search_level 数值必须在 1~12 之间");
            }
            else if (slVal.GetValueKind() == JsonValueKind.String)
            {
                var s = (slVal.GetValue<string>() ?? "").Trim();
                if (!SupportRuleConfig.NamedSearchLevels.Contains(s) &&
                    (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 12))
                {
                    throw new FormatException($"rule.search_level 值 \"{s}\" 无效（需为 1~12 或 free/preferred/major/all/custom）");
                }
            }
            else
            {
                throw new FormatException("rule.search_level 必须是 1~12 的整数或预设模式名称");
            }
        }

        if (rule["max_pages_per_tab"] is JsonNode mpNode)
        {
            if (mpNode is not JsonValue mpVal ||
                mpVal.GetValueKind() != JsonValueKind.Number ||
                !mpVal.TryGetValue<int>(out var mp) ||
                mp is < 1 or > 11)
            {
                throw new FormatException("rule.max_pages_per_tab 必须是 1~11 的整数");
            }
        }

        if (rule["friend_mode"] is JsonNode fmNode)
        {
            if (fmNode is not JsonValue fmVal ||
                fmVal.GetValueKind() != JsonValueKind.String ||
                !ValidFriendModes.Contains((fmVal.GetValue<string>() ?? "").Trim()))
            {
                throw new FormatException("rule.friend_mode 无效（仅允许 prefer_friend / only_friend / any）");
            }
        }

        if (rule["match_logic"] is JsonNode mlNode)
        {
            if (mlNode is not JsonValue mlVal ||
                mlVal.GetValueKind() != JsonValueKind.String ||
                !ValidMatchLogics.Contains((mlVal.GetValue<string>() ?? "").Trim()))
            {
                throw new FormatException("rule.match_logic 无效（仅允许 AND / OR）");
            }
        }

        if (rule["search_elements"] is JsonNode seNode)
        {
            if (seNode is not JsonArray seArr)
                throw new FormatException("rule.search_elements 必须是字符串数组");
            foreach (var elem in seArr)
            {
                if (elem is not JsonValue ev || ev.GetValueKind() != JsonValueKind.String || string.IsNullOrWhiteSpace(ev.GetValue<string>()))
                    throw new FormatException("rule.search_elements 仅允许非空属性字符串");
            }
        }

        var useCustomFilter = false;
        if (rule["custom_filter"] is JsonNode cfNode)
        {
            if (cfNode is not JsonValue cfVal || cfVal.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException("rule.custom_filter 必须是布尔值");
            useCustomFilter = cfVal.GetValue<bool>();
        }

        var filterExpr = "";
        if (rule["filter_expression"] is JsonNode feNode)
        {
            if (feNode is not JsonValue feVal || feVal.GetValueKind() != JsonValueKind.String)
                throw new FormatException("rule.filter_expression 必须是字符串");
            filterExpr = (feVal.GetValue<string>() ?? "").Trim();
        }

        if (useCustomFilter)
        {
            var eval = SupportFilterExpressionEvaluator.Evaluate(filterExpr);
            if (!eval.IsValid)
                throw new FormatException($"自定义筛选表达式无效：{eval.Error}");
        }

        if (rule["filters"] is JsonNode filtersNode)
        {
            if (filtersNode is not JsonArray fArr)
                throw new FormatException("rule.filters 必须是数组");

            for (int i = 0; i < fArr.Count; i++)
            {
                if (fArr[i] is not JsonObject fo)
                    throw new FormatException($"rule.filters[{i}] 必须是 JSON 对象");

                if (fo["field"] is not JsonValue fieldVal || fieldVal.GetValueKind() != JsonValueKind.String)
                    throw new FormatException($"rule.filters[{i}].field 必须是字符串");

                var field = (fieldVal.GetValue<string>() ?? "").Trim();
                if (!string.IsNullOrEmpty(field))
                {
                    if (!ValidFilterFields.Contains(field))
                        throw new FormatException($"rule.filters[{i}].field \"{field}\" 不受支持");

                    if (fo["op"] is JsonNode opNode)
                    {
                        if (opNode is not JsonValue opVal ||
                            opVal.GetValueKind() != JsonValueKind.String ||
                            !ValidFilterOps.Contains((opVal.GetValue<string>() ?? "").Trim()))
                        {
                            throw new FormatException($"rule.filters[{i}].op 无效（仅允许 eq/gte/gt/lte/lt）");
                        }
                    }

                    if (NumericFilterFields.Contains(field))
                    {
                        if (fo["value"] is not JsonValue numVal)
                            throw new FormatException($"rule.filters[{i}].value 必须是数字");
                        if (numVal.GetValueKind() == JsonValueKind.Number)
                        {
                            if (!numVal.TryGetValue<double>(out var dv) || !double.IsFinite(dv))
                                throw new FormatException($"rule.filters[{i}].value 必须是有效数字");
                        }
                        else if (numVal.GetValueKind() == JsonValueKind.String)
                        {
                            if (!double.TryParse(numVal.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) || !double.IsFinite(dv))
                                throw new FormatException($"rule.filters[{i}].value 必须是有效数字");
                        }
                        else
                        {
                            throw new FormatException($"rule.filters[{i}].value 必须是数字");
                        }
                    }
                }
            }
        }

        if (rule["sort"] is JsonNode sortNode)
        {
            if (sortNode is not JsonObject sortObj)
                throw new FormatException("rule.sort 必须是 JSON 对象");

            var sortMode = "atk";
            if (sortObj["mode"] is JsonNode smNode)
            {
                if (smNode is not JsonValue smVal ||
                    smVal.GetValueKind() != JsonValueKind.String ||
                    !ValidSortModes.Contains((smVal.GetValue<string>() ?? "").Trim()))
                {
                    throw new FormatException("rule.sort.mode 无效");
                }
                sortMode = (smVal.GetValue<string>() ?? "atk").Trim();
            }

            if (sortObj["descending"] is JsonNode descNode &&
                (descNode is not JsonValue dv || dv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
            {
                throw new FormatException("rule.sort.descending 必须是布尔值");
            }

            if (string.Equals(sortMode, "expression", StringComparison.OrdinalIgnoreCase))
            {
                var expr = sortObj["expression"] is JsonValue ev && ev.GetValueKind() == JsonValueKind.String
                    ? (ev.GetValue<string>() ?? "").Trim()
                    : "";
                var eval = SupportFormulaEvaluator.Evaluate(expr);
                if (!eval.IsValid)
                    throw new FormatException($"自定义排序公式无效：{eval.Error}");
            }
        }

        if (rule["fallback"] is JsonNode fbNode)
        {
            if (fbNode is not JsonValue fbVal ||
                fbVal.GetValueKind() != JsonValueKind.String ||
                !ValidFallbackModes.Contains((fbVal.GetValue<string>() ?? "").Trim()))
            {
                throw new FormatException("rule.fallback 无效（仅允许 best_score/highest_atk/best_partial/first/fail）");
            }
        }
    }

    public static (string Mode, bool AutoSkill, bool Speed4x) ValidateCombatSection(JsonObject root)
    {
        if (root["combat"] is not JsonObject combatObj)
            throw new FormatException("缺少必填字段 combat（需包含 mode）");

        if (combatObj["mode"] is not JsonValue modeVal ||
            modeVal.GetValueKind() != JsonValueKind.String ||
            !modeVal.TryGetValue<string>(out var rawMode) ||
            !ValidCombatModes.Contains((rawMode ?? "").Trim()))
        {
            throw new FormatException("combat.mode 无效（仅允许 \"official\" 或 \"script\"）");
        }

        var mode = rawMode!.Trim().ToLowerInvariant();
        var autoSkill = true;
        if (combatObj["auto_skill"] is JsonNode asNode)
        {
            if (asNode is not JsonValue asVal || asVal.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException("combat.auto_skill 必须是布尔值");
            autoSkill = asVal.GetValue<bool>();
        }

        var speed4x = true;
        if (combatObj["speed_4x"] is JsonNode spNode)
        {
            if (spNode is not JsonValue spVal || spVal.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException("combat.speed_4x 必须是布尔值");
            speed4x = spVal.GetValue<bool>();
        }

        foreach (var kv in combatObj)
        {
            if (kv.Key is not ("mode" or "auto_skill" or "speed_4x"))
                throw new FormatException($"combat 包含不支持的字段 \"{kv.Key}\"");
        }

        var hasFight = root["fight"] is not null && root["fight"]!.GetValueKind() != JsonValueKind.Null;
        if (mode == "script" && !hasFight)
            throw new FormatException("combat.mode 为 \"script\" 时必须提供有效的 fight 战斗脚本");

        if (hasFight)
        {
            var fightRes = FightActionValidator.Validate(root["fight"]!.ToJsonString());
            if (!fightRes.IsValid)
                throw new FormatException($"fight 战斗脚本格式无效：{fightRes.Error}");
        }

        return (mode, autoSkill, speed4x);
    }
}

/// <summary>
/// Standalone JSON configuration domain 1: Custom Formation (characters, AR slots, support position, community).
/// Stored under data/auto_combat/formations/*.json.
/// </summary>
public sealed class FormationPresetDocument
{
    public const string TypeId = "formation";
    public const string Subdirectory = "formations";
    public const string SharePrefix = "HAA-FORMATION-v1:";

    public string Name { get; set; } = "新建编队";
    public string Description { get; set; } = "";
    public int SchemaVersion { get; set; } = PresetSchemaValidator.CurrentSchemaVersion;
    public List<TeamSlotConfig> Slots { get; set; } = TeamPresetDocument.CreateDefaultSlots(4);
    public string Community { get; set; } = "";

    public static FormationPresetDocument CreateDefault(string name = "新建编队") => new()
    {
        Name = name,
        Slots = TeamPresetDocument.CreateDefaultSlots(4),
    };

    public static FormationPresetDocument FromTeamPreset(TeamPresetDocument legacy) => new()
    {
        Name = string.IsNullOrWhiteSpace(legacy.Name) ? "未命名编队" : legacy.Name,
        Description = legacy.Description ?? "",
        SchemaVersion = PresetSchemaValidator.CurrentSchemaVersion,
        Slots = legacy.Slots.Select(s => new TeamSlotConfig
        {
            Position = s.Position,
            IsSupport = s.IsSupport,
            CharacterKey = s.CharacterKey,
            VariantId = s.VariantId,
            LowStarElement = s.LowStarElement,
            ArId = s.ArId,
        }).ToList(),
        Community = legacy.Community ?? "",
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

    public static FormationPresetDocument FromJsonStrict(string json, string? fallbackName = null)
    {
        var root = PresetSchemaValidator.ParseRootObject(json);
        var (name, description, version) = PresetSchemaValidator.ValidateMeta(root, PresetDomainKind.Formation, fallbackName);
        PresetSchemaValidator.ValidateAllowedTopLevelKeys(root, "meta", "team");

        if (root["team"] is not JsonObject team)
            throw new FormatException("缺少必填字段 team（需为 JSON 对象）");

        PresetSchemaValidator.ValidateFormationTeamObject(team);

        var doc = CreateDefault(name);
        doc.Description = description;
        doc.SchemaVersion = version;
        PopulateSlotsFromTeamObject(doc, team);
        return doc;
    }

    public static FormationPresetDocument FromJsonLenient(string json, string? fallbackName = null)
    {
        var root = PresetSchemaValidator.ParseRootObject(json);
        if (root["meta"] is JsonObject meta &&
            meta["type"] is JsonValue tv &&
            tv.GetValueKind() == JsonValueKind.String &&
            string.Equals(tv.GetValue<string>(), TypeId, StringComparison.OrdinalIgnoreCase))
        {
            return FromJsonStrict(json, fallbackName);
        }

        var legacy = TeamPresetDocument.FromJson(json, fallbackName);
        return FromTeamPreset(legacy);
    }

    private static void PopulateSlotsFromTeamObject(FormationPresetDocument doc, JsonObject team)
    {
        foreach (var s in doc.Slots)
        {
            s.IsSupport = false;
            s.CharacterKey = "";
            s.VariantId = 0;
            s.LowStarElement = "";
            s.ArId = "";
        }

        doc.Community = team["community"]?.GetValue<string>()?.Trim() ?? "";

        int seqPos = 1;
        int supportPos = -1;
        foreach (var kv in team)
        {
            if (string.Equals(kv.Key, "community", StringComparison.OrdinalIgnoreCase))
                continue;
            if (kv.Value is not JsonObject obj)
                continue;

            if (string.Equals(kv.Key, "LEADER", StringComparison.OrdinalIgnoreCase))
            {
                TeamPresetDocument.FillSlot(doc.Slots[0], obj);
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
            }
            else if (int.TryParse(kv.Key, out var numPos) && numPos is >= 2 and <= 6)
            {
                seqPos = Math.Max(seqPos + 1, numPos);
                TeamPresetDocument.FillSlot(doc.Slots[numPos - 1], obj);
            }
        }

        if (supportPos < 2)
            supportPos = doc.Slots.Skip(1).FirstOrDefault(s => !s.HasCharacter)?.Position ?? 6;
        doc.Slots[supportPos - 1].IsSupport = true;
        doc.Slots[supportPos - 1].CharacterKey = "";
        doc.Slots[supportPos - 1].VariantId = 0;
        doc.Slots[supportPos - 1].LowStarElement = "";
        doc.Slots[supportPos - 1].ArId = "";
    }

    public string ToJson(bool indented = true)
    {
        var root = new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["type"] = TypeId,
                ["schema_version"] = PresetSchemaValidator.CurrentSchemaVersion,
                ["name"] = string.IsNullOrWhiteSpace(Name) ? "未命名编队" : Name.Trim(),
                ["description"] = Description ?? "",
            },
        };

        var teamObj = new JsonObject();
        foreach (var slot in Slots.OrderBy(s => s.Position))
        {
            if (slot.IsLeader)
            {
                if (slot.HasCharacter)
                    teamObj["LEADER"] = TeamPresetDocument.SerializeCharacterSlot(slot);
                continue;
            }

            if (slot.IsSupport)
            {
                teamObj["SUPPORT"] = new JsonObject
                {
                    ["position"] = Math.Clamp(slot.Position, 2, 6),
                };
                continue;
            }

            if (slot.HasCharacter)
                teamObj[slot.Position.ToString(CultureInfo.InvariantCulture)] = TeamPresetDocument.SerializeCharacterSlot(slot);
        }

        if (!string.IsNullOrWhiteSpace(Community))
            teamObj["community"] = Community.Trim();

        root["team"] = teamObj;
        return root.ToJsonString(indented ? PresetSchemaValidator.PrettyJsonOptions : PresetSchemaValidator.CompactJsonOptions);
    }

    public static string SaveUserPreset(string appRoot, string fileName, FormationPresetDocument doc)
        => PresetSchemaValidator.WriteUserPresetFile(appRoot, Subdirectory, fileName, doc.ToJson(indented: true));
}

/// <summary>
/// Standalone JSON configuration domain 2: Support Strategy (target, filter, sort, search pages).
/// Stored under data/auto_combat/supports/*.json and compatible with Python select_support.py ("team.SUPPORT").
/// </summary>
public sealed class SupportStrategyDocument
{
    public const string TypeId = "support";
    public const string Subdirectory = "supports";
    public const string SharePrefix = "HAA-SUPPORT-v1:";

    public string Name { get; set; } = "新建助战策略";
    public string Description { get; set; } = "";
    public int SchemaVersion { get; set; } = PresetSchemaValidator.CurrentSchemaVersion;
    public SupportRuleConfig SupportRule { get; set; } = new();

    public static SupportStrategyDocument CreateDefault(string name = "新建助战策略") => new()
    {
        Name = name,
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

    public static SupportStrategyDocument FromTeamPreset(TeamPresetDocument legacy) => new()
    {
        Name = string.IsNullOrWhiteSpace(legacy.Name) ? "未命名助战策略" : legacy.Name,
        Description = legacy.Description ?? "",
        SchemaVersion = PresetSchemaValidator.CurrentSchemaVersion,
        SupportRule = (legacy.SupportRule ?? new SupportRuleConfig()).Clone(),
    };

    public static SupportStrategyDocument FromJsonStrict(string json, string? fallbackName = null)
    {
        var root = PresetSchemaValidator.ParseRootObject(json);
        var (name, description, version) = PresetSchemaValidator.ValidateMeta(root, PresetDomainKind.Support, fallbackName);
        PresetSchemaValidator.ValidateAllowedTopLevelKeys(root, "meta", "team");

        if (root["team"] is not JsonObject team || team["SUPPORT"] is not JsonObject supportObj)
            throw new FormatException("缺少必填字段 team.SUPPORT（需包含助战 rule 配置）");

        foreach (var kv in team)
        {
            if (!string.Equals(kv.Key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"助战策略仅允许包含 team.SUPPORT，不允许编队字段 \"{kv.Key}\"");
        }

        if (supportObj["rule"] is not JsonObject ruleObj)
            throw new FormatException("缺少必填字段 team.SUPPORT.rule");

        PresetSchemaValidator.ValidateSupportRuleObject(ruleObj);

        return new SupportStrategyDocument
        {
            Name = name,
            Description = description,
            SchemaVersion = version,
            SupportRule = TeamPresetDocument.ParseSupportRule(supportObj),
        };
    }

    public static SupportStrategyDocument FromJsonLenient(string json, string? fallbackName = null)
    {
        var root = PresetSchemaValidator.ParseRootObject(json);
        if (root["meta"] is JsonObject meta &&
            meta["type"] is JsonValue tv &&
            tv.GetValueKind() == JsonValueKind.String &&
            string.Equals(tv.GetValue<string>(), TypeId, StringComparison.OrdinalIgnoreCase))
        {
            return FromJsonStrict(json, fallbackName);
        }

        var legacy = TeamPresetDocument.FromJson(json, fallbackName);
        return FromTeamPreset(legacy);
    }

    public string ToJson(bool indented = true)
    {
        var root = new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["type"] = TypeId,
                ["schema_version"] = PresetSchemaValidator.CurrentSchemaVersion,
                ["name"] = string.IsNullOrWhiteSpace(Name) ? "未命名助战策略" : Name.Trim(),
                ["description"] = Description ?? "",
            },
            ["team"] = new JsonObject
            {
                ["SUPPORT"] = TeamPresetDocument.SerializeSupportSlot(SupportRule ?? new SupportRuleConfig(), position: 4),
            },
        };

        return root.ToJsonString(indented ? PresetSchemaValidator.PrettyJsonOptions : PresetSchemaValidator.CompactJsonOptions);
    }

    public static string SaveUserPreset(string appRoot, string fileName, SupportStrategyDocument doc)
        => PresetSchemaValidator.WriteUserPresetFile(appRoot, Subdirectory, fileName, doc.ToJson(indented: true));
}

/// <summary>
/// Standalone JSON configuration domain 3: Auto Combat (official auto / auto-skill / 4x speed / movement script).
/// Stored under data/auto_combat/combats/*.json and compatible with Python auto_combat.py ("fight").
/// </summary>
public sealed class CombatStrategyDocument
{
    public const string TypeId = "combat";
    public const string Subdirectory = "combats";
    public const string SharePrefix = "HAA-COMBAT-v1:";

    public string Name { get; set; } = "新建自动战斗";
    public string Description { get; set; } = "";
    public int SchemaVersion { get; set; } = PresetSchemaValidator.CurrentSchemaVersion;

    /// <summary>official | script</summary>
    public string Mode { get; set; } = "official";
    public bool AutoSkill { get; set; } = true;
    public bool Speed4x { get; set; } = true;
    public JsonNode? FightNode { get; set; }

    public static CombatStrategyDocument CreateDefault(string name = "新建自动战斗") => new()
    {
        Name = name,
        Mode = "official",
        AutoSkill = true,
        Speed4x = true,
        FightNode = null,
    };

    public static CombatStrategyDocument FromTeamPreset(TeamPresetDocument legacy) => new()
    {
        Name = string.IsNullOrWhiteSpace(legacy.Name) ? "未命名自动战斗" : legacy.Name,
        Description = legacy.Description ?? "",
        SchemaVersion = PresetSchemaValidator.CurrentSchemaVersion,
        Mode = legacy.FightNode is not null ? "script" : "official",
        AutoSkill = true,
        Speed4x = true,
        FightNode = legacy.FightNode?.DeepClone(),
    };

    public static CombatStrategyDocument FromJsonStrict(string json, string? fallbackName = null)
    {
        var root = PresetSchemaValidator.ParseRootObject(json);
        var (name, description, version) = PresetSchemaValidator.ValidateMeta(root, PresetDomainKind.Combat, fallbackName);
        PresetSchemaValidator.ValidateAllowedTopLevelKeys(root, "meta", "combat", "fight");
        var (mode, autoSkill, speed4x) = PresetSchemaValidator.ValidateCombatSection(root);

        return new CombatStrategyDocument
        {
            Name = name,
            Description = description,
            SchemaVersion = version,
            Mode = mode,
            AutoSkill = autoSkill,
            Speed4x = speed4x,
            FightNode = mode == "script" ? root["fight"]?.DeepClone() : null,
        };
    }

    public static CombatStrategyDocument FromJsonLenient(string json, string? fallbackName = null)
    {
        var root = PresetSchemaValidator.ParseRootObject(json);
        if (root["meta"] is JsonObject meta &&
            meta["type"] is JsonValue tv &&
            tv.GetValueKind() == JsonValueKind.String &&
            string.Equals(tv.GetValue<string>(), TypeId, StringComparison.OrdinalIgnoreCase))
        {
            return FromJsonStrict(json, fallbackName);
        }

        var legacy = TeamPresetDocument.FromJson(json, fallbackName);
        return FromTeamPreset(legacy);
    }

    public string ToJson(bool indented = true)
    {
        var normalizedMode = string.Equals(Mode, "script", StringComparison.OrdinalIgnoreCase) && FightNode is not null
            ? "script"
            : "official";

        var root = new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["type"] = TypeId,
                ["schema_version"] = PresetSchemaValidator.CurrentSchemaVersion,
                ["name"] = string.IsNullOrWhiteSpace(Name) ? "未命名自动战斗" : Name.Trim(),
                ["description"] = Description ?? "",
            },
            ["combat"] = new JsonObject
            {
                ["mode"] = normalizedMode,
                ["auto_skill"] = AutoSkill,
                ["speed_4x"] = Speed4x,
            },
        };

        if (normalizedMode == "script" && FightNode is not null)
            root["fight"] = FightNode.DeepClone();

        return root.ToJsonString(indented ? PresetSchemaValidator.PrettyJsonOptions : PresetSchemaValidator.CompactJsonOptions);
    }

    public static string SaveUserPreset(string appRoot, string fileName, CombatStrategyDocument doc)
        => PresetSchemaValidator.WriteUserPresetFile(appRoot, Subdirectory, fileName, doc.ToJson(indented: true));
}

/// <summary>
/// Strict per-domain share code and JSON import codec for the 3 independent preset domains.
/// Enforces domain type tag, schema version, required fields, value constraints, and size/gzip bomb bounds.
/// </summary>
public static class PresetShareCodec
{
    public const int MaxRawInputChars = TeamShareCodec.MaxRawInputChars;
    public const int MaxCompressedBytes = TeamShareCodec.MaxCompressedBytes;
    public const int MaxDecompressedBytes = TeamShareCodec.MaxDecompressedBytes;

    public static string GetPrefix(PresetDomainKind domain) => domain switch
    {
        PresetDomainKind.Formation => FormationPresetDocument.SharePrefix,
        PresetDomainKind.Support => SupportStrategyDocument.SharePrefix,
        PresetDomainKind.Combat => CombatStrategyDocument.SharePrefix,
        _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };

    public static string EncodeFormation(FormationPresetDocument doc)
        => EncodeWithPrefix(FormationPresetDocument.SharePrefix, doc.ToJson(indented: false));

    public static string EncodeSupport(SupportStrategyDocument doc)
        => EncodeWithPrefix(SupportStrategyDocument.SharePrefix, doc.ToJson(indented: false));

    public static string EncodeCombat(CombatStrategyDocument doc)
        => EncodeWithPrefix(CombatStrategyDocument.SharePrefix, doc.ToJson(indented: false));

    public static FormationPresetDocument DecodeFormation(string rawInput)
    {
        var json = ExtractJsonPayload(PresetDomainKind.Formation, rawInput);
        return FormationPresetDocument.FromJsonStrict(json);
    }

    public static SupportStrategyDocument DecodeSupport(string rawInput)
    {
        var json = ExtractJsonPayload(PresetDomainKind.Support, rawInput);
        return SupportStrategyDocument.FromJsonStrict(json);
    }

    public static CombatStrategyDocument DecodeCombat(string rawInput)
    {
        var json = ExtractJsonPayload(PresetDomainKind.Combat, rawInput);
        return CombatStrategyDocument.FromJsonStrict(json);
    }

    public static PresetImportValidationResult ValidateImport(PresetDomainKind domain, string rawInput)
    {
        try
        {
            switch (domain)
            {
                case PresetDomainKind.Formation:
                    {
                        var doc = DecodeFormation(rawInput);
                        var charCount = doc.Slots.Count(s => s.HasCharacter);
                        var supPos = doc.Slots.FirstOrDefault(s => s.IsSupport)?.Position ?? 4;
                        return new PresetImportValidationResult(
                            true,
                            "",
                            $"「{doc.Name}」 / 角色 {charCount} / 助战位 #{supPos}",
                            domain,
                            doc.ToJson(indented: true));
                    }
                case PresetDomainKind.Support:
                    {
                        var doc = DecodeSupport(rawInput);
                        var condSummary = doc.SupportRule.UseCustomFilterExpression
                            ? "自定义表达式"
                            : $"条件 {doc.SupportRule.Filters.Count}";
                        return new PresetImportValidationResult(
                            true,
                            "",
                            $"「{doc.Name}」 / 检索页数 {doc.SupportRule.SearchLevelCount} / {condSummary}",
                            domain,
                            doc.ToJson(indented: true));
                    }
                case PresetDomainKind.Combat:
                    {
                        var doc = DecodeCombat(rawInput);
                        var modeLabel = string.Equals(doc.Mode, "script", StringComparison.OrdinalIgnoreCase)
                            ? "自定义战斗脚本"
                            : "官方自动作战";
                        return new PresetImportValidationResult(
                            true,
                            "",
                            $"「{doc.Name}」 / {modeLabel}",
                            domain,
                            doc.ToJson(indented: true));
                    }
                default:
                    return new PresetImportValidationResult(false, "未知的配置模块类型", "", domain, "");
            }
        }
        catch (Exception ex)
        {
            return new PresetImportValidationResult(false, ex.Message, "", domain, "");
        }
    }

    private static string EncodeWithPrefix(string prefix, string minifiedJson)
    {
        var utf8 = Encoding.UTF8.GetBytes(minifiedJson);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(utf8, 0, utf8.Length);
        var b64 = Convert.ToBase64String(ms.ToArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return prefix + b64;
    }

    private static string ExtractJsonPayload(PresetDomainKind expectedDomain, string rawInput)
    {
        var trimmed = (rawInput ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new FormatException("导入内容为空");

        if (trimmed.Length > MaxRawInputChars)
            throw new FormatException($"导入内容超出长度限制（最大 {MaxRawInputChars} 字符）");

        if (trimmed.StartsWith("{", StringComparison.Ordinal))
            return trimmed;

        var expectedPrefix = GetPrefix(expectedDomain);
        if (!trimmed.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // Give a specific Chinese hint when user pasted a share code from another domain
            if (trimmed.StartsWith(FormationPresetDocument.SharePrefix, StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"分享码类型不匹配：这是「自定义编队」分享码，当前仅支持导入「{PresetSchemaValidator.GetDomainLabelZh(expectedDomain)}」");
            if (trimmed.StartsWith(SupportStrategyDocument.SharePrefix, StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"分享码类型不匹配：这是「助战策略」分享码，当前仅支持导入「{PresetSchemaValidator.GetDomainLabelZh(expectedDomain)}」");
            if (trimmed.StartsWith(CombatStrategyDocument.SharePrefix, StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"分享码类型不匹配：这是「自动战斗」分享码，当前仅支持导入「{PresetSchemaValidator.GetDomainLabelZh(expectedDomain)}」");
            if (trimmed.StartsWith(TeamShareCodec.Prefix, StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"旧版混合分享码已停用直接导入，请使用新版 {expectedPrefix} 或标准 JSON");

            throw new FormatException($"无法识别的分享码格式（应以 {expectedPrefix} 或 JSON 对象开头）");
        }

        var payload = trimmed[expectedPrefix.Length..].Trim()
            .Replace('-', '+')
            .Replace('_', '/');
        var mod = payload.Length % 4;
        if (mod == 2) payload += "==";
        else if (mod == 3) payload += "=";
        else if (mod == 1) throw new FormatException("分享码长度损坏");

        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            throw new FormatException("分享码 Base64 解码失败，请确认已完整复制");
        }

        if (compressed.Length > MaxCompressedBytes)
            throw new FormatException($"分享码压缩数据超出大小限制（最大 {MaxCompressedBytes} 字节）");

        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = gz.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (dst.Length + read > MaxDecompressedBytes)
                throw new FormatException($"分享码解压后超出大小限制（最大 {MaxDecompressedBytes} 字节）");
            dst.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(dst.GetBuffer(), 0, (int)dst.Length);
    }
}
