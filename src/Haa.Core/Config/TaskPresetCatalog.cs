using Haa.Core.Interface;
using Haa.Core.Primitives;

namespace Haa.Core.Config;

/// <summary>
/// Built-in or interface-derived task template preset shown in the add-task menu
/// and optionally seeded into brand-new profiles without affecting existing configs.
/// </summary>
public sealed record TaskTemplatePreset(
    string Id,
    string Label,
    string DisplayName,
    string Entry,
    bool DefaultCheck,
    IReadOnlyDictionary<string, OptionValue>? DefaultOptions = null)
{
    public TaskEntryConfig CreateTaskEntry(bool? enabledOverride = null, string? deterministicInstanceId = null)
    {
        var options = new Dictionary<string, OptionValue>(StringComparer.Ordinal);
        if (DefaultOptions is not null)
        {
            foreach (var (key, value) in DefaultOptions)
                options[key] = CloneOptionValue(value);
        }

        return new TaskEntryConfig
        {
            InstanceId = string.IsNullOrWhiteSpace(deterministicInstanceId)
                ? TaskEntryConfig.CreateInstanceId()
                : deterministicInstanceId,
            TaskTypeId = Entry,
            Entry = Entry,
            DisplayName = DisplayName,
            Enabled = enabledOverride ?? DefaultCheck,
            Options = options,
            IsTemplateMissing = false
        };
    }

    private static OptionValue CloneOptionValue(OptionValue src) => new()
    {
        Value = src.Value,
        SelectedCases = src.SelectedCases is null ? null : [.. src.SelectedCases],
        Inputs = src.Inputs is null ? null : new Dictionary<string, string>(src.Inputs, StringComparer.Ordinal),
        Children = src.Children is null
            ? null
            : src.Children.ToDictionary(kv => kv.Key, kv => CloneOptionValue(kv.Value), StringComparer.Ordinal)
    };
}

/// <summary>
/// Central catalog of task queue presets combining interface.json tasks with HAA built-in presets
/// (such as "剩余体力" backed by Combat.Entry).
/// </summary>
public static class TaskPresetCatalog
{
    public const string RemainingApPresetId = "preset:combat_remaining_ap";
    public const string RemainingApDisplayName = "剩余体力";
    private const string CombatEntry = "Combat.Entry";

    public static TaskTemplatePreset? TryCreateRemainingApPreset(InterfaceDocument? interfaceDoc)
    {
        if (interfaceDoc is null)
            return null;

        var combatSpec = interfaceDoc.Tasks.FirstOrDefault(t =>
            string.Equals(t.Entry, CombatEntry, StringComparison.Ordinal));
        if (combatSpec is null)
            return null;

        var options = new Dictionary<string, OptionValue>(StringComparer.Ordinal);

        if (interfaceDoc.Options.TryGetValue("choose_stage_AP", out var stageOpt))
        {
            var preferredStage = stageOpt.Cases.FirstOrDefault(c =>
                string.Equals(c.Name, "14章ATK花本", StringComparison.Ordinal))?.Name
                ?? stageOpt.Cases.FirstOrDefault(c =>
                    string.Equals(c.Name, "金币n3", StringComparison.Ordinal))?.Name
                ?? stageOpt.Cases.FirstOrDefault(c =>
                    string.Equals(c.Name, "进入当前作战", StringComparison.Ordinal))?.Name;

            if (!string.IsNullOrWhiteSpace(preferredStage))
                options["choose_stage_AP"] = new OptionValue { Value = preferredStage };
        }

        if (interfaceDoc.Options.TryGetValue("challenge_goal", out var goalOpt) &&
            goalOpt.Cases.Any(c => string.Equals(c.Name, "challenge_count", StringComparison.Ordinal)))
        {
            options["challenge_goal"] = new OptionValue { Value = "challenge_count" };
            if (interfaceDoc.Options.ContainsKey("challenge_goal_count_value"))
            {
                options["challenge_goal_count_value"] = new OptionValue
                {
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["challenge_goal_value"] = "1"
                    }
                };
            }
        }

        return new TaskTemplatePreset(
            Id: RemainingApPresetId,
            Label: RemainingApDisplayName,
            DisplayName: RemainingApDisplayName,
            Entry: combatSpec.Entry,
            DefaultCheck: false,
            DefaultOptions: options);
    }

    public static IReadOnlyList<TaskTemplatePreset> GetTemplates(InterfaceDocument? interfaceDoc)
    {
        if (interfaceDoc is null || interfaceDoc.Tasks.Count == 0)
            return [];

        var remainingAp = TryCreateRemainingApPreset(interfaceDoc);
        var list = new List<TaskTemplatePreset>(interfaceDoc.Tasks.Count + (remainingAp is not null ? 1 : 0));

        foreach (var task in interfaceDoc.Tasks)
        {
            list.Add(new TaskTemplatePreset(
                Id: $"interface:{task.Entry}",
                Label: string.IsNullOrWhiteSpace(task.Label) ? task.Name : task.Label,
                DisplayName: task.Name,
                Entry: task.Entry,
                DefaultCheck: task.DefaultCheck));

            if (remainingAp is not null &&
                string.Equals(task.Entry, CombatEntry, StringComparison.Ordinal))
            {
                list.Add(remainingAp);
            }
        }

        return list;
    }

    /// <summary>
    /// Seeds built-in presets into a brand-new profile (never called during existing config load
    /// or LegacyConfigMigrator migration so existing user configurations remain untouched).
    /// </summary>
    public static void AppendBuiltInPresetsForFreshProfile(HaaProfile profile, InterfaceDocument? interfaceDoc)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var remainingAp = TryCreateRemainingApPreset(interfaceDoc);
        if (remainingAp is null)
            return;

        profile.Tasks ??= [];
        if (profile.Tasks.Any(t =>
                string.Equals(t.EffectiveTaskTypeId, remainingAp.Entry, StringComparison.Ordinal) &&
                string.Equals(t.DisplayName, remainingAp.DisplayName, StringComparison.Ordinal)))
        {
            return;
        }

        var deterministicId = LegacyConfigMigrator.CreateDeterministicInstanceId(profile.Id, remainingAp.Id, 0);
        var entry = remainingAp.CreateTaskEntry(enabledOverride: false, deterministicInstanceId: deterministicId);

        var combatIdx = profile.Tasks.FindIndex(t =>
            string.Equals(t.EffectiveTaskTypeId, remainingAp.Entry, StringComparison.Ordinal));
        if (combatIdx >= 0)
            profile.Tasks.Insert(combatIdx + 1, entry);
        else
            profile.Tasks.Add(entry);
    }
}
