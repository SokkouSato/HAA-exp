using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haa.Core.Config;

namespace Haa.Core.Update;

/// <summary>
/// Supports both GitHub Releases API (default: SokkouSato/HAA) and custom JSON manifests,
/// staging both Software updates and transactional Resource updates via HAA.Updater.exe.
/// </summary>
public sealed class UpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions StrictJsonDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };

    private static readonly Regex ResourceAssetVersionRegex = new(
        @"resource[-_]?v?(\d+(?:\.\d+){1,3}(?:[-+][A-Za-z0-9.\-]+)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _rootDirectory;
    private readonly string _currentVersion;
    private readonly HttpClient? _injectedHttp;
    private readonly PendingUpdateStore _pendingStore;
    private readonly ResourceRollbackStore _rollbackStore;
    private readonly Func<string, UpdaterCapabilities>? _updaterCapabilityProbe;

    public PendingUpdateStore PendingStore => _pendingStore;
    public ResourceRollbackStore RollbackStore => _rollbackStore;
    public PendingUpdateRecord? Pending => _pendingStore.Read();

    public UpdateService(
        string rootDirectory,
        string currentVersion,
        HttpClient? httpClient = null,
        Func<string, UpdaterCapabilities>? updaterCapabilityProbe = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _currentVersion = currentVersion;
        _injectedHttp = httpClient;
        _pendingStore = new PendingUpdateStore(_rootDirectory);
        _rollbackStore = new ResourceRollbackStore(_rootDirectory);
        _updaterCapabilityProbe = updaterCapabilityProbe;
    }

    private readonly record struct UpdaterBinaryFingerprint(long Length, long LastWriteTimeUtcTicks);
    private sealed record CachedUpdaterCapabilities(UpdaterBinaryFingerprint Fingerprint, UpdaterCapabilities Capabilities);

    private static readonly ConcurrentDictionary<string, CachedUpdaterCapabilities> UpdaterCapabilityCache = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static Func<string, int, CancellationToken, Task<(UpdaterCapabilities Capabilities, bool ShouldCache)>>? ProbeProcessRunnerAsyncForTests;
    internal static Action? OnInterfaceJsonParsedForTests;
    internal static Action<int>? OnSha256ComputationThreadForTests;
    internal static Action<int>? OnValidatePackageThreadForTests;
    internal static Action? OnPostDownloadDiskReReadForTests;

    internal static void ClearUpdaterCapabilityCache() => UpdaterCapabilityCache.Clear();

    public UpdaterCapabilities GetUpdaterCapabilities()
    {
        var updaterExe = Path.Combine(_rootDirectory, "updater", "HAA.Updater.exe");
        if (_updaterCapabilityProbe is not null)
            return _updaterCapabilityProbe(updaterExe);
        return ProbeUpdaterCapabilities(updaterExe);
    }

    public Task<UpdaterCapabilities> GetUpdaterCapabilitiesAsync(CancellationToken ct = default, int timeoutMs = 3000)
    {
        var updaterExe = Path.Combine(_rootDirectory, "updater", "HAA.Updater.exe");
        if (_updaterCapabilityProbe is not null)
        {
            var probe = _updaterCapabilityProbe;
            return Task.Run(() => probe(updaterExe), ct);
        }
        return ProbeUpdaterCapabilitiesAsync(updaterExe, timeoutMs, ct);
    }

    public bool SupportsTransactionalResourceUpdater() =>
        GetUpdaterCapabilities().SupportsTransactionalResource;

    private static bool TryValidateAndLookupCapabilityCache(
        string updaterExePath,
        out string fullPath,
        out UpdaterBinaryFingerprint fingerprint,
        out UpdaterCapabilities? cachedCapabilities)
    {
        fullPath = "";
        fingerprint = default;
        cachedCapabilities = null;

        if (string.IsNullOrWhiteSpace(updaterExePath))
            return false;

        fullPath = Path.GetFullPath(updaterExePath);
        if (!File.Exists(fullPath))
        {
            UpdaterCapabilityCache.TryRemove(fullPath, out _);
            return false;
        }

        EnsureNoReparsePoints(fullPath);
        var updaterDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(updaterDir) && Directory.Exists(updaterDir))
            EnsureNoReparsePoints(updaterDir);

        var info = new FileInfo(fullPath);
        fingerprint = new UpdaterBinaryFingerprint(info.Length, info.LastWriteTimeUtc.Ticks);
        if (UpdaterCapabilityCache.TryGetValue(fullPath, out var cached) && cached.Fingerprint == fingerprint)
            cachedCapabilities = cached.Capabilities;

        return true;
    }

    public static UpdaterCapabilities ProbeUpdaterCapabilities(string updaterExePath, int timeoutMs = 3000)
    {
        try
        {
            if (!TryValidateAndLookupCapabilityCache(updaterExePath, out var fullPath, out var fingerprint, out var cached))
                return UpdaterCapabilities.Unavailable;

            if (cached is not null)
                return cached;

            var runner = ProbeProcessRunnerAsyncForTests;
            if (runner is not null)
            {
                var (caps, shouldCache) = runner(fullPath, Math.Max(50, timeoutMs), CancellationToken.None).GetAwaiter().GetResult();
                if (shouldCache)
                    UpdaterCapabilityCache[fullPath] = new CachedUpdaterCapabilities(fingerprint, caps);
                return caps;
            }

            var updaterDir = Path.GetDirectoryName(fullPath);
            var psi = new ProcessStartInfo
            {
                FileName = fullPath,
                WorkingDirectory = updaterDir ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add("--capabilities");

            using var proc = Process.Start(psi);
            if (proc is null)
                return UpdaterCapabilities.Unavailable;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var effectiveTimeoutMs = Math.Max(50, timeoutMs);
            if (!proc.WaitForExit(effectiveTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return UpdaterCapabilities.Unavailable;
            }

            UpdaterCapabilities result;
            if (proc.ExitCode != 0)
            {
                result = UpdaterCapabilities.Unavailable;
            }
            else
            {
                var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
                _ = stderrTask.GetAwaiter().GetResult();
                result = ParseUpdaterCapabilitiesJson(stdout);
            }

            UpdaterCapabilityCache[fullPath] = new CachedUpdaterCapabilities(fingerprint, result);
            return result;
        }
        catch
        {
            return UpdaterCapabilities.Unavailable;
        }
    }

    public static Task<UpdaterCapabilities> ProbeUpdaterCapabilitiesAsync(
        string updaterExePath,
        int timeoutMs = 3000,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!TryValidateAndLookupCapabilityCache(updaterExePath, out var fullPath, out var fingerprint, out var cached))
                    return UpdaterCapabilities.Unavailable;

                if (cached is not null)
                    return cached;

                var effectiveTimeoutMs = Math.Max(50, timeoutMs);
                var runner = ProbeProcessRunnerAsyncForTests;
                if (runner is not null)
                {
                    var (caps, shouldCache) = await runner(fullPath, effectiveTimeoutMs, ct).ConfigureAwait(false);
                    if (shouldCache)
                        UpdaterCapabilityCache[fullPath] = new CachedUpdaterCapabilities(fingerprint, caps);
                    return caps;
                }

                var updaterDir = Path.GetDirectoryName(fullPath);
                var psi = new ProcessStartInfo
                {
                    FileName = fullPath,
                    WorkingDirectory = updaterDir ?? Environment.CurrentDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                };
                psi.ArgumentList.Add("--capabilities");

                using var proc = Process.Start(psi);
                if (proc is null)
                    return UpdaterCapabilities.Unavailable;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(effectiveTimeoutMs);

                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    if (ct.IsCancellationRequested)
                        throw;
                    return UpdaterCapabilities.Unavailable;
                }

                UpdaterCapabilities result;
                if (proc.ExitCode != 0)
                {
                    result = UpdaterCapabilities.Unavailable;
                }
                else
                {
                    var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                    _ = await stderrTask.ConfigureAwait(false);
                    result = ParseUpdaterCapabilitiesJson(stdout);
                }

                UpdaterCapabilityCache[fullPath] = new CachedUpdaterCapabilities(fingerprint, result);
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return UpdaterCapabilities.Unavailable;
            }
        }, ct);
    }

    public static UpdaterCapabilities ParseUpdaterCapabilitiesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return UpdaterCapabilities.Unavailable;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return UpdaterCapabilities.Unavailable;

            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString() ?? ""
                : "";
            var types = new List<string>();
            if (root.TryGetProperty("packageTypes", out var typesEl) && typesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in typesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString()?.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(val))
                            types.Add(val);
                    }
                }
            }

            var transactional = root.TryGetProperty("transactionalResource", out var trEl) &&
                                trEl.ValueKind == JsonValueKind.True;
            var supportsResource = transactional &&
                                   root.TryGetProperty("managedAssetSnapshot", out var snapshot) && snapshot.ValueKind == JsonValueKind.True &&
                                   root.TryGetProperty("firstBootRollback", out var rollback) && rollback.ValueKind == JsonValueKind.True &&
                                   types.Any(t => string.Equals(t, "resource", StringComparison.OrdinalIgnoreCase));

            return new UpdaterCapabilities(true, version, types, supportsResource);
        }
        catch
        {
            return UpdaterCapabilities.Unavailable;
        }
    }

    public static int CompareVersions(string left, string right)
    {
        var (lv, lPre) = ParseSemVer(left);
        var (rv, rPre) = ParseSemVer(right);
        var coreCmp = lv.CompareTo(rv);
        if (coreCmp != 0)
            return coreCmp;

        // Release without prerelease suffix > any prerelease with the same numeric core (e.g. 2.1.0 > 2.1.0-beta.1 > 2.1.0-canary.1)
        if (string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre))
            return 0;
        if (string.IsNullOrEmpty(lPre))
            return 1;
        if (string.IsNullOrEmpty(rPre))
            return -1;

        var lParts = lPre.Split('.', '-', '_');
        var rParts = rPre.Split('.', '-', '_');
        var len = Math.Max(lParts.Length, rParts.Length);
        for (int i = 0; i < len; i++)
        {
            if (i >= lParts.Length) return -1;
            if (i >= rParts.Length) return 1;

            var lp = lParts[i];
            var rp = rParts[i];
            var lIsNum = int.TryParse(lp, out var lNum);
            var rIsNum = int.TryParse(rp, out var rNum);
            if (lIsNum && rIsNum)
            {
                var nCmp = lNum.CompareTo(rNum);
                if (nCmp != 0) return nCmp;
                continue;
            }

            if (i == 0)
            {
                var lRank = PrereleaseStageRank(lp);
                var rRank = PrereleaseStageRank(rp);
                if (lRank != rRank)
                    return lRank.CompareTo(rRank);
            }

            var sCmp = string.Compare(lp, rp, StringComparison.OrdinalIgnoreCase);
            if (sCmp != 0) return sCmp;
        }
        return 0;
    }

    private static int PrereleaseStageRank(string token) =>
        token.Trim().ToLowerInvariant() switch
        {
            "canary" or "nightly" or "dev" => 1,
            "alpha" or "preview" => 2,
            "beta" => 3,
            "rc" => 4,
            _ => 5,
        };

    private static (Version Core, string Prerelease) ParseSemVer(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (new Version(0, 0, 0, 0), "");

        var clean = value.Trim();
        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0)
            clean = clean[..plusIdx];

        var m = Regex.Match(clean, @"(\d+(?:\.\d+){1,3})(?:[-_.]?([A-Za-z][A-Za-z0-9.\-_]*))?");
        if (m.Success && Version.TryParse(m.Groups[1].Value, out var parsed))
        {
            var ver = new Version(
                Math.Max(0, parsed.Major),
                Math.Max(0, parsed.Minor),
                Math.Max(0, parsed.Build),
                Math.Max(0, parsed.Revision));
            var pre = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "";
            return (ver, pre);
        }

        return (new Version(0, 0, 0, 0), "");
    }

    public static Version ParseVersion(string? value) => ParseSemVer(value).Core;

    public static string NormalizeChannel(string? channel)
    {
        var c = (channel ?? "").Trim().ToLowerInvariant();
        return c switch
        {
            "canary" => "canary",
            "beta" => "beta",
            _ => "stable",
        };
    }

    public static string InferChannelFromTag(string? tagOrVersion, bool isPrerelease)
    {
        var t = (tagOrVersion ?? "").Trim().ToLowerInvariant();
        if (t.Contains("canary", StringComparison.Ordinal) || t.Contains("nightly", StringComparison.Ordinal))
            return "canary";
        if (isPrerelease || t.Contains("beta", StringComparison.Ordinal) || t.Contains("alpha", StringComparison.Ordinal) || t.Contains("-rc", StringComparison.Ordinal))
            return "beta";
        return "stable";
    }

    public static bool IsChannelCompatible(string requestedChannel, string releaseChannel)
    {
        var req = NormalizeChannel(requestedChannel);
        var rel = NormalizeChannel(releaseChannel);
        return req switch
        {
            "canary" => true, // Canary accepts canary, beta, and stable (whichever has highest version)
            "beta" => rel is "beta" or "stable",
            _ => rel == "stable",
        };
    }

    private HttpClient CreateHttpClient(string? httpProxy, out bool shouldDispose)
    {
        if (_injectedHttp is not null)
        {
            shouldDispose = false;
            return _injectedHttp;
        }

        shouldDispose = true;
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        var proxyText = (httpProxy ?? "").Trim();
        if (!string.IsNullOrEmpty(proxyText))
        {
            var proxyUri = proxyText.Contains("://", StringComparison.Ordinal)
                ? proxyText
                : $"http://{proxyText}";
            if (Uri.TryCreate(proxyUri, UriKind.Absolute, out var uri))
            {
                handler.Proxy = new WebProxy(uri);
                handler.UseProxy = true;
            }
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"HAA/{_currentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<CombinedUpdateCheckResult> CheckForUpdatesAsync(
        string softwareFeedUrl,
        string? resourceFeedUrl,
        string currentResourceVersion,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveSoftFeed = string.IsNullOrWhiteSpace(softwareFeedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : softwareFeedUrl.Trim();
        var effectiveResFeed = string.IsNullOrWhiteSpace(resourceFeedUrl)
            ? effectiveSoftFeed
            : resourceFeedUrl.Trim();

        var roundCache = new CheckRoundCache();
        var softTask = CheckForUpdateCoreAsync(effectiveSoftFeed, channel, roundCache, ct, httpProxy);
        var resTask = CheckForResourceUpdateCoreAsync(effectiveResFeed, currentResourceVersion, channel, roundCache, ct, httpProxy);
        await Task.WhenAll(softTask, resTask).ConfigureAwait(false);

        var soft = softTask.Result;
        var res = resTask.Result;
        var covered = IsResourceCoveredBySoftwareFullPackage(soft, res, out var skipReason);
        var savedBytes = covered ? Math.Max(0L, res.SelectedAsset?.Size ?? 0L) : 0L;

        return new CombinedUpdateCheckResult(soft, res, covered, savedBytes, skipReason);
    }

    public static bool IsResourceCoveredBySoftwareFullPackage(UpdateCheckResult software, UpdateCheckResult resource)
        => IsResourceCoveredBySoftwareFullPackage(software, resource, out _);

    public static bool IsResourceCoveredBySoftwareFullPackage(
        UpdateCheckResult software,
        UpdateCheckResult resource,
        out string skipReason)
    {
        skipReason = "";
        if (!software.HasUpdate || software.SelectedAsset is null || !resource.HasUpdate || resource.SelectedAsset is null)
            return false;

        // Only full software packages bundle the complete assets/ tree; OTA delta packages do not guarantee full resource coverage.
        if (!string.Equals(software.SelectedAsset.Type, "full", StringComparison.OrdinalIgnoreCase))
            return false;

        var coveredResVer = software.SelectedAsset.ResourceVersion?.Trim() ?? "";
        if (!string.IsNullOrEmpty(coveredResVer))
        {
            if (CompareVersions(coveredResVer, resource.LatestVersion) >= 0)
            {
                skipReason = $"软件完整包 v{software.LatestVersion.TrimStart('v', 'V')} 已覆盖资源版本 {coveredResVer}（目标 {resource.LatestVersion}），跳过独立资源包下载。";
                return true;
            }
            return false;
        }

        // Same GitHub release tag fallback when the full package and resource package originate from the exact same release.
        if (!string.IsNullOrWhiteSpace(software.SelectedAsset.SourceReleaseTag) &&
            !string.IsNullOrWhiteSpace(resource.SelectedAsset.SourceReleaseTag) &&
            string.Equals(software.SelectedAsset.SourceReleaseTag.Trim(), resource.SelectedAsset.SourceReleaseTag.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            skipReason = $"软件完整包 v{software.LatestVersion.TrimStart('v', 'V')} 与资源更新 {resource.LatestVersion} 来自同一发布（{software.SelectedAsset.SourceReleaseTag}），跳过独立资源包下载。";
            return true;
        }

        return false;
    }

    public Task<UpdateCheckResult> CheckForUpdateAsync(
        string feedUrl,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(feedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : feedUrl.Trim();
        return CheckForUpdateCoreAsync(effectiveFeed, channel, roundCache: null, ct, httpProxy);
    }

    private async Task<UpdateCheckResult> CheckForUpdateCoreAsync(
        string effectiveFeed,
        string channel,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        string? httpProxy)
    {
        var normalizedChannel = NormalizeChannel(channel);
        var allowLocalFile = ClassifyFeedOriginAllowLocalFile(effectiveFeed);
        var rawJson = await FetchStringWithRoundCacheAsync(effectiveFeed, httpProxy, roundCache, ct, allowLocalFile).ConfigureAwait(false);
        var manifest = await ParseSoftwareManifestAsync(rawJson, normalizedChannel, httpProxy, roundCache, ct, allowLocalFile).ConfigureAwait(false);

        if (manifest is null)
            return new UpdateCheckResult(false, _currentVersion, _currentVersion, normalizedChannel, null, "", "未找到匹配当前通道的软件发布版本。");

        if (!IsChannelCompatible(normalizedChannel, manifest.Channel))
        {
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"更新源通道（{manifest.Channel}）与当前所选通道（{normalizedChannel}）不一致。");
        }

        if (CompareVersions(manifest.Version, _currentVersion) <= 0)
        {
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"软件已是最新版本（v{_currentVersion.TrimStart('v', 'V')}）。");
        }

        // Prefer matching OTA delta from currentVersion; fall back to full package.
        var ota = manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "ota", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(a.From) &&
            CompareVersions(a.From, _currentVersion) == 0);

        var selected = ota ?? manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "full", StringComparison.OrdinalIgnoreCase));

        if (selected is null)
            return new UpdateCheckResult(false, _currentVersion, manifest.Version, manifest.Channel, null, manifest.Notes, "发布清单中缺少可用软件更新包。");

        return new UpdateCheckResult(
            HasUpdate: true,
            CurrentVersion: _currentVersion,
            LatestVersion: manifest.Version,
            Channel: manifest.Channel,
            SelectedAsset: selected,
            Notes: manifest.Notes,
            Message: $"发现软件新版本 v{manifest.Version.TrimStart('v', 'V')}（{(selected.Type.Equals("ota", StringComparison.OrdinalIgnoreCase) ? "增量 OTA" : "完整包")}）。");
    }

    public Task<UpdateCheckResult> CheckForResourceUpdateAsync(
        string resourceFeedUrl,
        string currentResourceVersion,
        string channel = "stable",
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(resourceFeedUrl)
            ? UpdatePreferences.DefaultGitHubFeedUrl
            : resourceFeedUrl.Trim();
        return CheckForResourceUpdateCoreAsync(effectiveFeed, currentResourceVersion, channel, roundCache: null, ct, httpProxy);
    }

    private async Task<UpdateCheckResult> CheckForResourceUpdateCoreAsync(
        string effectiveFeed,
        string currentResourceVersion,
        string channel,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        string? httpProxy)
    {
        var normalizedChannel = NormalizeChannel(channel);
        var allowLocalFile = ClassifyFeedOriginAllowLocalFile(effectiveFeed);
        var rawJson = await FetchStringWithRoundCacheAsync(effectiveFeed, httpProxy, roundCache, ct, allowLocalFile).ConfigureAwait(false);
        var manifest = await ParseResourceManifestAsync(rawJson, normalizedChannel, httpProxy, roundCache, ct, allowLocalFile).ConfigureAwait(false);

        if (manifest is null)
            return new UpdateCheckResult(false, currentResourceVersion, currentResourceVersion, normalizedChannel, null, "", "当前发布源暂无独立资源更新包。");

        if (CompareVersions(manifest.Version, currentResourceVersion) <= 0)
        {
            return new UpdateCheckResult(false, currentResourceVersion, manifest.Version, manifest.Channel, null, manifest.Notes,
                $"资源已是最新版本（{currentResourceVersion}）。");
        }

        var selected = manifest.Assets.FirstOrDefault(a =>
            string.Equals(a.Type, "resource", StringComparison.OrdinalIgnoreCase))
            ?? manifest.Assets.FirstOrDefault();

        if (selected is null)
            return new UpdateCheckResult(false, currentResourceVersion, manifest.Version, manifest.Channel, null, manifest.Notes, "资源清单缺少可用资源包。");

        return new UpdateCheckResult(
            HasUpdate: true,
            CurrentVersion: currentResourceVersion,
            LatestVersion: manifest.Version,
            Channel: manifest.Channel,
            SelectedAsset: selected,
            Notes: manifest.Notes,
            Message: $"发现资源新版本 {manifest.Version}。");
    }

    private static string ExtractResourceVersionFromAssetName(string assetName, string fallbackTag)
    {
        var m = ResourceAssetVersionRegex.Match(assetName);
        return m.Success
            ? "v" + m.Groups[1].Value.TrimStart('v', 'V')
            : fallbackTag.Trim();
    }

    private async Task<UpdateManifest?> ParseSoftwareManifestAsync(
        string rawJson,
        string channel,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        bool allowLocalFile)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Array ||
            (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tag_name", out _)))
        {
            var releases = ExtractGitHubReleases(doc.RootElement, channel);
            foreach (var rel in releases)
            {
                var softItems = rel.Assets
                    .Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                !a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (softItems.Count == 0) continue;

                var resItemInRelease = rel.Assets.FirstOrDefault(a =>
                    a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase));
                var coveredResVer = resItemInRelease is not null
                    ? ExtractResourceVersionFromAssetName(resItemInRelease.Name, rel.TagName)
                    : "";

                var checksumResult = await FetchChecksumsAsync(rel.ChecksumUrl, httpProxy, roundCache, ct, allowLocalFile).ConfigureAwait(false);
                var assets = new List<UpdateAsset>(softItems.Count);
                foreach (var a in softItems)
                {
                    var isOta = a.Name.Contains("ota", StringComparison.OrdinalIgnoreCase);
                    checksumResult.Checksums.TryGetValue(a.Name, out var sha);
                    assets.Add(new UpdateAsset
                    {
                        Name = a.Name,
                        Url = a.Url,
                        Size = a.Size,
                        Sha256 = sha ?? "",
                        Type = isOta ? "ota" : "full",
                        ResourceVersion = isOta ? "" : coveredResVer,
                        ChecksumManifestMissing = checksumResult.ManifestMissing,
                        ChecksumManifestError = checksumResult.Error,
                        SourceReleaseTag = rel.TagName.Trim(),
                    });
                }

                var ver = rel.TagName.Trim().TrimStart('v', 'V');
                return new UpdateManifest
                {
                    Version = ver,
                    Channel = InferChannelFromTag(rel.TagName, rel.Prerelease),
                    Notes = rel.Body,
                    ResourceVersion = coveredResVer,
                    Assets = assets,
                };
            }
            return null;
        }

        var custom = JsonSerializer.Deserialize<UpdateManifest>(rawJson, JsonOptions);
        if (custom is not null && !string.IsNullOrWhiteSpace(custom.ResourceVersion))
        {
            foreach (var asset in custom.Assets)
            {
                if (string.Equals(asset.Type, "full", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(asset.ResourceVersion))
                {
                    asset.ResourceVersion = custom.ResourceVersion.Trim();
                }
            }
        }
        return custom;
    }

    private async Task<UpdateManifest?> ParseResourceManifestAsync(
        string rawJson,
        string channel,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        bool allowLocalFile)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Array ||
            (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("tag_name", out _)))
        {
            var releases = ExtractGitHubReleases(doc.RootElement, channel);
            foreach (var rel in releases)
            {
                var resAssets = rel.Assets
                    .Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                a.Name.Contains("resource", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (resAssets.Count == 0) continue;

                var checksumResult = await FetchChecksumsAsync(rel.ChecksumUrl, httpProxy, roundCache, ct, allowLocalFile).ConfigureAwait(false);
                var chosen = resAssets[0];
                checksumResult.Checksums.TryGetValue(chosen.Name, out var sha);
                var resVer = ExtractResourceVersionFromAssetName(chosen.Name, rel.TagName);

                return new UpdateManifest
                {
                    Version = resVer,
                    Channel = InferChannelFromTag(rel.TagName, rel.Prerelease),
                    Notes = rel.Body,
                    ResourceVersion = resVer,
                    Assets =
                    [
                        new UpdateAsset
                        {
                            Name = chosen.Name,
                            Url = chosen.Url,
                            Size = chosen.Size,
                            Sha256 = sha ?? "",
                            Type = "resource",
                            ResourceVersion = resVer,
                            ChecksumManifestMissing = checksumResult.ManifestMissing,
                            ChecksumManifestError = checksumResult.Error,
                            SourceReleaseTag = rel.TagName.Trim(),
                        }
                    ]
                };
            }
            return null;
        }

        return JsonSerializer.Deserialize<UpdateManifest>(rawJson, JsonOptions);
    }

    private sealed record GitHubAssetItem(string Name, string Url, long Size);
    private sealed record GitHubReleaseItem(string TagName, bool Prerelease, string Body, List<GitHubAssetItem> Assets, string? ChecksumUrl);
    private sealed record ChecksumManifestResult(Dictionary<string, string> Checksums, bool ManifestMissing, string Error);

    private sealed class CheckRoundCache
    {
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _rawFetches = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Lazy<Task<ChecksumManifestResult>>> _checksumFetches = new(StringComparer.OrdinalIgnoreCase);

        public Task<string> GetOrFetchRawAsync(string url, bool allowLocalFile, Func<string, Task<string>> factory)
        {
            var key = NormalizeCacheKey(url, allowLocalFile);
            var lazy = _rawFetches.GetOrAdd(
                key,
                _ => new Lazy<Task<string>>(() => factory(url), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        public Task<ChecksumManifestResult> GetOrFetchChecksumsAsync(string url, bool allowLocalFile, Func<string, Task<ChecksumManifestResult>> factory)
        {
            var key = NormalizeCacheKey(url, allowLocalFile);
            var lazy = _checksumFetches.GetOrAdd(
                key,
                _ => new Lazy<Task<ChecksumManifestResult>>(() => factory(url), LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        private static string NormalizeCacheKey(string url, bool allowLocalFile)
        {
            var scope = allowLocalFile ? "local|" : "https|";
            var trimmed = url.Trim();
            if (IsUncPathOrPrefix(trimmed))
                return scope + trimmed;

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                if (uri.IsUnc)
                    return scope + uri.AbsoluteUri;
                if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                    return scope + uri.AbsoluteUri;
                if (uri.IsFile)
                    return scope + Path.GetFullPath(uri.LocalPath);
                return scope + uri.AbsoluteUri;
            }

            if (allowLocalFile && File.Exists(trimmed))
                return scope + Path.GetFullPath(trimmed);
            return scope + trimmed;
        }
    }

    private Task<string> FetchStringWithRoundCacheAsync(
        string feedUrl,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        bool allowLocalFile)
    {
        if (roundCache is null)
            return FetchStringAsync(feedUrl, httpProxy, ct, allowLocalFile);
        return roundCache.GetOrFetchRawAsync(feedUrl, allowLocalFile, url => FetchStringAsync(url, httpProxy, ct, allowLocalFile));
    }

    private Task<ChecksumManifestResult> FetchChecksumsAsync(
        string? url,
        string? httpProxy,
        CheckRoundCache? roundCache,
        CancellationToken ct,
        bool allowLocalFile)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult(new ChecksumManifestResult(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                ManifestMissing: true,
                Error: "发布中缺少 SHA256SUMS.txt 校验清单。"));
        }

        if (roundCache is null)
            return FetchChecksumsUncachedAsync(url, httpProxy, ct, allowLocalFile);

        return roundCache.GetOrFetchChecksumsAsync(url, allowLocalFile, u => FetchChecksumsUncachedAsync(u, httpProxy, ct, allowLocalFile));
    }

    private async Task<ChecksumManifestResult> FetchChecksumsUncachedAsync(string url, string? httpProxy, CancellationToken ct, bool allowLocalFile)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var text = await FetchStringAsync(url, httpProxy, ct, allowLocalFile).ConfigureAwait(false);
            foreach (var rawLine in text.Split('\n'))
            {
                var parts = rawLine.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
                {
                    var fileName = Path.GetFileName(parts[1].TrimStart('*'));
                    if (!string.IsNullOrEmpty(fileName))
                        map[fileName] = parts[0].ToLowerInvariant();
                }
            }
            return new ChecksumManifestResult(map, ManifestMissing: false, Error: "");
        }
        catch (Exception ex)
        {
            // Keep check discovery non-fatal, but record missing checksum manifest so DownloadAndVerifyZipAsync MUST reject auto-apply.
            return new ChecksumManifestResult(map, ManifestMissing: true, Error: $"无法获取校验清单：{ex.Message}");
        }
    }

    private static List<GitHubReleaseItem> ExtractGitHubReleases(JsonElement root, string channel)
    {
        var reqChannel = NormalizeChannel(channel);
        var list = new List<GitHubReleaseItem>();

        IEnumerable<JsonElement> items = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray()
            : [root];

        foreach (var el in items)
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (el.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var prerelease = el.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            var tag = el.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var relChannel = InferChannelFromTag(tag, prerelease);
            if (!IsChannelCompatible(reqChannel, relChannel)) continue;

            var body = el.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            var assets = new List<GitHubAssetItem>();
            string? checksumUrl = null;

            if (el.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                    var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0L;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumUrl = url;
                    }
                    else
                    {
                        assets.Add(new GitHubAssetItem(name, url, size));
                    }
                }
            }

            list.Add(new GitHubReleaseItem(tag, prerelease, body, assets, checksumUrl));
        }

        // Sort compatible releases descending by SemVer so out-of-order hotfixes never shadow newer versions
        list.Sort((a, b) => CompareVersions(b.TagName, a.TagName));
        return list;
    }

    public static string ValidateExpectedSha256(UpdateAsset asset)
    {
        var name = string.IsNullOrWhiteSpace(asset.Name) ? "(unknown)" : asset.Name.Trim();
        var expected = (asset.Sha256 ?? "").Trim();
        if (string.IsNullOrEmpty(expected))
        {
            if (asset.ChecksumManifestMissing)
            {
                var detail = string.IsNullOrWhiteSpace(asset.ChecksumManifestError)
                    ? "发布源缺少 SHA256SUMS 校验清单。"
                    : asset.ChecksumManifestError;
                throw new UpdateVerificationException(
                    UpdateVerificationErrorCode.MissingChecksumManifest,
                    name,
                    $"拒绝应用更新包 {name}：{detail}（为保障完整性，自动更新不允许跳过 SHA-256 校验）。");
            }

            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.MissingAssetDigest,
                name,
                $"拒绝应用更新包 {name}：校验清单中缺少该更新包的 SHA-256 摘要（为保障完整性，自动更新不允许跳过校验）。");
        }

        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
        {
            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.InvalidDigestFormat,
                name,
                $"拒绝应用更新包 {name}：SHA-256 摘要格式无效（{expected}）。",
                expectedSha256: expected);
        }

        return expected.ToLowerInvariant();
    }

    public async Task<PendingUpdateRecord> DownloadAndStageAsync(
        string feedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var effectiveFeed = string.IsNullOrWhiteSpace(feedUrl) ? UpdatePreferences.DefaultGitHubFeedUrl : feedUrl.Trim();
        var (finalPath, _) = await DownloadAndVerifyZipAsync(effectiveFeed, asset, targetVersion, progress, httpProxy, ct).ConfigureAwait(false);
        return _pendingStore.Register(targetVersion, finalPath, asset.Type);
    }

    /// <summary>
    /// Fail-closed entry point for transactional resource updates:
    /// - When the installed HAA.Updater.exe advertises transactional "resource" support, downloads,
    ///   verifies, validates assets/interface.json, and stages the package into PendingUpdateStore.
    /// - When Updater capability is missing, timed out, errored, or unsupported, fails closed BEFORE
    ///   downloading or mutating any file on disk (zero unsafe in-place fallback).
    /// </summary>
    public async Task<ResourceUpdateResult> DownloadAndPrepareResourceUpdateAsync(
        string resourceFeedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? httpProxy = null)
    {
        var capabilities = await GetUpdaterCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.Available || !capabilities.SupportsTransactionalResource)
        {
            var detail = !capabilities.Available
                ? "未检测到可用更新器或更新器能力探测失败/超时"
                : $"当前更新器版本（{(string.IsNullOrWhiteSpace(capabilities.Version) ? "未知" : capabilities.Version)}）不支持事务性资源更新";
            throw new InvalidOperationException(
                $"{detail}，已阻止本次资源更新（未修改任何本地文件）；请先升级软件版本或稍后重试。");
        }

        var effectiveFeed = string.IsNullOrWhiteSpace(resourceFeedUrl) ? UpdatePreferences.DefaultGitHubFeedUrl : resourceFeedUrl.Trim();
        var resourceAsset = string.Equals(asset.Type, "resource", StringComparison.OrdinalIgnoreCase)
            ? asset
            : new UpdateAsset
            {
                Name = asset.Name,
                Url = asset.Url,
                Sha256 = asset.Sha256,
                Size = asset.Size,
                Type = "resource",
                From = asset.From,
                ResourceVersion = asset.ResourceVersion,
                ChecksumManifestMissing = asset.ChecksumManifestMissing,
                ChecksumManifestError = asset.ChecksumManifestError,
                SourceReleaseTag = asset.SourceReleaseTag,
            };

        var (zipPath, _) = await DownloadAndVerifyZipAsync(effectiveFeed, resourceAsset, targetVersion, progress, httpProxy, ct).ConfigureAwait(false);
        var registration = _pendingStore.TryRegister(targetVersion, zipPath, "resource");
        if (registration.Registered)
        {
            return new ResourceUpdateResult(
                ResourceUpdateApplyMode.StagedForRestart,
                targetVersion,
                registration.ActiveRecord,
                $"资源更新 {targetVersion} 已就绪，重启生效（点击「立即安装」或下次启动时自动应用）。");
        }

        return new ResourceUpdateResult(
            ResourceUpdateApplyMode.SkippedHigherPrecedencePending,
            registration.ActiveRecord.TargetVersion,
            registration.ActiveRecord,
            $"已存在待安装的 {registration.ActiveRecord.PackageType.ToUpperInvariant()} 更新（{registration.ActiveRecord.TargetVersion}），保留高优先级更新队列，重启生效。");
    }

    private Task<(string FinalPath, long Bytes)> DownloadAndVerifyZipAsync(
        string feedUrl,
        UpdateAsset asset,
        string targetVersion,
        IProgress<double>? progress,
        string? httpProxy,
        CancellationToken ct)
    {
        // Strict checksum constraint: official/auto-update MUST reject missing or malformed SHA-256 before downloading/staging/applying.
        var expectedSha256 = ValidateExpectedSha256(asset);
        var expectedResourceVersion = string.Equals(asset.Type, "resource", StringComparison.OrdinalIgnoreCase)
            ? targetVersion
            : null;

        var allowLocalFile = ClassifyFeedOriginAllowLocalFile(feedUrl);
        var resolvedUri = ResolveAssetUri(feedUrl, asset.Url, allowLocalFile);
        ValidateResolvedAssetUri(resolvedUri, allowLocalFile);

        return Task.Run(
            () => DownloadAndVerifyZipCoreAsync(
                asset,
                targetVersion,
                expectedSha256,
                expectedResourceVersion,
                resolvedUri,
                progress,
                httpProxy,
                ct),
            ct);
    }

    private async Task<(string FinalPath, long Bytes)> DownloadAndVerifyZipCoreAsync(
        UpdateAsset asset,
        string targetVersion,
        string expectedSha256,
        string? expectedResourceVersion,
        Uri resolvedUri,
        IProgress<double>? progress,
        string? httpProxy,
        CancellationToken ct)
    {
        var packagesDir = Path.Combine(_rootDirectory, "update", "packages");
        Directory.CreateDirectory(packagesDir);

        var safeFileName = Path.GetFileName(string.IsNullOrWhiteSpace(asset.Name) ? resolvedUri.LocalPath : asset.Name);
        if (string.IsNullOrWhiteSpace(safeFileName))
            safeFileName = $"haa-{targetVersion}.zip";

        var finalPath = Path.Combine(packagesDir, safeFileName);
        var downloadPath = finalPath + ".download";

        // 本地缓存：同名更新包存在且 SHA-256 一致时直接复用，不再重复下载
        if (File.Exists(finalPath))
        {
            var cachedLength = await Task.Run<long?>(() =>
            {
                try
                {
                    OnSha256ComputationThreadForTests?.Invoke(Environment.CurrentManagedThreadId);
                    if (string.Equals(ComputeSha256Hex(finalPath), expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        ValidatePackage(finalPath, asset.Type, expectedResourceVersion);
                        return new FileInfo(finalPath).Length;
                    }
                }
                catch { /* 缓存无效则重新下载 */ }
                return null;
            }, ct).ConfigureAwait(false);

            if (cachedLength.HasValue)
            {
                progress?.Report(1.0);
                return (finalPath, cachedLength.Value);
            }
        }

        long downloadedBytes;
        string actualHash;
        if (resolvedUri.IsFile)
        {
            (downloadedBytes, actualHash) = await CopyFileWithProgressAsync(resolvedUri.LocalPath, downloadPath, progress, ct).ConfigureAwait(false);
        }
        else
        {
            var http = CreateHttpClient(httpProxy, out var disposeClient);
            try
            {
                using var resp = await SendGetWithHttpsRedirectsAsync(http, resolvedUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? asset.Size;
                var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (src.ConfigureAwait(false))
                {
                    var dst = File.Create(downloadPath);
                    await using (dst.ConfigureAwait(false))
                    {
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[81920];
                        long copied = 0;
                        int read;
                        while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            OnSha256ComputationThreadForTests?.Invoke(Environment.CurrentManagedThreadId);
                            hasher.AppendData(buffer, 0, read);
                            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            copied += read;
                            if (total > 0)
                                progress?.Report(Math.Clamp((double)copied / total, 0, 1));
                        }
                        downloadedBytes = copied;
                        actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    }
                }
            }
            finally
            {
                if (disposeClient) http.Dispose();
            }
        }

        // Verify size & SHA-256 unconditionally (NEVER silently skip)
        if (asset.Size > 0 && downloadedBytes != asset.Size)
        {
            File.Delete(downloadPath);
            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.SizeMismatch,
                safeFileName,
                $"更新包大小校验失败：期望 {asset.Size} 字节，实际 {downloadedBytes} 字节。");
        }

        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(downloadPath);
            throw new UpdateVerificationException(
                UpdateVerificationErrorCode.DigestMismatch,
                safeFileName,
                $"更新包 SHA-256 校验失败：期望 {expectedSha256}，实际 {actualHash}。",
                expectedSha256: expectedSha256,
                actualSha256: actualHash);
        }

        try
        {
            await Task.Run(() => ValidatePackage(downloadPath, asset.Type, expectedResourceVersion), ct).ConfigureAwait(false);
        }
        catch
        {
            try { if (File.Exists(downloadPath)) File.Delete(downloadPath); } catch { }
            throw;
        }

        File.Move(downloadPath, finalPath, overwrite: true);
        progress?.Report(1.0);
        return (finalPath, downloadedBytes);
    }

    public static void ValidatePackage(string zipPath, string packageType, string? expectedVersion = null)
    {
        OnValidatePackageThreadForTests?.Invoke(Environment.CurrentManagedThreadId);
        var type = string.IsNullOrWhiteSpace(packageType) ? "full" : packageType.Trim().ToLowerInvariant();
        using var zip = ZipFile.OpenRead(zipPath);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        bool hasPrefixed = false;
        bool hasUnprefixed = false;

        foreach (var entry in zip.Entries)
        {
            var raw = entry.FullName;
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains(':') || raw.StartsWith('\\') || raw.StartsWith('/'))
                throw new InvalidDataException($"更新包包含非法路径：{raw}");

            var norm = raw.Replace('\\', '/');
            var isDir = norm.EndsWith('/');
            var trimmed = norm.TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed))
                continue;

            var segs = trimmed.Split('/');
            if (segs.Any(s => s is "" or "." or ".."))
                throw new InvalidDataException($"更新包包含越界路径段：{raw}");

            if (!isDir && !seen.Add(trimmed))
                throw new InvalidDataException($"更新包包含重复条目：{raw}");

            if (segs[0].Equals("HAA", StringComparison.OrdinalIgnoreCase))
            {
                hasPrefixed = true;
                if (!isDir && segs.Length > 1)
                {
                    var stripped = string.Join('/', segs[1..]);
                    files.Add(stripped);
                    entriesByPath[stripped] = entry;
                }
            }
            else if (!isDir)
            {
                hasUnprefixed = true;
                files.Add(trimmed);
                entriesByPath[trimmed] = entry;
            }
        }

        if (hasPrefixed && hasUnprefixed)
            throw new InvalidDataException("更新包混用了 HAA/ 前缀与根相对路径。");

        if (type == "full")
        {
            foreach (var required in new[] { "HAA.exe", "filelist.txt" })
            {
                if (!files.Contains(required))
                    throw new InvalidDataException($"完整更新包缺少必需文件：{required}");
            }
        }
        else if (type == "ota")
        {
            if (!files.Contains("removelist.txt") && !files.Contains("changes.json"))
                throw new InvalidDataException("OTA 更新包缺少 removelist.txt 或 changes.json。");
        }
        else if (type == "resource")
        {
            if (files.Count == 0)
                throw new InvalidDataException("资源更新包为空。");
            foreach (var file in files)
            {
                if (!file.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) || file.Length <= "assets/".Length)
                    throw new InvalidDataException($"资源更新包仅允许更新 assets/ 目录下的文件：{file}");
                if (file.EndsWith("/data/state.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"资源更新包不得覆盖受保护状态文件：{file}");
            }

            ValidateResourceArchivePayload(files, entriesByPath, expectedVersion);
        }
    }

    private static void ValidateResourceArchivePayload(
        HashSet<string> files,
        Dictionary<string, ZipArchiveEntry> entriesByPath,
        string? expectedVersion)
    {
        if (!entriesByPath.TryGetValue("assets/interface.json", out var interfaceEntry))
            throw new InvalidDataException("资源更新包缺少必需的 assets/interface.json。");

        var interfaceJsonText = ReadEntryStrictUtf8(interfaceEntry, "assets/interface.json");
        JsonDocument doc;
        try
        {
            OnInterfaceJsonParsedForTests?.Invoke();
            doc = JsonDocument.Parse(interfaceJsonText, StrictJsonDocumentOptions);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"资源更新包 assets/interface.json JSON 解析失败：{ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("资源更新包 assets/interface.json 根节点必须为 JSON 对象。");

            var root = doc.RootElement;
            if (!root.EnumerateObject().MoveNext())
                throw new InvalidDataException("资源更新包 assets/interface.json 不得为空对象。");

            if (!root.TryGetProperty("version", out var verEl) ||
                verEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(verEl.GetString()))
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少有效的非空 version 字段。");
            }

            var actualVersion = verEl.GetString()!.Trim();
            if (!string.IsNullOrWhiteSpace(expectedVersion) &&
                !AreResourceVersionsEquivalent(actualVersion, expectedVersion))
            {
                throw new InvalidDataException(
                    $"资源更新包 assets/interface.json 版本（{actualVersion}）与目标版本（{expectedVersion.Trim()}）不一致。");
            }

            if (!root.TryGetProperty("task", out var taskEl) ||
                taskEl.ValueKind != JsonValueKind.Array ||
                taskEl.GetArrayLength() == 0)
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少非空 task 数组。");
            }

            foreach (var taskItem in taskEl.EnumerateArray())
            {
                if (taskItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 task 元素必须为 JSON 对象。");
                var hasEntry = taskItem.TryGetProperty("entry", out var entryEl) &&
                               entryEl.ValueKind == JsonValueKind.String &&
                               !string.IsNullOrWhiteSpace(entryEl.GetString());
                if (!hasEntry)
                    throw new InvalidDataException("资源更新包的任务缺少有效的 entry 字段");
            }

            if (!root.TryGetProperty("resource", out var resEl) ||
                resEl.ValueKind != JsonValueKind.Array ||
                resEl.GetArrayLength() == 0)
            {
                throw new InvalidDataException("资源更新包 assets/interface.json 缺少非空 resource 数组。");
            }

            foreach (var resItem in resEl.EnumerateArray())
            {
                if (resItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 resource 元素必须为 JSON 对象。");
                if (!resItem.TryGetProperty("path", out var pathArr) ||
                    pathArr.ValueKind != JsonValueKind.Array ||
                    pathArr.GetArrayLength() == 0)
                {
                    throw new InvalidDataException("资源更新包 assets/interface.json 的 resource 元素缺少非空 path 数组。");
                }

                foreach (var pathEl in pathArr.EnumerateArray())
                {
                    if (pathEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pathEl.GetString()))
                        throw new InvalidDataException("资源更新包 assets/interface.json 的 resource[].path 包含无效路径。");

                    var normPath = NormalizeInterfaceResourcePath(pathEl.GetString()!);
                    var assetRel = "assets/" + normPath;
                    var dirPrefix = assetRel + "/";
                    var existsInZip = files.Contains(assetRel) ||
                                      files.Any(f => f.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));
                    if (!existsInZip)
                    {
                        throw new InvalidDataException(
                            $"资源更新包缺少 assets/interface.json 声明的资源路径：{assetRel}");
                    }
                }
            }

            if (root.TryGetProperty("languages", out var languagesEl) &&
                languagesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var langProp in languagesEl.EnumerateObject())
                {
                    if (langProp.Value.ValueKind == JsonValueKind.String)
                    {
                        NormalizeInterfaceResourcePath(langProp.Value.GetString()!, "languages");
                    }
                }
            }

            ResourceEntryValidator.Validate(
                root,
                entriesByPath.Keys.Where(p => p.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p["assets/".Length..]),
                p => entriesByPath["assets/" + p].Open());
        }

        if (entriesByPath.TryGetValue("assets/data/task_capabilities.json", out var capEntry))
        {
            var capText = ReadEntryStrictUtf8(capEntry, "assets/data/task_capabilities.json");
            JsonDocument capDoc;
            try
            {
                capDoc = JsonDocument.Parse(capText, StrictJsonDocumentOptions);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"资源更新包 assets/data/task_capabilities.json JSON 解析失败：{ex.Message}", ex);
            }

            using (capDoc)
            {
                if (capDoc.RootElement.ValueKind != JsonValueKind.Object ||
                    !capDoc.RootElement.TryGetProperty("tasks", out var tasksEl) ||
                    tasksEl.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("资源更新包 assets/data/task_capabilities.json 必须为包含 tasks 对象的有效 JSON 对象。");
                }
            }
        }
    }

    private static string ReadEntryStrictUtf8(ZipArchiveEntry entry, string displayName)
    {
        try
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"资源更新包 {displayName} UTF-8 解码失败：{ex.Message}", ex);
        }
    }

    private static bool AreResourceVersionsEquivalent(string actual, string expected) =>
        string.Equals(
            actual.Trim().TrimStart('v', 'V'),
            expected.Trim().TrimStart('v', 'V'),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizeInterfaceResourcePath(string rawPath, string fieldName = "resource.path")
    {
        var norm = rawPath.Trim().Replace('\\', '/');
        if (norm.StartsWith("{PROJECT_DIR}/", StringComparison.OrdinalIgnoreCase))
            norm = norm["{PROJECT_DIR}/".Length..];
        while (norm.StartsWith("./", StringComparison.Ordinal))
            norm = norm[2..];
        norm = norm.TrimEnd('/');

        if (string.IsNullOrWhiteSpace(norm) ||
            norm.StartsWith('/') ||
            norm.Contains(':') ||
            Path.IsPathRooted(norm) ||
            norm.Split('/').Any(seg => seg is "" or "." or ".."))
        {
            throw new InvalidDataException($"资源更新包 interface.json 包含不安全的 {fieldName}：{rawPath}");
        }

        return norm;
    }

    public bool LaunchPendingUpdate(bool dryRunNoStart = false)
    {
        var pending = _pendingStore.Read();
        if (pending is null || !File.Exists(pending.PackagePath))
            return false;

        if (!dryRunNoStart &&
            string.Equals(pending.PackageType, "resource", StringComparison.OrdinalIgnoreCase) &&
            !SupportsTransactionalResourceUpdater())
        {
            throw new NotSupportedException("当前安装的 HAA.Updater.exe 不支持 resource 事务更新，请先升级软件本体。");
        }

        var updaterDir = Path.Combine(_rootDirectory, "updater");
        if (!Directory.Exists(updaterDir))
            throw new DirectoryNotFoundException($"缺少更新器目录：{updaterDir}");

        EnsureNoReparsePoints(updaterDir);

        var runnerDir = Path.Combine(_rootDirectory, "update", $"runner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(runnerDir);

        foreach (var file in Directory.EnumerateFiles(updaterDir, "*", SearchOption.TopDirectoryOnly))
        {
            EnsureNoReparsePoints(file);
            File.Copy(file, Path.Combine(runnerDir, Path.GetFileName(file)), overwrite: true);
        }

        var runnerExe = Path.Combine(runnerDir, "HAA.Updater.exe");
        if (!File.Exists(runnerExe))
            throw new FileNotFoundException($"更新器缺少 HAA.Updater.exe：{runnerExe}", runnerExe);

        if (dryRunNoStart)
            return true;

        var psi = new ProcessStartInfo
        {
            FileName = runnerExe,
            WorkingDirectory = runnerDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--ParentProcessId");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("--RootDirectory");
        psi.ArgumentList.Add(_rootDirectory);
        psi.ArgumentList.Add("--PackagePath");
        psi.ArgumentList.Add(pending.PackagePath);
        psi.ArgumentList.Add("--SuccessFile");
        psi.ArgumentList.Add(_pendingStore.SuccessMarkerPath);
        psi.ArgumentList.Add("--FailureFile");
        psi.ArgumentList.Add(_pendingStore.FailureMarkerPath);
        psi.ArgumentList.Add("--RelaunchExecutable");
        psi.ArgumentList.Add(Path.Combine(_rootDirectory, "HAA.exe"));
        psi.ArgumentList.Add("--PackageType");
        psi.ArgumentList.Add(pending.PackageType);

        Process.Start(psi);
        return true;
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"拒绝使用符号链接或目录联接：{path}");
    }

    private const int MaxHttpsRedirects = 5;

    private static bool IsUncPathOrPrefix(string? value)
    {
        var trimmed = (value ?? "").Trim();
        return trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
               trimmed.StartsWith("//", StringComparison.Ordinal) ||
               trimmed.StartsWith(@"\/", StringComparison.Ordinal) ||
               trimmed.StartsWith(@"/\", StringComparison.Ordinal);
    }

    /// <summary>
    /// Classifies the originating feed URL/path and returns true only for a local non-UNC file/directory path.
    /// Returns false for https:// feeds. Rejects UNC paths and unsupported schemes.
    /// </summary>
    private static bool ClassifyFeedOriginAllowLocalFile(string feedUrl)
    {
        var trimmed = (feedUrl ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new InvalidOperationException("更新源地址不能为空。");

        if (IsUncPathOrPrefix(trimmed))
            throw new InvalidOperationException($"拒绝使用 UNC 路径作为更新源：{trimmed}");

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (uri.IsUnc || (uri.IsFile && IsUncPathOrPrefix(uri.LocalPath)))
                throw new InvalidOperationException($"拒绝使用 UNC 路径作为更新源：{trimmed}");

            if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                return false;

            if (uri.IsFile)
                return true;

            throw new InvalidOperationException($"更新源仅支持 https 或本地非 UNC 文件：{uri.Scheme}");
        }

        // Relative local non-UNC path
        return true;
    }

    private static void ValidateHttpsUri(Uri uri)
    {
        if (uri.IsUnc || (uri.IsFile && IsUncPathOrPrefix(uri.LocalPath)))
            throw new InvalidOperationException($"拒绝访问 UNC 路径：{uri}");

        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"仅允许 https 协议请求或重定向：{uri.Scheme}");
    }

    private static void ValidateResolvedAssetUri(Uri uri, bool allowLocalFile)
    {
        if (uri.IsUnc || (uri.IsFile && IsUncPathOrPrefix(uri.LocalPath)))
            throw new InvalidOperationException($"拒绝使用 UNC 路径下载更新包：{uri}");

        if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return;

        if (allowLocalFile && uri.IsFile)
            return;

        throw new InvalidOperationException(
            allowLocalFile
                ? $"仅允许 https 或本地非 UNC 文件下载更新包：{uri.Scheme}"
                : $"HTTPS 更新源仅允许使用 https 协议下载更新包：{uri.Scheme}");
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<HttpResponseMessage> SendGetWithHttpsRedirectsAsync(
        HttpClient http,
        Uri initialUri,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        ValidateHttpsUri(currentUri);

        for (int redirectCount = 0; ; redirectCount++)
        {
            var response = await http.GetAsync(currentUri, completionOption, ct).ConfigureAwait(false);
            if (!IsRedirectStatusCode(response.StatusCode))
                return response;

            var statusCode = response.StatusCode;
            var location = response.Headers.Location;
            var rawLocation = location is not null
                ? (location.IsAbsoluteUri ? location.AbsoluteUri : location.OriginalString)
                : (response.Headers.TryGetValues("Location", out var values) ? values.FirstOrDefault() : null);

            response.Dispose();

            if (redirectCount >= MaxHttpsRedirects)
                throw new InvalidOperationException($"HTTPS 重定向次数超过上限（{MaxHttpsRedirects}）。");

            if (string.IsNullOrWhiteSpace(rawLocation))
                throw new InvalidOperationException($"重定向响应（{(int)statusCode}）缺少 Location 头。");

            var trimmedLocation = rawLocation.Trim();
            if (IsUncPathOrPrefix(trimmedLocation))
                throw new InvalidOperationException($"拒绝重定向到 UNC 路径：{trimmedLocation}");

            Uri nextUri;
            if (location is not null && !location.IsAbsoluteUri)
            {
                if (!Uri.TryCreate(currentUri, location, out nextUri!))
                    throw new InvalidOperationException($"无法解析重定向目标地址：{trimmedLocation}");
            }
            else if (Uri.TryCreate(trimmedLocation, UriKind.Absolute, out var absNext) &&
                     !(trimmedLocation.StartsWith('/') && !trimmedLocation.StartsWith("//", StringComparison.Ordinal)))
            {
                nextUri = absNext;
            }
            else if (!Uri.TryCreate(currentUri, trimmedLocation, out nextUri!))
            {
                throw new InvalidOperationException($"无法解析重定向目标地址：{trimmedLocation}");
            }

            ValidateHttpsUri(nextUri);
            currentUri = nextUri;
        }
    }

    private async Task<string> FetchStringAsync(string feedUrl, string? httpProxy, CancellationToken ct, bool allowLocalFile)
    {
        var trimmed = (feedUrl ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new InvalidOperationException("更新源地址不能为空。");

        if (IsUncPathOrPrefix(trimmed))
            throw new InvalidOperationException($"拒绝访问 UNC 路径：{trimmed}");

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (uri.IsUnc || (uri.IsFile && IsUncPathOrPrefix(uri.LocalPath)))
                throw new InvalidOperationException($"拒绝访问 UNC 路径：{trimmed}");

            if (uri.IsFile)
            {
                if (!allowLocalFile)
                    throw new InvalidOperationException($"HTTPS 更新源不允许读取本地文件：{trimmed}");

                return await File.ReadAllTextAsync(uri.LocalPath, ct).ConfigureAwait(false);
            }

            if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"更新源仅支持 https{(allowLocalFile ? " 或本地非 UNC 文件" : "")}：{uri.Scheme}");

            var http = CreateHttpClient(httpProxy, out var disposeClient);
            try
            {
                using var resp = await SendGetWithHttpsRedirectsAsync(http, uri, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (disposeClient) http.Dispose();
            }
        }

        if (!allowLocalFile)
            throw new InvalidOperationException($"HTTPS 更新源仅允许 https 绝对地址：{trimmed}");

        if (File.Exists(trimmed))
            return await File.ReadAllTextAsync(trimmed, ct).ConfigureAwait(false);

        throw new InvalidOperationException($"无效的更新源地址或本地文件不存在：{trimmed}");
    }

    private static Uri ResolveAssetUri(string feedUrl, string assetUrl, bool allowLocalFile)
    {
        var trimmedAsset = (assetUrl ?? "").Trim();
        if (string.IsNullOrEmpty(trimmedAsset))
            throw new InvalidOperationException("更新包下载地址不能为空。");

        if (IsUncPathOrPrefix(trimmedAsset))
            throw new InvalidOperationException($"拒绝使用 UNC 路径下载更新包：{trimmedAsset}");

        var trimmedFeed = (feedUrl ?? "").Trim();
        if (IsUncPathOrPrefix(trimmedFeed))
            throw new InvalidOperationException($"拒绝使用 UNC 路径作为更新源：{trimmedFeed}");

        // On Linux, root-relative paths like "/releases/pkg.zip" parse as file:// absolute URIs.
        // For HTTPS feeds, treat single-slash root-relative paths (not starting with "file:") as relative to the HTTPS feed URI.
        var isPosixRootRelativeOnHttpsFeed = !allowLocalFile &&
                                             trimmedAsset.StartsWith('/') &&
                                             !trimmedAsset.StartsWith("//", StringComparison.Ordinal);

        if (!isPosixRootRelativeOnHttpsFeed && Uri.TryCreate(trimmedAsset, UriKind.Absolute, out var abs))
        {
            ValidateResolvedAssetUri(abs, allowLocalFile);
            return abs;
        }

        if (!allowLocalFile)
        {
            var baseUri = new Uri(trimmedFeed);
            var resolved = new Uri(baseUri, trimmedAsset);
            ValidateResolvedAssetUri(resolved, allowLocalFile: false);
            return resolved;
        }

        if (Uri.TryCreate(trimmedFeed, UriKind.Absolute, out var feedUri) && feedUri.IsFile)
        {
            if (feedUri.IsUnc || IsUncPathOrPrefix(feedUri.LocalPath))
                throw new InvalidOperationException($"拒绝使用 UNC 路径作为更新源：{trimmedFeed}");

            var feedLocalPath = Path.GetFullPath(feedUri.LocalPath);
            var baseDir = Directory.Exists(feedLocalPath)
                ? feedLocalPath
                : Path.GetDirectoryName(feedLocalPath)!;
            var combined = Path.GetFullPath(Path.Combine(baseDir, trimmedAsset));
            if (IsUncPathOrPrefix(combined))
                throw new InvalidOperationException($"拒绝使用 UNC 路径下载更新包：{combined}");
            var resolved = new Uri(combined);
            ValidateResolvedAssetUri(resolved, allowLocalFile: true);
            return resolved;
        }

        var fullFeedPath = Path.GetFullPath(trimmedFeed);
        var localBaseDir = Directory.Exists(fullFeedPath)
            ? fullFeedPath
            : Path.GetDirectoryName(fullFeedPath)!;
        var localCombined = Path.GetFullPath(Path.Combine(localBaseDir, trimmedAsset));
        if (IsUncPathOrPrefix(localCombined))
            throw new InvalidOperationException($"拒绝使用 UNC 路径下载更新包：{localCombined}");
        var localResolved = new Uri(localCombined);
        ValidateResolvedAssetUri(localResolved, allowLocalFile: true);
        return localResolved;
    }

    private static async Task<(long BytesCopied, string Sha256Hex)> CopyFileWithProgressAsync(string srcPath, string dstPath, IProgress<double>? progress, CancellationToken ct)
    {
        var total = new FileInfo(srcPath).Length;
        var src = File.OpenRead(srcPath);
        await using (src.ConfigureAwait(false))
        {
            var dst = File.Create(dstPath);
            await using (dst.ConfigureAwait(false))
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[81920];
                long copied = 0;
                int read;
                while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    OnSha256ComputationThreadForTests?.Invoke(Environment.CurrentManagedThreadId);
                    hasher.AppendData(buf, 0, read);
                    await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    copied += read;
                    if (total > 0)
                        progress?.Report(Math.Clamp((double)copied / total, 0, 1));
                }
                return (copied, Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant());
            }
        }
    }

    public static string ComputeSha256Hex(string filePath)
    {
        OnPostDownloadDiskReReadForTests?.Invoke();
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}
