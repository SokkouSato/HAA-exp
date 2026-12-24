using System.Text.Json;
using Haa.Core.Formation;

namespace Haa.Core.Interface;

public sealed record LegacyPresetMigrationResult(
    int MigratedFormationCount,
    int MigratedSupportCount,
    int MigratedCombatCount,
    IReadOnlyDictionary<string, string> FormationMap,
    IReadOnlyDictionary<string, string> SupportMap,
    IReadOnlyDictionary<string, string> CombatMap);

/// <summary>
/// Scans built-in (assets/data/auto_combat) and user (data/auto_combat) presets as read-only summaries,
/// supporting the 3 decoupled domains (formations / supports / combats) and legacy coupled files.
/// </summary>
public static class PresetRepository
{
    public static IReadOnlyList<PresetSummary> ListPresets(string appRoot)
    {
        var results = new Dictionary<string, PresetSummary>(StringComparer.OrdinalIgnoreCase);
        var builtInRoot = Path.Combine(appRoot, "assets", "data", "auto_combat");
        var userRoot = Path.Combine(appRoot, "data", "auto_combat");

        ScanDirectory(builtInRoot, isUserCustom: false, domainFilter: null, results);
        ScanDirectory(userRoot, isUserCustom: true, domainFilter: null, results);

        return results.Values
            .OrderBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<PresetSummary> ListPresetsByDomain(string appRoot, PresetDomainKind domain)
    {
        var results = new Dictionary<string, PresetSummary>(StringComparer.OrdinalIgnoreCase);
        var builtInRoot = Path.Combine(appRoot, "assets", "data", "auto_combat");
        var userRoot = Path.Combine(appRoot, "data", "auto_combat");

        ScanDirectory(builtInRoot, isUserCustom: false, domainFilter: domain, results);
        ScanDirectory(userRoot, isUserCustom: true, domainFilter: domain, results);

        // Deduplicate: if a legacy file "<rel>" has already been migrated to "<domainDir>/<rel>", hide the legacy duplicate.
        var domainPrefix = PresetSchemaValidator.GetDomainSubdirectory(domain) + "/";
        var migratedLegacyRels = results.Keys
            .Where(k => k.StartsWith(domainPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k[domainPrefix.Length..])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return results.Values
            .Where(p => p.RelativePath.StartsWith(domainPrefix, StringComparison.OrdinalIgnoreCase) ||
                        !migratedLegacyRels.Contains(p.RelativePath))
            .OrderBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Non-destructively migrates legacy coupled JSON files directly under data/auto_combat/
    /// (outside formations/, supports/, combats/) into the 3 independent domain folders.
    /// Idempotent: never overwrites existing domain files and never deletes legacy originals.
    /// </summary>
    public static LegacyPresetMigrationResult MigrateLegacyPresets(string appRoot)
    {
        var formationMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var supportMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var combatMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int migratedFormation = 0;
        int migratedSupport = 0;
        int migratedCombat = 0;

        var userRoot = Path.Combine(Path.GetFullPath(appRoot), "data", "auto_combat");
        if (!Directory.Exists(userRoot))
            return new LegacyPresetMigrationResult(0, 0, 0, formationMap, supportMap, combatMap);

        foreach (var file in Directory.EnumerateFiles(userRoot, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(userRoot, file).Replace('\\', '/');
            if (IsInDomainSubfolder(rel))
                continue;

            try
            {
                var raw = File.ReadAllText(file);
                using var jdoc = JsonDocument.Parse(raw);
                var root = jdoc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                // Skip files already tagged with an explicit decoupled domain meta.type
                var explicitType = TryReadMetaType(root);
                if (!string.IsNullOrWhiteSpace(explicitType))
                    continue;

                var stem = Path.GetFileNameWithoutExtension(file);
                var parsed = TeamPresetDocument.FromJson(raw, stem);
                var hasFormation = parsed.Slots.Any(s => s.HasCharacter) || !string.IsNullOrWhiteSpace(parsed.Community);
                var hasSupport = root.TryGetProperty("team", out var teamEl) &&
                                 teamEl.ValueKind == JsonValueKind.Object &&
                                 teamEl.TryGetProperty("SUPPORT", out var supEl) &&
                                 supEl.ValueKind == JsonValueKind.Object;
                var hasFight = parsed.FightNode is not null;

                if (hasFormation)
                {
                    var targetRel = $"{FormationPresetDocument.Subdirectory}/{rel}";
                    var targetFull = Path.Combine(userRoot, targetRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(targetFull))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetFull)!);
                        var tmp = targetFull + ".tmp";
                        File.WriteAllText(tmp, FormationPresetDocument.FromTeamPreset(parsed).ToJson(indented: true));
                        File.Move(tmp, targetFull, overwrite: true);
                        migratedFormation++;
                    }
                    formationMap[rel] = targetRel;
                }

                if (hasSupport)
                {
                    var targetRel = $"{SupportStrategyDocument.Subdirectory}/{rel}";
                    var targetFull = Path.Combine(userRoot, targetRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(targetFull))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetFull)!);
                        var tmp = targetFull + ".tmp";
                        File.WriteAllText(tmp, SupportStrategyDocument.FromTeamPreset(parsed).ToJson(indented: true));
                        File.Move(tmp, targetFull, overwrite: true);
                        migratedSupport++;
                    }
                    supportMap[rel] = targetRel;
                }

                if (hasFight)
                {
                    var targetRel = $"{CombatStrategyDocument.Subdirectory}/{rel}";
                    var targetFull = Path.Combine(userRoot, targetRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(targetFull))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetFull)!);
                        var tmp = targetFull + ".tmp";
                        File.WriteAllText(tmp, CombatStrategyDocument.FromTeamPreset(parsed).ToJson(indented: true));
                        File.Move(tmp, targetFull, overwrite: true);
                        migratedCombat++;
                    }
                    combatMap[rel] = targetRel;
                }
            }
            catch
            {
                // Ignore malformed legacy files without blocking startup
            }
        }

        return new LegacyPresetMigrationResult(
            migratedFormation,
            migratedSupport,
            migratedCombat,
            formationMap,
            supportMap,
            combatMap);
    }

    private static bool IsInDomainSubfolder(string relativePath)
        => relativePath.StartsWith(FormationPresetDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase)
           || relativePath.StartsWith(SupportStrategyDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase)
           || relativePath.StartsWith(CombatStrategyDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase);

    private static string? TryReadMetaType(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("meta", out var meta) &&
            meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("type", out var typeProp) &&
            typeProp.ValueKind == JsonValueKind.String)
        {
            return typeProp.GetString()?.Trim();
        }
        return null;
    }

    private static void ScanDirectory(
        string rootDir,
        bool isUserCustom,
        PresetDomainKind? domainFilter,
        Dictionary<string, PresetSummary> target)
    {
        if (!Directory.Exists(rootDir))
            return;

        foreach (var file in Directory.EnumerateFiles(rootDir, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            var category = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            var fileName = Path.GetFileName(file);
            var info = SummarizePreset(file, rel);

            if (domainFilter.HasValue && !MatchesDomain(domainFilter.Value, rel, info))
                continue;

            target[rel] = new PresetSummary(
                Id: rel,
                RelativePath: rel,
                FileName: fileName,
                Category: string.IsNullOrEmpty(category) ? "根目录" : category,
                FullPath: file,
                IsUserCustom: isUserCustom,
                CharacterCount: info.Chars,
                ActionStepCount: info.Steps,
                SummaryText: info.Summary,
                PreviewJson: info.Preview,
                Description: info.Description,
                Name: info.Name);
        }
    }

    private static bool MatchesDomain(PresetDomainKind domain, string relPath, PresetFileInfo info)
    {
        if (!string.IsNullOrWhiteSpace(info.ExplicitType))
        {
            return domain switch
            {
                PresetDomainKind.Formation => string.Equals(info.ExplicitType, FormationPresetDocument.TypeId, StringComparison.OrdinalIgnoreCase),
                PresetDomainKind.Support => string.Equals(info.ExplicitType, SupportStrategyDocument.TypeId, StringComparison.OrdinalIgnoreCase),
                PresetDomainKind.Combat => string.Equals(info.ExplicitType, CombatStrategyDocument.TypeId, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        if (relPath.StartsWith(FormationPresetDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase))
            return domain == PresetDomainKind.Formation;
        if (relPath.StartsWith(SupportStrategyDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase))
            return domain == PresetDomainKind.Support;
        if (relPath.StartsWith(CombatStrategyDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase))
            return domain == PresetDomainKind.Combat;

        // Legacy coupled file outside domain subdirectories: surface in each relevant domain
        return domain switch
        {
            PresetDomainKind.Formation => info.HasFormationData,
            PresetDomainKind.Support => info.HasSupportData,
            PresetDomainKind.Combat => info.HasCombatData,
            _ => false
        };
    }

    private sealed record PresetFileInfo(
        int Chars,
        int Steps,
        string Summary,
        string Preview,
        string? ExplicitType,
        bool HasFormationData,
        bool HasSupportData,
        bool HasCombatData,
        string Description,
        string Name);

    private static PresetFileInfo SummarizePreset(string path, string relPath)
    {
        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            int charCount = 0;
            int stepCount = 0;
            bool hasFormationData = false;
            bool hasSupportData = false;
            bool hasCombatData = false;
            string? explicitType = TryReadMetaType(root);

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("team", out var team))
                {
                    if (team.ValueKind == JsonValueKind.Array)
                    {
                        charCount = team.GetArrayLength();
                        hasFormationData = charCount > 0;
                    }
                    else if (team.ValueKind == JsonValueKind.Object)
                    {
                        int ownChars = 0;
                        foreach (var p in team.EnumerateObject())
                        {
                            if (string.Equals(p.Name, "community", StringComparison.OrdinalIgnoreCase))
                            {
                                if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
                                    hasFormationData = true;
                                continue;
                            }
                            if (string.Equals(p.Name, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                            {
                                hasSupportData = true;
                                continue;
                            }
                            ownChars++;
                        }
                        charCount = ownChars;
                        if (ownChars > 0)
                            hasFormationData = true;
                    }
                }
                else if (root.TryGetProperty("formation", out var form) && form.ValueKind == JsonValueKind.Array)
                {
                    charCount = form.GetArrayLength();
                    hasFormationData = charCount > 0;
                }

                if (root.TryGetProperty("fight", out var fight) && fight.ValueKind == JsonValueKind.Object &&
                    fight.TryGetProperty("action", out var fightActs) && fightActs.ValueKind == JsonValueKind.Object)
                {
                    stepCount = fightActs.EnumerateObject().Count();
                    if (stepCount > 0)
                        hasCombatData = true;
                }
                else if (root.TryGetProperty("actions", out var acts) && acts.ValueKind == JsonValueKind.Array)
                {
                    stepCount = acts.GetArrayLength();
                    if (stepCount > 0) hasCombatData = true;
                }
                else if (root.TryGetProperty("combat_list", out var cl) && cl.ValueKind == JsonValueKind.Array)
                {
                    stepCount = cl.GetArrayLength();
                    if (stepCount > 0) hasCombatData = true;
                }
                else if (root.TryGetProperty("combat", out var cmb) && cmb.ValueKind == JsonValueKind.Object)
                {
                    hasCombatData = true;
                }
                else if (root.TryGetProperty("steps", out var st) && st.ValueKind == JsonValueKind.Array)
                {
                    stepCount = st.GetArrayLength();
                    if (stepCount > 0) hasCombatData = true;
                }
            }

            var preview = raw.Length > 4000 ? raw[..4000] + "\n..." : raw;
            var metaObj = root.ValueKind == JsonValueKind.Object &&
                          root.TryGetProperty("meta", out var meta) &&
                          meta.ValueKind == JsonValueKind.Object
                ? meta
                : (JsonElement?)null;
            var metaName = metaObj is { } m1 && m1.TryGetProperty("name", out var mn) && mn.ValueKind == JsonValueKind.String
                ? mn.GetString()
                : null;
            var metaDescription = metaObj is { } m2 && m2.TryGetProperty("description", out var md) && md.ValueKind == JsonValueKind.String
                ? (md.GetString() ?? "").Trim()
                : "";

            string summary;
            if (string.Equals(explicitType, SupportStrategyDocument.TypeId, StringComparison.OrdinalIgnoreCase) ||
                relPath.StartsWith(SupportStrategyDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase))
            {
                summary = !string.IsNullOrWhiteSpace(metaName) ? metaName : "助战策略";
            }
            else if (string.Equals(explicitType, CombatStrategyDocument.TypeId, StringComparison.OrdinalIgnoreCase) ||
                     relPath.StartsWith(CombatStrategyDocument.Subdirectory + "/", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = stepCount > 0 ? $"动作 {stepCount}" : "官方自动";
                summary = !string.IsNullOrWhiteSpace(metaName) ? $"{metaName} / {suffix}" : suffix;
            }
            else
            {
                summary = !string.IsNullOrWhiteSpace(metaName)
                    ? $"{metaName} / 角色 {charCount}"
                    : charCount > 0
                        ? $"角色 {charCount}" + (stepCount > 0 ? $" / 动作 {stepCount}" : "")
                        : $"步骤 {stepCount}";
            }

            return new PresetFileInfo(
                charCount,
                stepCount,
                summary,
                preview,
                explicitType,
                hasFormationData,
                hasSupportData,
                hasCombatData,
                metaDescription,
                (metaName ?? "").Trim());
        }
        catch (Exception ex)
        {
            return new PresetFileInfo(0, 0, $"解析失败: {ex.Message}", "", null, false, false, false, "", "");
        }
    }
}
