using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haa.Core.Primitives;

namespace Haa.Core.Interface;

public sealed record OptionCompileResult(
    JsonObject PipelineOverride,
    IReadOnlyList<string> ValidationErrors);

/// <summary>
/// Compiles a task's saved OptionValue map against InterfaceDocument into MaaFramework pipeline_override JSON.
/// Preserves inactive branch values in storage while strictly ignoring inactive branches during compilation.
/// </summary>
public static class OptionCompiler
{
    public const string CombatFormationEnabledOptionKey = "haa_formation_enabled";
    public const string CombatFormationPresetOptionKey = "haa_formation_preset";
    public const string CombatSupportEnabledOptionKey = "haa_support_enabled";
    public const string CombatSupportPresetOptionKey = "haa_support_preset";
    public const string CombatPresetOptionKey = "haa_combat_preset";
    public const string CombatScriptEnabledOptionKey = "haa_combat_script_enabled";
    public const string CombatScriptOptionKey = "haa_combat_script";

    public static readonly JsonSerializerOptions PipelineJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ToPipelineJson(JsonObject overrideObj)
        => overrideObj.ToJsonString(PipelineJsonOptions);

    public static OptionCompileResult CompileTaskOverride(
        InterfaceDocument document,
        string taskNameOrEntry,
        IReadOnlyDictionary<string, OptionValue>? savedOptions)
    {
        var merged = new JsonObject();
        var errors = new List<string>();

        var task = FindTaskSpec(document, taskNameOrEntry);
        if (task is null)
            return new OptionCompileResult(merged, errors);

        var capability = document.GetTaskCapabilities(task.Entry);
        var replacedHidden = capability.EffectiveReplacedHiddenOptions;

        var rootValues = ApplyLegacyOptionFallbacks(task, savedOptions);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        foreach (var optName in task.Options)
        {
            CompileOption(document, optName, rootValues, merged, errors, visited, replacedHidden);
        }

        var legacyPresetVal = rootValues.TryGetValue(CombatPresetOptionKey, out var legacyPresetOpt) &&
                              !string.IsNullOrWhiteSpace(legacyPresetOpt.Value)
            ? legacyPresetOpt.Value.Trim()
            : "";

        // 1. Custom Formation (enabled gate + independent formation preset, with legacy fallback).
        if (capability.SupportsFormation && !string.IsNullOrWhiteSpace(capability.FormationTargetNode))
        {
            var hasExplicitEnabled = rootValues.TryGetValue(CombatFormationEnabledOptionKey, out var enabledOpt) &&
                                     !string.IsNullOrWhiteSpace(enabledOpt.Value);
            var isFormationEnabled = !hasExplicitEnabled ||
                                     string.Equals(enabledOpt!.Value!.Trim(), "true", StringComparison.OrdinalIgnoreCase);

            if (isFormationEnabled)
            {
                string? formVal = null;
                if (rootValues.TryGetValue(CombatFormationPresetOptionKey, out var formOpt) &&
                    !string.IsNullOrWhiteSpace(formOpt.Value))
                {
                    formVal = formOpt.Value.Trim();
                }
                else if (!hasExplicitEnabled && !string.IsNullOrEmpty(legacyPresetVal))
                {
                    formVal = legacyPresetVal;
                }

                if (!string.IsNullOrWhiteSpace(formVal))
                    DeepMerge(merged, BuildCustomActionParamOverride(capability.FormationTargetNode, formVal));
            }
        }

        // 2. Support Strategy (enabled gate + independent support preset, with legacy fallback).
        if (capability.SupportsFormation && !string.IsNullOrWhiteSpace(capability.SupportTargetNode))
        {
            var hasExplicitSupportEnabled = rootValues.TryGetValue(CombatSupportEnabledOptionKey, out var supEnabledOpt) &&
                                            !string.IsNullOrWhiteSpace(supEnabledOpt.Value);
            var isSupportEnabled = !hasExplicitSupportEnabled ||
                                   string.Equals(supEnabledOpt!.Value!.Trim(), "true", StringComparison.OrdinalIgnoreCase);

            if (isSupportEnabled)
            {
                string? supVal = null;
                if (rootValues.TryGetValue(CombatSupportPresetOptionKey, out var supOpt) &&
                    !string.IsNullOrWhiteSpace(supOpt.Value))
                {
                    supVal = supOpt.Value.Trim();
                }
                else if (!hasExplicitSupportEnabled &&
                         !rootValues.ContainsKey(CombatSupportPresetOptionKey) &&
                         !string.IsNullOrEmpty(legacyPresetVal))
                {
                    supVal = legacyPresetVal;
                }

                if (!string.IsNullOrWhiteSpace(supVal))
                    DeepMerge(merged, BuildCustomActionParamOverride(capability.SupportTargetNode, supVal));
            }
        }

        // 3. Auto Combat (enabled gate + independent combat script/strategy override, with legacy fallback).
        // ("__official__" -> force game AUTO; "<relativePath>.json" -> Python agent strategy/script).
        if (capability.SupportsCombatScript && !string.IsNullOrWhiteSpace(capability.CombatScriptTargetNode))
        {
            var hasExplicitScriptEnabled = rootValues.TryGetValue(CombatScriptEnabledOptionKey, out var scriptEnabledOpt) &&
                                           !string.IsNullOrWhiteSpace(scriptEnabledOpt.Value);
            var isScriptEnabled = !hasExplicitScriptEnabled ||
                                  string.Equals(scriptEnabledOpt!.Value!.Trim(), "true", StringComparison.OrdinalIgnoreCase);

            if (isScriptEnabled)
            {
                if (rootValues.TryGetValue(CombatScriptOptionKey, out var scriptOpt) &&
                    !string.IsNullOrWhiteSpace(scriptOpt.Value))
                {
                    var scriptVal = scriptOpt.Value.Trim();
                    var paramVal = string.Equals(scriptVal, "__official__", StringComparison.Ordinal) ? "" : scriptVal;
                    DeepMerge(merged, BuildCustomActionParamOverride(capability.CombatScriptTargetNode, paramVal));
                }
                else if (!hasExplicitScriptEnabled && !string.IsNullOrEmpty(legacyPresetVal))
                {
                    DeepMerge(merged, BuildCustomActionParamOverride(capability.CombatScriptTargetNode, legacyPresetVal));
                }
            }
        }

        return new OptionCompileResult(merged, errors);
    }

    private static IReadOnlyDictionary<string, OptionValue> ApplyLegacyOptionFallbacks(
        InterfaceTaskConfig task,
        IReadOnlyDictionary<string, OptionValue>? savedOptions)
    {
        var baseMap = savedOptions ?? new Dictionary<string, OptionValue>(StringComparer.Ordinal);
        Dictionary<string, OptionValue>? augmented = null;

        if (task.Options.Contains("challenge_goal") && !baseMap.ContainsKey("challenge_goal"))
        {
            var hasLegacyPotion = baseMap.TryGetValue("use_AP_potion", out var potionOpt) && potionOpt.Inputs is not null;
            var hasLegacyPlayTimes = baseMap.TryGetValue("play_times", out var timesOpt) && timesOpt.Inputs is not null;
            if (hasLegacyPotion || hasLegacyPlayTimes)
            {
                augmented = new Dictionary<string, OptionValue>(baseMap, StringComparer.Ordinal);
                if (hasLegacyPotion &&
                    potionOpt!.Inputs!.TryGetValue("目标补充体力", out var rawTargetAp) &&
                    int.TryParse((rawTargetAp ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAp) &&
                    parsedAp > 0)
                {
                    augmented["challenge_goal"] = new OptionValue { Value = "consume_ap" };
                    augmented["challenge_goal_ap_value"] = new OptionValue
                    {
                        Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["challenge_goal_value"] = parsedAp.ToString(CultureInfo.InvariantCulture)
                        }
                    };
                }
                else if (hasLegacyPlayTimes &&
                         timesOpt!.Inputs!.TryGetValue("挑战次数", out var rawTimes) &&
                         int.TryParse((rawTimes ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTimes) &&
                         parsedTimes > 0)
                {
                    augmented["challenge_goal"] = new OptionValue { Value = "challenge_count" };
                    augmented["challenge_goal_count_value"] = new OptionValue
                    {
                        Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["challenge_goal_value"] = parsedTimes.ToString(CultureInfo.InvariantCulture)
                        }
                    };
                }
                else if (hasLegacyPotion)
                {
                    augmented["challenge_goal"] = new OptionValue { Value = "consume_ap" };
                    augmented["challenge_goal_ap_value"] = new OptionValue
                    {
                        Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["challenge_goal_value"] = "0"
                        }
                    };
                }
            }
        }

        if (task.Options.Contains("use_DP_potion"))
        {
            var currentMap = augmented ?? baseMap;
            var hasResolvedSwitch = currentMap.TryGetValue("use_DP_potion", out var dpOpt) &&
                                    !string.IsNullOrWhiteSpace(dpOpt.Value);
            if (!hasResolvedSwitch)
            {
                if (TryExtractLegacyPositiveInt(dpOpt, "use_ranpoil", "DP", out var useOil) ||
                    (currentMap.TryGetValue("use_ranpoil", out var rawOilOpt) &&
                     TryExtractLegacyPositiveInt(rawOilOpt, "use_ranpoil", "DP", out useOil)))
                {
                    augmented ??= new Dictionary<string, OptionValue>(baseMap, StringComparer.Ordinal);
                    augmented["use_DP_potion"] = new OptionValue { Value = useOil ? "Yes" : "No" };
                }
            }
        }

        return augmented ?? baseMap;
    }

    private static bool TryExtractLegacyPositiveInt(
        OptionValue? opt,
        string primaryKey,
        string secondaryKey,
        out bool isPositive)
    {
        isPositive = false;
        if (opt is null)
            return false;

        string? raw = null;
        if (opt.Inputs is not null)
        {
            if (!opt.Inputs.TryGetValue(primaryKey, out raw) &&
                !opt.Inputs.TryGetValue(secondaryKey, out raw))
            {
                raw = opt.Inputs.Values.FirstOrDefault();
            }
        }
        else if (!string.IsNullOrWhiteSpace(opt.Value))
        {
            raw = opt.Value;
        }

        if (raw is null || !int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return false;

        isPositive = parsed > 0;
        return true;
    }

    /// <summary>
    /// Returns the ordered list of option names currently active (visible) for a task given saved options.
    /// Useful for WPF Schema form rendering without duplicating branch-traversal logic.
    /// </summary>
    public static IReadOnlyList<string> GetActiveOptionNames(
        InterfaceDocument document,
        string taskNameOrEntry,
        IReadOnlyDictionary<string, OptionValue>? savedOptions)
    {
        var active = new List<string>();
        var task = FindTaskSpec(document, taskNameOrEntry);
        if (task is null)
            return active;

        var replacedHidden = document.GetTaskCapabilities(task.Entry).EffectiveReplacedHiddenOptions;
        var rootValues = savedOptions ?? new Dictionary<string, OptionValue>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        void Walk(string optName, IReadOnlyDictionary<string, OptionValue> scope)
        {
            if (replacedHidden.Contains(optName) || !visited.Add(optName) || !document.Options.TryGetValue(optName, out var opt))
                return;

            active.Add(optName);
            scope.TryGetValue(optName, out var saved);
            var childScope = MergeChildScope(rootValues, saved?.Children);

            if (opt.Type is "select" or "switch")
            {
                var selectedName = ResolveSelectedCaseName(opt, saved);
                var selectedCase = opt.Cases.FirstOrDefault(c => string.Equals(c.Name, selectedName, StringComparison.Ordinal));
                if (selectedCase is not null)
                {
                    foreach (var child in selectedCase.ChildOptions)
                        Walk(child, childScope);
                }
            }
            else if (opt.Type == "checkbox")
            {
                var selected = ResolveSelectedCheckboxCases(opt, saved);
                foreach (var c in opt.Cases)
                {
                    if (selected.Contains(c.Name))
                    {
                        foreach (var child in c.ChildOptions)
                            Walk(child, childScope);
                    }
                }
            }
        }

        foreach (var optName in task.Options)
            Walk(optName, rootValues);

        return active;
    }

    /// <summary>
    /// Reads a "show" option's value from data/state.json by dotted json_path (e.g. "HAA.weekly_missions"),
    /// preferring "HAA" section and falling back to legacy "MAH" section if "HAA" is absent.
    /// </summary>
    public static JsonNode? ReadShowState(string stateFilePath, string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath) || !File.Exists(stateFilePath) || string.IsNullOrWhiteSpace(jsonPath))
            return null;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(stateFilePath));
            if (root is null) return null;

            var hit = TraversePath(root, jsonPath);
            if (hit is not null)
                return hit.DeepClone();

            // Fallback: HAA.* -> MAH.*
            if (jsonPath.StartsWith("HAA.", StringComparison.Ordinal))
            {
                var legacyPath = "MAH." + jsonPath[4..];
                var legacyHit = TraversePath(root, legacyPath);
                if (legacyHit is not null)
                    return legacyHit.DeepClone();
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? ResolveSelectedCaseName(InterfaceOptionConfig opt, OptionValue? saved)
    {
        if (!string.IsNullOrEmpty(saved?.Value) &&
            opt.Cases.Any(c => string.Equals(c.Name, saved.Value, StringComparison.Ordinal)))
        {
            return saved.Value;
        }

        if (!string.IsNullOrEmpty(opt.DefaultCase) &&
            opt.Cases.Any(c => string.Equals(c.Name, opt.DefaultCase, StringComparison.Ordinal)))
        {
            return opt.DefaultCase;
        }

        return opt.Cases.FirstOrDefault()?.Name;
    }

    public static HashSet<string> ResolveSelectedCheckboxCases(InterfaceOptionConfig opt, OptionValue? saved)
    {
        if (saved?.SelectedCases is not null)
            return new HashSet<string>(saved.SelectedCases, StringComparer.Ordinal);
        return new HashSet<string>(opt.DefaultCases, StringComparer.Ordinal);
    }

    private static InterfaceTaskConfig? FindTaskSpec(InterfaceDocument document, string key)
        => document.Tasks.FirstOrDefault(t => string.Equals(t.Entry, key, StringComparison.Ordinal))
           ?? document.Tasks.FirstOrDefault(t => string.Equals(t.Name, key, StringComparison.Ordinal));

    /// <summary>Primary stage-name inputs in custom stage options cannot be left blank at runtime.</summary>
    private static bool IsRequiredInputField(string optName, string fieldName) => (optName, fieldName) switch
    {
        ("custom_stage_dungeon", "自定义关卡") => true,
        ("custom_stage_AP", "关卡名称关键词") => true,
        ("custom_stage_Activity", "兑换物种类") => true,
        _ => false
    };

    public static bool IsInputValueValid(InterfaceInputField field, string? value)
    {
        var raw = value ?? "";
        if (string.IsNullOrEmpty(field.Verify))
            return true;

        // Fields whose schema default is empty string are optional (e.g. "不填写则为当前队伍").
        if (string.IsNullOrEmpty(raw) && string.IsNullOrEmpty(field.Default))
            return true;

        return Regex.IsMatch(raw, field.Verify);
    }

    private static JsonObject BuildCustomActionParamOverride(string targetNode, string paramVal) => new()
    {
        [targetNode] = new JsonObject
        {
            ["action"] = new JsonObject
            {
                ["param"] = new JsonObject
                {
                    ["custom_action_param"] = paramVal
                }
            }
        }
    };

    private static void CompileOption(
        InterfaceDocument document,
        string optName,
        IReadOnlyDictionary<string, OptionValue> scope,
        JsonObject target,
        List<string> errors,
        HashSet<string> visited,
        IReadOnlySet<string> replacedHidden)
    {
        if (replacedHidden.Contains(optName) || !visited.Add(optName) || !document.Options.TryGetValue(optName, out var opt))
            return;

        scope.TryGetValue(optName, out var saved);
        var childScope = MergeChildScope(scope, saved?.Children);

        switch (opt.Type)
        {
            case "select":
            case "switch":
                {
                    var selectedName = ResolveSelectedCaseName(opt, saved);
                    var selectedCase = opt.Cases.FirstOrDefault(c => string.Equals(c.Name, selectedName, StringComparison.Ordinal));
                    if (selectedCase is null)
                        return;

                    if (selectedCase.PipelineOverride is not null)
                        DeepMerge(target, selectedCase.PipelineOverride);

                    foreach (var child in selectedCase.ChildOptions)
                        CompileOption(document, child, childScope, target, errors, visited, replacedHidden);
                    break;
                }
            case "checkbox":
                {
                    var selected = ResolveSelectedCheckboxCases(opt, saved);
                    foreach (var c in opt.Cases)
                    {
                        if (!selected.Contains(c.Name))
                            continue;

                        if (c.PipelineOverride is not null)
                            DeepMerge(target, c.PipelineOverride);

                        foreach (var child in c.ChildOptions)
                            CompileOption(document, child, childScope, target, errors, visited, replacedHidden);
                    }
                    break;
                }
            case "input":
                {
                    var values = new Dictionary<string, (string Raw, string PipelineType)>(StringComparer.Ordinal);
                    foreach (var field in opt.Inputs)
                    {
                        var raw = field.Default;
                        if (saved?.Inputs is not null && saved.Inputs.TryGetValue(field.Name, out var userVal))
                            raw = userVal ?? "";

                        if (string.IsNullOrWhiteSpace(raw) && IsRequiredInputField(optName, field.Name))
                            errors.Add($"{opt.Label} {field.Label} 不能为空");
                        else if (!IsInputValueValid(field, raw))
                            errors.Add($"{opt.Label} {field.Label} 格式不合法：\"{raw}\"");

                        values[field.Name] = (raw, field.PipelineType);
                    }

                    if (opt.PipelineOverride is not null)
                    {
                        var substituted = SubstitutePlaceholders(opt.PipelineOverride, values) as JsonObject;
                        if (substituted is not null)
                            DeepMerge(target, substituted);
                    }
                    break;
                }
            case "show":
                // Display-only option; does not emit pipeline_override.
                break;
        }
    }

    private static IReadOnlyDictionary<string, OptionValue> MergeChildScope(
        IReadOnlyDictionary<string, OptionValue> parentScope,
        Dictionary<string, OptionValue>? children)
    {
        if (children is null || children.Count == 0)
            return parentScope;

        var merged = new Dictionary<string, OptionValue>(parentScope, StringComparer.Ordinal);
        foreach (var (k, v) in children)
            merged[k] = v;
        return merged;
    }

    private static JsonNode? SubstitutePlaceholders(
        JsonNode? node,
        IReadOnlyDictionary<string, (string Raw, string PipelineType)> values)
    {
        if (node is null) return null;

        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (k, v) in obj)
                copy[k] = SubstitutePlaceholders(v, values);
            return copy;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
                copy.Add(SubstitutePlaceholders(item, values));
            return copy;
        }

        if (node is JsonValue val && val.TryGetValue<string>(out var str))
        {
            // Exact single-placeholder match preserves pipeline_type (int / bool / string).
            if (str.Length > 2 && str[0] == '{' && str[^1] == '}' && str.IndexOf('{', 1) < 0)
            {
                var key = str[1..^1];
                if (values.TryGetValue(key, out var entry))
                {
                    return entry.PipelineType switch
                    {
                        "int" when int.TryParse(entry.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv)
                            => JsonValue.Create(iv),
                        "bool" when bool.TryParse(entry.Raw, out var bv)
                            => JsonValue.Create(bv),
                        _ => JsonValue.Create(entry.Raw)
                    };
                }
            }

            // Partial inline replacement within a larger string.
            var replaced = str;
            foreach (var (key, entry) in values)
            {
                var token = "{" + key + "}";
                if (replaced.Contains(token, StringComparison.Ordinal))
                    replaced = replaced.Replace(token, entry.Raw, StringComparison.Ordinal);
            }
            return JsonValue.Create(replaced);
        }

        return node.DeepClone();
    }

    public static void DeepMerge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject patchObj && target[key] is JsonObject targetObj)
            {
                DeepMerge(targetObj, patchObj);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    private static JsonNode? TraversePath(JsonNode root, string dottedPath)
    {
        JsonNode? current = root;
        foreach (var segment in dottedPath.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next))
                current = next;
            else
                return null;
        }
        return current;
    }
}
