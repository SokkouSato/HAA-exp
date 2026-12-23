using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Haa.Core.Update;

namespace Haa.Core.Tests;

public static class UpdateTests
{
    public static void Register(TestRunner runner)
    {
        runner.AddAsync("Update.CheckAndDownload_PrefersOtaVerifiesSha256AndStagesUpdater", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-upd-test-{Guid.NewGuid():N}");
            var feedDir = Path.Combine(root, "feed");
            var appDir = Path.Combine(root, "app");
            Directory.CreateDirectory(feedDir);
            Directory.CreateDirectory(Path.Combine(appDir, "updater"));
            File.WriteAllText(Path.Combine(appDir, "updater", "HAA.Updater.exe"), "fake-aot-binary");

            try
            {
                // Build valid OTA zip
                var otaZip = Path.Combine(feedDir, "haa-ota-2.1.0.zip");
                using (var z = ZipFile.Open(otaZip, ZipArchiveMode.Create))
                {
                    using var w = new StreamWriter(z.CreateEntry("removelist.txt").Open());
                    w.WriteLine("old.txt");
                }
                var otaHash = UpdateService.ComputeSha256Hex(otaZip);
                var otaSize = new FileInfo(otaZip).Length;

                var manifestPath = Path.Combine(feedDir, "manifest.json");
                var manifest = new UpdateManifest
                {
                    Version = "2.1.0",
                    Channel = "stable",
                    Notes = "Bug fixes",
                    Assets =
                    [
                        new UpdateAsset { Name = "haa-full-2.1.0.zip", Url = "haa-full-2.1.0.zip", Type = "full" },
                        new UpdateAsset { Name = "haa-ota-2.1.0.zip", Url = "haa-ota-2.1.0.zip", Type = "ota", From = "2.0.0", Sha256 = otaHash, Size = otaSize }
                    ]
                };
                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));

                var svc = new UpdateService(appDir, "2.0.0");
                var check = await svc.CheckForUpdateAsync(manifestPath, "stable");
                Assert.True(check.HasUpdate);
                Assert.Equal("ota", check.SelectedAsset!.Type);

                var pending = await svc.DownloadAndStageAsync(manifestPath, check.SelectedAsset, check.LatestVersion);
                Assert.Equal("2.1.0", pending.TargetVersion);
                Assert.True(File.Exists(pending.PackagePath));
                Assert.NotNull(svc.Pending);

                // Dry-run runner staging (works for single-file NativeAOT HAA.Updater.exe!)
                Assert.True(svc.LaunchPendingUpdate(dryRunNoStart: true));
                var runners = Directory.GetDirectories(Path.Combine(appDir, "update"), "runner-*");
                Assert.Equal(1, runners.Length);
                Assert.True(File.Exists(Path.Combine(runners[0], "HAA.Updater.exe")));

                // Result marker consumption: failure overrides success
                File.WriteAllText(svc.PendingStore.SuccessMarkerPath, "ok");
                File.WriteAllText(svc.PendingStore.FailureMarkerPath, "disk full");
                Assert.Contains("上次更新失败：disk full", svc.PendingStore.ConsumeResult());
                Assert.Contains("更新完成：ok", svc.PendingStore.ConsumeResult());
                Assert.Equal("", svc.PendingStore.ConsumeResult());
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.Add("Update.ValidatePackage_RejectsPathTraversalAndMixedPrefix", () =>
        {
            var zipPath = Path.Combine(Path.GetTempPath(), $"haa-bad-{Guid.NewGuid():N}.zip");
            try
            {
                using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    z.CreateEntry("HAA/HAA.exe");
                    z.CreateEntry("root.txt");
                }
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(zipPath, "full"));
            }
            finally
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
        });

        runner.Add("Update.PackageIntegrity_DetectsMissingAndIllegalEntries", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-int-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "HAA.exe"), "ok");
                File.WriteAllText(Path.Combine(dir, "filelist.txt"), "HAA.exe\nmissing.dll\n../escape.txt\n");
                var res = PackageIntegrity.Check(dir);
                Assert.True(res.IsApplicable);
                Assert.False(res.IsValid);
                Assert.Equal(2, res.MissingFiles.Count);
                Assert.Contains("missing.dll", res.BuildMessage());
                Assert.Contains("非法清单项", res.BuildMessage());
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Announcement.ParsesSectionsNewTagAndVersionKey", () =>
        {
            const string md = """
                              ### 更新说明 (NEW)
                              - 新增功能 A

                              ### 常见问题
                              1. 排查步骤
                              """;
            var doc1 = AnnouncementLoader.Parse(md, "2.0.0");
            var doc2 = AnnouncementLoader.Parse(md, "2.0.1");
            Assert.Equal(3, doc1.Sections.Count); // 全部公告 + 2 sections
            Assert.Equal("全部公告", doc1.Sections[0].Title);
            Assert.True(doc1.Sections[0].IsNew);
            Assert.Equal("更新说明", doc1.Sections[1].Title);
            Assert.True(doc1.Sections[1].IsNew);
            Assert.Equal("常见问题", doc1.Sections[2].Title);
            Assert.False(doc1.Sections[2].IsNew);
            Assert.True(doc1.AnnouncementKey != doc2.AnnouncementKey, "Version bump must change announcement key");
        });

        runner.AddAsync("Update.GitHubReleases_SeparatesSoftwareAndResourceAndStagesResource", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-gh-upd-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(dir, "assets"));
            File.WriteAllText(Path.Combine(dir, "assets", "interface.json"), CreateValidResourceInterfaceJson("v1.0.1"));
            try
            {
                var resZipPath = Path.Combine(dir, "HAA-resource-v1.0.2.zip");
                CreateValidResourceZip(resZipPath, "v1.0.2");
                var resSha = UpdateService.ComputeSha256Hex(resZipPath);
                var sumsPath = Path.Combine(dir, "SHA256SUMS.txt");
                File.WriteAllText(sumsPath, $"{resSha}  HAA-resource-v1.0.2.zip\n");

                var ghReleasesJson = Path.Combine(dir, "releases.json");
                var payload = $$"""
                [
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Release notes",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "https://example.invalid/HAA-2.1.0-win-x64.zip", "size": 100 },
                      { "name": "HAA-resource-v1.0.2.zip", "browser_download_url": "{{new Uri(resZipPath).AbsoluteUri}}", "size": {{new FileInfo(resZipPath).Length}} },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{new Uri(sumsPath).AbsoluteUri}}", "size": {{new FileInfo(sumsPath).Length}} }
                    ]
                  }
                ]
                """;
                File.WriteAllText(ghReleasesJson, payload);

                var svc = new UpdateService(
                    dir,
                    "2.0.0",
                    updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));
                var soft = await svc.CheckForUpdateAsync(ghReleasesJson, "stable");
                Assert.True(soft.HasUpdate);
                Assert.Equal("2.1.0", soft.LatestVersion);
                Assert.Equal("HAA-2.1.0-win-x64.zip", soft.SelectedAsset?.Name);

                var res = await svc.CheckForResourceUpdateAsync(ghReleasesJson, "v1.0.1", "stable");
                Assert.True(res.HasUpdate);
                Assert.Equal("v1.0.2", res.LatestVersion);
                Assert.Equal(resSha, res.SelectedAsset?.Sha256);

                var staged = await svc.DownloadAndPrepareResourceUpdateAsync(ghReleasesJson, res.SelectedAsset!, res.LatestVersion);
                Assert.Equal(ResourceUpdateApplyMode.StagedForRestart, staged.Mode);
                Assert.Equal("v1.0.2", staged.TargetVersion);
                Assert.NotNull(svc.Pending);
                Assert.Equal("resource", svc.Pending!.PackageType);
                Assert.Contains("v1.0.1", File.ReadAllText(Path.Combine(dir, "assets", "interface.json")));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.AddAsync("Update.CanaryChannelAndSemVerHierarchy", async () =>
        {
            Assert.True(UpdateService.CompareVersions("2.1.0-canary.1", "2.0.0") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0-canary.2", "2.1.0-canary.1") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0-canary.10", "2.1.0-canary.2") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0-beta.1", "2.1.0-canary.9") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0", "2.1.0-beta.2") > 0);
            Assert.True(UpdateService.CompareVersions("2.1.0", "2.1.0-canary.1") > 0);

            var dir = Path.Combine(Path.GetTempPath(), $"haa-canary-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var ghReleasesJson = Path.Combine(dir, "releases.json");
                File.WriteAllText(ghReleasesJson, """
                [
                  {
                    "tag_name": "v2.1.0-canary.1",
                    "draft": false,
                    "prerelease": true,
                    "body": "Canary build",
                    "assets": [
                      { "name": "HAA-2.1.0-canary.1-win-x64.zip", "browser_download_url": "https://example.invalid/canary.zip", "size": 100 }
                    ]
                  },
                  {
                    "tag_name": "v2.0.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Stable build",
                    "assets": [
                      { "name": "HAA-2.0.0-win-x64.zip", "browser_download_url": "https://example.invalid/stable.zip", "size": 100 }
                    ]
                  }
                ]
                """);

                var svcFromStable = new UpdateService(dir, "2.0.0");
                var stableRes = await svcFromStable.CheckForUpdateAsync(ghReleasesJson, "stable");
                Assert.False(stableRes.HasUpdate, "Stable channel must ignore canary prerelease");

                var betaRes = await svcFromStable.CheckForUpdateAsync(ghReleasesJson, "beta");
                Assert.False(betaRes.HasUpdate, "Beta channel must ignore canary prerelease");

                var canaryRes = await svcFromStable.CheckForUpdateAsync(ghReleasesJson, "canary");
                Assert.True(canaryRes.HasUpdate, "Canary channel must detect newer canary release");
                Assert.Equal("2.1.0-canary.1", canaryRes.LatestVersion);
                Assert.Equal("canary", canaryRes.Channel);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Module21.PendingUpdateStore_SingleSlotPrecedence_FullWinsOverResource", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-slot-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var resPkg1 = Path.Combine(root, "HAA-resource-v1.0.2.zip");
                var resPkg2 = Path.Combine(root, "HAA-resource-v1.0.3.zip");
                var fullPkg = Path.Combine(root, "HAA-2.1.0-win-x64.zip");
                File.WriteAllText(resPkg1, "res-v1.0.2");
                File.WriteAllText(resPkg2, "res-v1.0.3");
                File.WriteAllText(fullPkg, "full-2.1.0");

                var store = new PendingUpdateStore(root);

                // 1. Empty slot accepts resource update
                var regRes1 = store.TryRegister("v1.0.2", resPkg1, "resource");
                Assert.True(regRes1.Registered);
                Assert.Equal("resource", regRes1.ActiveRecord.PackageType);
                Assert.Equal("v1.0.2", store.Read()!.TargetVersion);

                // 2. Full update EXPLICITLY overwrites existing resource pending update
                var regFull = store.TryRegister("2.1.0", fullPkg, "full");
                Assert.True(regFull.Registered);
                Assert.NotNull(regFull.ReplacedRecord);
                Assert.Equal("resource", regFull.ReplacedRecord!.PackageType);
                Assert.Equal("full", regFull.ActiveRecord.PackageType);
                Assert.Equal("2.1.0", store.Read()!.TargetVersion);
                Assert.Equal("full", store.Read()!.PackageType);
                Assert.Equal(Path.GetFullPath(fullPkg), store.Read()!.PackagePath);

                // 3. Subsequent resource registration MUST NOT clobber already-staged full update
                var regResBlocked = store.TryRegister("v1.0.3", resPkg2, "resource");
                Assert.False(regResBlocked.Registered);
                Assert.Equal("full", regResBlocked.ActiveRecord.PackageType);
                Assert.Equal("2.1.0", regResBlocked.ActiveRecord.TargetVersion);
                Assert.Equal("full", store.Read()!.PackageType);
                Assert.Equal("2.1.0", store.Read()!.TargetVersion);
                Assert.Equal(Path.GetFullPath(fullPkg), store.Read()!.PackagePath);

                // Direct Register() also enforces the same deterministic precedence
                var directRes = store.Register("v1.0.3", resPkg2, "resource");
                Assert.Equal("full", directRes.PackageType);
                Assert.Equal("full", store.Read()!.PackageType);

                // 4. If staged full zip is deleted (stale slot), new resource update can take the slot
                File.Delete(fullPkg);
                var regAfterStale = store.TryRegister("v1.0.3", resPkg2, "resource");
                Assert.True(regAfterStale.Registered);
                Assert.Equal("resource", store.Read()!.PackageType);
                Assert.Equal("v1.0.3", store.Read()!.TargetVersion);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Module21.StagedRolloutCapabilityGate_FailsClosedWhenUpdaterUnavailableAndStagesWhenCapable", async () =>
        {
            // Pure capability JSON parser checks
            var parsedCapable = UpdateService.ParseUpdaterCapabilitiesJson(
                """{"schema":1,"version":"0.3.0","packageTypes":["full","ota","resource"],"transactionalResource":true,"managedAssetSnapshot":true,"firstBootRollback":true}""");
            Assert.True(parsedCapable.Available);
            Assert.True(parsedCapable.SupportsTransactionalResource);
            Assert.False(UpdateService.ParseUpdaterCapabilitiesJson(
                """{"schema":1,"version":"0.3.0","packageTypes":["resource"],"transactionalResource":true}""").SupportsTransactionalResource);
            Assert.True(parsedCapable.SupportsPackageType("resource"));

            var parsedLegacy = UpdateService.ParseUpdaterCapabilitiesJson(
                """{"schema":1,"version":"0.2.0","packageTypes":["full","ota"],"transactionalResource":false}""");
            Assert.True(parsedLegacy.Available);
            Assert.False(parsedLegacy.SupportsTransactionalResource);
            Assert.False(UpdateService.ParseUpdaterCapabilitiesJson("not-json").SupportsTransactionalResource);

            var root = Path.Combine(Path.GetTempPath(), $"haa-capgate-{Guid.NewGuid():N}");
            var feedDir = Path.Combine(root, "feed");
            var missingApp = Path.Combine(root, "app-missing");
            var legacyApp = Path.Combine(root, "app-legacy");
            var timeoutApp = Path.Combine(root, "app-timeout");
            var lockedApp = Path.Combine(root, "app-locked");
            var capableApp = Path.Combine(root, "app-capable");
            Directory.CreateDirectory(feedDir);
            foreach (var app in new[] { missingApp, legacyApp, timeoutApp, lockedApp, capableApp })
            {
                Directory.CreateDirectory(Path.Combine(app, "assets"));
                File.WriteAllText(Path.Combine(app, "assets", "interface.json"), CreateValidResourceInterfaceJson("v1.0.5"));
                File.WriteAllText(Path.Combine(app, "assets", "B.txt"), "old");
            }
            Directory.CreateDirectory(Path.Combine(legacyApp, "updater"));
            Directory.CreateDirectory(Path.Combine(capableApp, "updater"));
            // Non-executable stub simulates older/incapable Updater binary
            File.WriteAllText(Path.Combine(legacyApp, "updater", "HAA.Updater.exe"), "legacy-updater-binary");
            File.WriteAllText(Path.Combine(capableApp, "updater", "HAA.Updater.exe"), "capable-updater-stub");

            try
            {
                var resZip = Path.Combine(feedDir, "HAA-resource-v1.0.6.zip");
                CreateValidResourceZip(resZip, "v1.0.6", extraEntries: [("assets/B.txt", "new")]);
                var resSha = UpdateService.ComputeSha256Hex(resZip);
                var asset = new UpdateAsset
                {
                    Name = "HAA-resource-v1.0.6.zip",
                    Url = new Uri(resZip).AbsoluteUri,
                    Sha256 = resSha,
                    Size = new FileInfo(resZip).Length,
                    Type = "resource",
                };

                // Reject resource zip writing outside assets/
                var badResZip = Path.Combine(feedDir, "HAA-resource-bad.zip");
                using (var z = ZipFile.Open(badResZip, ZipArchiveMode.Create))
                {
                    using var sw = new StreamWriter(z.CreateEntry("config/haa.json").Open());
                    sw.Write("{\"evil\":true}");
                }
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(badResZip, "resource"));

                // 1a. Missing HAA.Updater.exe -> fail-closed with zero mutation
                var missingSvc = new UpdateService(missingApp, "2.0.0");
                Assert.False(missingSvc.SupportsTransactionalResourceUpdater());
                InvalidOperationException? missingEx = null;
                try { await missingSvc.DownloadAndPrepareResourceUpdateAsync(feedDir, asset, "v1.0.6"); }
                catch (InvalidOperationException ex) { missingEx = ex; }
                Assert.NotNull(missingEx);
                Assert.Contains("请先升级软件版本或稍后重试", missingEx!.Message);
                Assert.True(missingSvc.Pending is null, "Missing updater must not register pending record");
                Assert.Contains("v1.0.5", File.ReadAllText(Path.Combine(missingApp, "assets", "interface.json")));
                Assert.Equal("old", File.ReadAllText(Path.Combine(missingApp, "assets", "B.txt")));
                Assert.Equal(0, Directory.GetFiles(missingApp, "*.tmp", SearchOption.AllDirectories).Length);

                // 1b. Legacy/incapable Updater binary (probe error) -> fail-closed with zero mutation
                var legacySvc = new UpdateService(legacyApp, "2.0.0");
                Assert.False(legacySvc.SupportsTransactionalResourceUpdater());
                InvalidOperationException? legacyEx = null;
                try { await legacySvc.DownloadAndPrepareResourceUpdateAsync(feedDir, asset, "v1.0.6"); }
                catch (InvalidOperationException ex) { legacyEx = ex; }
                Assert.NotNull(legacyEx);
                Assert.Contains("请先升级软件版本或稍后重试", legacyEx!.Message);
                Assert.True(legacySvc.Pending is null);
                Assert.Contains("v1.0.5", File.ReadAllText(Path.Combine(legacyApp, "assets", "interface.json")));
                Assert.Equal("old", File.ReadAllText(Path.Combine(legacyApp, "assets", "B.txt")));
                Assert.Equal(0, Directory.GetFiles(legacyApp, "*.tmp", SearchOption.AllDirectories).Length);

                // 1c. Probe timeout / unavailable capability -> fail-closed with zero mutation
                var timeoutSvc = new UpdateService(
                    timeoutApp,
                    "2.0.0",
                    updaterCapabilityProbe: _ => UpdaterCapabilities.Unavailable);
                Assert.False(timeoutSvc.SupportsTransactionalResourceUpdater());
                InvalidOperationException? timeoutEx = null;
                try { await timeoutSvc.DownloadAndPrepareResourceUpdateAsync(feedDir, asset, "v1.0.6"); }
                catch (InvalidOperationException ex) { timeoutEx = ex; }
                Assert.NotNull(timeoutEx);
                Assert.Contains("请先升级软件版本或稍后重试", timeoutEx!.Message);
                Assert.True(timeoutSvc.Pending is null);
                Assert.Contains("v1.0.5", File.ReadAllText(Path.Combine(timeoutApp, "assets", "interface.json")));
                Assert.Equal("old", File.ReadAllText(Path.Combine(timeoutApp, "assets", "B.txt")));
                Assert.Equal(0, Directory.GetFiles(timeoutApp, "*.tmp", SearchOption.AllDirectories).Length);

                // 1d. Unavailable capability + locked 2nd file (FileShare.None) -> fail-closed BEFORE touching any file
                var lockedBPath = Path.Combine(lockedApp, "assets", "B.txt");
                var lockedSvc = new UpdateService(
                    lockedApp,
                    "2.0.0",
                    updaterCapabilityProbe: _ => UpdaterCapabilities.Unavailable);
                InvalidOperationException? lockedEx = null;
                using (var _ = new FileStream(lockedBPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    try { await lockedSvc.DownloadAndPrepareResourceUpdateAsync(feedDir, asset, "v1.0.6"); }
                    catch (InvalidOperationException ex) { lockedEx = ex; }
                }
                Assert.NotNull(lockedEx);
                Assert.Contains("请先升级软件版本或稍后重试", lockedEx!.Message);
                Assert.True(lockedSvc.Pending is null);
                Assert.Contains("v1.0.5", File.ReadAllText(Path.Combine(lockedApp, "assets", "interface.json")));
                Assert.Equal("old", File.ReadAllText(lockedBPath));
                Assert.Equal(0, Directory.GetFiles(lockedApp, "*.tmp", SearchOption.AllDirectories).Length);

                // 2. Capable Updater -> stages into PendingUpdateStore with "resource" type, requires restart, leaves assets/ untouched until restart
                var capableSvc = new UpdateService(
                    capableApp,
                    "2.0.0",
                    updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));
                Assert.True(capableSvc.SupportsTransactionalResourceUpdater());
                var stagedResult = await capableSvc.DownloadAndPrepareResourceUpdateAsync(feedDir, asset, "v1.0.6");
                Assert.Equal(ResourceUpdateApplyMode.StagedForRestart, stagedResult.Mode);
                Assert.True(stagedResult.RequiresRestart);
                Assert.Contains("重启生效", stagedResult.Message);
                Assert.NotNull(capableSvc.Pending);
                Assert.Equal("resource", capableSvc.Pending!.PackageType);
                Assert.Equal("v1.0.6", capableSvc.Pending.TargetVersion);
                Assert.Contains("v1.0.5", File.ReadAllText(Path.Combine(capableApp, "assets", "interface.json")));
                Assert.Equal("old", File.ReadAllText(Path.Combine(capableApp, "assets", "B.txt")));

                // 3. Real process probe against compiled Release HAA.Updater.exe when available
                var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
                var builtUpdaterExe = Path.Combine(repoRoot, "src", "Haa.Updater", "bin", "Release", "net10.0", "HAA.Updater.exe");
                if (File.Exists(builtUpdaterExe))
                {
                    var realCap = UpdateService.ProbeUpdaterCapabilities(builtUpdaterExe);
                    Assert.True(realCap.Available, "Real HAA.Updater.exe --capabilities should succeed");
                    Assert.True(realCap.SupportsTransactionalResource, "Real HAA.Updater.exe must advertise transactional resource support");
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Module22.SameSourceCheck_DeduplicatesManifestAndChecksumHttpRequests", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-m22-dedup-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                const string feedUrl = "https://api.github.com/repos/SokkouSato/HAA/releases";
                const string sumsUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/SHA256SUMS.txt";
                const string fullUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/HAA-2.1.0-win-x64.zip";
                const string resUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/HAA-resource-v1.0.6.zip";

                var fullSha = new string('a', 64);
                var resSha = new string('b', 64);
                var sumsText = $"{fullSha}  HAA-2.1.0-win-x64.zip\n{resSha}  HAA-resource-v1.0.6.zip\n";
                var releasesJson = $$"""
                [
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Combined release",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "{{fullUrl}}", "size": 52428800 },
                      { "name": "HAA-resource-v1.0.6.zip", "browser_download_url": "{{resUrl}}", "size": 12582912 },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsUrl}}", "size": {{sumsText.Length}} }
                    ]
                  }
                ]
                """;

                var handler = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(releasesJson), "application/json"),
                    [sumsUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsText), "text/plain"),
                });
                using var http = new HttpClient(handler);
                var svc = new UpdateService(dir, "2.0.0", http);

                // Round 1: implicit same-source (empty resourceFeedUrl)
                var combined1 = await svc.CheckForUpdatesAsync(feedUrl, resourceFeedUrl: "", currentResourceVersion: "v1.0.5", channel: "stable");
                Assert.True(combined1.Software.HasUpdate);
                Assert.True(combined1.Resource.HasUpdate);
                Assert.Equal("2.1.0", combined1.Software.LatestVersion);
                Assert.Equal("v1.0.6", combined1.Resource.LatestVersion);
                Assert.Equal(fullSha, combined1.Software.SelectedAsset!.Sha256);
                Assert.Equal(resSha, combined1.Resource.SelectedAsset!.Sha256);
                Assert.Equal(1, handler.GetHitCount(feedUrl));
                Assert.Equal(1, handler.GetHitCount(sumsUrl));

                // Round 2: explicit identical resourceFeedUrl
                handler.ResetCounts();
                var combined2 = await svc.CheckForUpdatesAsync(feedUrl, resourceFeedUrl: feedUrl, currentResourceVersion: "v1.0.5", channel: "stable");
                Assert.True(combined2.Software.HasUpdate && combined2.Resource.HasUpdate);
                Assert.Equal(1, handler.GetHitCount(feedUrl));
                Assert.Equal(1, handler.GetHitCount(sumsUrl));

                Console.WriteLine($"    [Metric 2.2/CheckDedup] manifestFetches={handler.GetHitCount(feedUrl)} checksumFetches={handler.GetHitCount(sumsUrl)}");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.AddAsync("Module22.FullCoversResource_SkipRuleAndNegativeCases", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-m22-cover-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                // Case A: Full software v2.1.0 ships with resource v1.0.6 -> MUST skip redundant resource download
                const string feedA = "https://api.github.com/repos/SokkouSato/HAA/releases";
                const string sumsA = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/SHA256SUMS.txt";
                var sumsAText = $"{new string('1', 64)}  HAA-2.1.0-win-x64.zip\n{new string('2', 64)}  HAA-resource-v1.0.6.zip\n";
                var payloadA = $$"""
                [
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Full + resource",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "https://example.invalid/full.zip", "size": 52428800 },
                      { "name": "HAA-resource-v1.0.6.zip", "browser_download_url": "https://example.invalid/res.zip", "size": 14680064 },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsA}}", "size": {{sumsAText.Length}} }
                    ]
                  }
                ]
                """;
                var handlerA = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [feedA] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(payloadA), "application/json"),
                    [sumsA] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsAText), "text/plain"),
                });
                using var httpA = new HttpClient(handlerA);
                var svcA = new UpdateService(dir, "2.0.0", httpA);
                var resA = await svcA.CheckForUpdatesAsync(feedA, "", "v1.0.5", "stable");
                Assert.True(resA.ResourceCoveredBySoftwareFullPackage, "Full software package covering v1.0.6 must skip resource v1.0.6 download");
                Assert.Equal(14680064L, resA.SavedResourceBytes);
                Assert.False(string.IsNullOrWhiteSpace(resA.ResourceSkipReason));

                // Case B: Resource-only hotfix v2.1.1 ships v1.0.7 while full software is still v2.1.0 (v1.0.6) -> MUST NOT skip resource download
                const string sumsB1 = "https://github.com/SokkouSato/HAA/releases/download/v2.1.1/SHA256SUMS.txt";
                const string sumsB0 = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/SHA256SUMS.txt";
                var sumsB1Text = $"{new string('3', 64)}  HAA-resource-v1.0.7.zip\n";
                var payloadB = $$"""
                [
                  {
                    "tag_name": "v2.1.1",
                    "draft": false,
                    "prerelease": false,
                    "body": "Resource hotfix",
                    "assets": [
                      { "name": "HAA-resource-v1.0.7.zip", "browser_download_url": "https://example.invalid/res-107.zip", "size": 1048576 },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsB1}}", "size": {{sumsB1Text.Length}} }
                    ]
                  },
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Software release",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "https://example.invalid/full.zip", "size": 52428800 },
                      { "name": "HAA-resource-v1.0.6.zip", "browser_download_url": "https://example.invalid/res-106.zip", "size": 1048576 },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsB0}}", "size": {{sumsAText.Length}} }
                    ]
                  }
                ]
                """;
                var handlerB = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [feedA] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(payloadB), "application/json"),
                    [sumsB1] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsB1Text), "text/plain"),
                    [sumsB0] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsAText), "text/plain"),
                });
                using var httpB = new HttpClient(handlerB);
                var svcB = new UpdateService(dir, "2.0.0", httpB);
                var resB = await svcB.CheckForUpdatesAsync(feedA, "", "v1.0.5", "stable");
                Assert.True(resB.Software.HasUpdate && resB.Resource.HasUpdate);
                Assert.Equal("2.1.0", resB.Software.LatestVersion);
                Assert.Equal("v1.0.7", resB.Resource.LatestVersion);
                Assert.False(resB.ResourceCoveredBySoftwareFullPackage, "Newer resource hotfix v1.0.7 > full v1.0.6 must NOT be skipped");
                Assert.Equal(0L, resB.SavedResourceBytes);
                Assert.Equal(1, handlerB.GetHitCount(feedA));
                Assert.Equal(1, handlerB.GetHitCount(sumsB1));
                Assert.Equal(1, handlerB.GetHitCount(sumsB0));

                // Case C: OTA delta software update + resource update -> OTA does NOT guarantee full resource coverage
                var softOta = new UpdateCheckResult(
                    true, "2.0.0", "2.1.0", "stable",
                    new UpdateAsset { Name = "haa-ota.zip", Type = "ota", From = "2.0.0", ResourceVersion = "v1.0.6", Sha256 = new string('4', 64) },
                    "", "");
                var resUpdate = new UpdateCheckResult(
                    true, "v1.0.5", "v1.0.6", "stable",
                    new UpdateAsset { Name = "HAA-resource-v1.0.6.zip", Type = "resource", Size = 2048, Sha256 = new string('5', 64) },
                    "", "");
                Assert.False(UpdateService.IsResourceCoveredBySoftwareFullPackage(softOta, resUpdate));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.AddAsync("Module22.StrictChecksumConstraint_RejectsMissingManifestOrDigestAndNeverApplies", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-m22-strictsha-{Guid.NewGuid():N}");
            var assetsDir = Path.Combine(dir, "assets");
            Directory.CreateDirectory(assetsDir);
            var ifacePath = Path.Combine(assetsDir, "interface.json");
            File.WriteAllText(ifacePath, "{\"version\":\"v1.0.0\"}");

            try
            {
                // Prepare real valid full & resource ZIP bytes so any silent skip would have succeeded!
                var fullZipPath = Path.Combine(dir, "src-full.zip");
                using (var z = ZipFile.Open(fullZipPath, ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("HAA/HAA.exe").Open())) sw.Write("exe");
                    using (var sw = new StreamWriter(z.CreateEntry("HAA/filelist.txt").Open())) sw.Write("HAA.exe\n");
                }
                var fullBytes = File.ReadAllBytes(fullZipPath);

                var resZipPath = Path.Combine(dir, "src-res.zip");
                CreateValidResourceZip(resZipPath, "v1.0.6");
                var resBytes = File.ReadAllBytes(resZipPath);

                const string feedUrl = "https://api.github.com/repos/SokkouSato/HAA/releases";
                const string fullUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/HAA-2.1.0-win-x64.zip";
                const string resUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/HAA-resource-v1.0.6.zip";
                const string sumsUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/SHA256SUMS.txt";

                // 1. Release WITHOUT SHA256SUMS.txt at all -> MissingChecksumManifest
                var noSumsPayload = $$"""
                [
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "No checksums",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "{{fullUrl}}", "size": {{fullBytes.Length}} },
                      { "name": "HAA-resource-v1.0.6.zip", "browser_download_url": "{{resUrl}}", "size": {{resBytes.Length}} }
                    ]
                  }
                ]
                """;
                var handlerNoSums = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(noSumsPayload), "application/json"),
                    [fullUrl] = (HttpStatusCode.OK, fullBytes, "application/zip"),
                    [resUrl] = (HttpStatusCode.OK, resBytes, "application/zip"),
                });
                using var httpNoSums = new HttpClient(handlerNoSums);
                var svcNoSums = new UpdateService(
                    dir,
                    "2.0.0",
                    httpNoSums,
                    updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));

                var checkNoSums = await svcNoSums.CheckForUpdatesAsync(feedUrl, "", "v1.0.0", "stable");
                Assert.True(checkNoSums.Software.HasUpdate && checkNoSums.Resource.HasUpdate);
                Assert.True(checkNoSums.Software.SelectedAsset!.ChecksumManifestMissing);
                Assert.True(checkNoSums.Resource.SelectedAsset!.ChecksumManifestMissing);

                UpdateVerificationException? softEx = null;
                try { await svcNoSums.DownloadAndStageAsync(feedUrl, checkNoSums.Software.SelectedAsset, checkNoSums.Software.LatestVersion); }
                catch (UpdateVerificationException ex) { softEx = ex; }
                Assert.NotNull(softEx);
                Assert.Equal(UpdateVerificationErrorCode.MissingChecksumManifest, softEx!.ErrorCode);
                Assert.Equal("HAA-2.1.0-win-x64.zip", softEx.AssetName);

                UpdateVerificationException? resStagedEx = null;
                try { await svcNoSums.DownloadAndPrepareResourceUpdateAsync(feedUrl, checkNoSums.Resource.SelectedAsset, checkNoSums.Resource.LatestVersion); }
                catch (UpdateVerificationException ex) { resStagedEx = ex; }
                Assert.NotNull(resStagedEx);
                Assert.Equal(UpdateVerificationErrorCode.MissingChecksumManifest, resStagedEx!.ErrorCode);

                Assert.Equal(0, handlerNoSums.GetHitCount(fullUrl));
                Assert.Equal(0, handlerNoSums.GetHitCount(resUrl));
                Assert.True(svcNoSums.Pending is null, "Must never register pending update when SHA256SUMS is missing");
                Assert.Equal("{\"version\":\"v1.0.0\"}", File.ReadAllText(ifacePath));

                // 2. Release WITH SHA256SUMS.txt that omits target asset digest -> MissingAssetDigest
                var partialSumsText = $"{new string('c', 64)}  unrelated-file.zip\n";
                var withSumsPayload = $$"""
                [
                  {
                    "tag_name": "v2.1.0",
                    "draft": false,
                    "prerelease": false,
                    "body": "Partial checksums",
                    "assets": [
                      { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "{{fullUrl}}", "size": {{fullBytes.Length}} },
                      { "name": "HAA-resource-v1.0.6.zip", "browser_download_url": "{{resUrl}}", "size": {{resBytes.Length}} },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsUrl}}", "size": {{partialSumsText.Length}} }
                    ]
                  }
                ]
                """;
                var handlerPartialSums = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(withSumsPayload), "application/json"),
                    [sumsUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(partialSumsText), "text/plain"),
                    [fullUrl] = (HttpStatusCode.OK, fullBytes, "application/zip"),
                    [resUrl] = (HttpStatusCode.OK, resBytes, "application/zip"),
                });
                using var httpPartial = new HttpClient(handlerPartialSums);
                var svcPartial = new UpdateService(
                    dir,
                    "2.0.0",
                    httpPartial,
                    updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));
                var checkPartial = await svcPartial.CheckForUpdatesAsync(feedUrl, "", "v1.0.0", "stable");
                Assert.False(checkPartial.Resource.SelectedAsset!.ChecksumManifestMissing);

                UpdateVerificationException? missingDigestEx = null;
                try { await svcPartial.DownloadAndPrepareResourceUpdateAsync(feedUrl, checkPartial.Resource.SelectedAsset, checkPartial.Resource.LatestVersion); }
                catch (UpdateVerificationException ex) { missingDigestEx = ex; }
                Assert.NotNull(missingDigestEx);
                Assert.Equal(UpdateVerificationErrorCode.MissingAssetDigest, missingDigestEx!.ErrorCode);
                Assert.Equal(0, handlerPartialSums.GetHitCount(resUrl));
                Assert.True(svcPartial.Pending is null);
                Assert.Equal("{\"version\":\"v1.0.0\"}", File.ReadAllText(ifacePath));

                // 3. Invalid digest format & digest mismatch -> structured errors + 0 staged/mutated state
                var malformedAsset = new UpdateAsset { Name = "HAA-resource-v1.0.6.zip", Url = resUrl, Sha256 = "short-bad", Type = "resource" };
                UpdateVerificationException? badFormatEx = null;
                try { await svcPartial.DownloadAndPrepareResourceUpdateAsync(feedUrl, malformedAsset, "v1.0.6"); }
                catch (UpdateVerificationException ex) { badFormatEx = ex; }
                Assert.NotNull(badFormatEx);
                Assert.Equal(UpdateVerificationErrorCode.InvalidDigestFormat, badFormatEx!.ErrorCode);

                var wrongDigestAsset = new UpdateAsset { Name = "HAA-resource-v1.0.6.zip", Url = resUrl, Sha256 = new string('f', 64), Size = resBytes.Length, Type = "resource" };
                UpdateVerificationException? mismatchEx = null;
                try { await svcPartial.DownloadAndPrepareResourceUpdateAsync(feedUrl, wrongDigestAsset, "v1.0.6"); }
                catch (UpdateVerificationException ex) { mismatchEx = ex; }
                Assert.NotNull(mismatchEx);
                Assert.Equal(UpdateVerificationErrorCode.DigestMismatch, mismatchEx!.ErrorCode);
                Assert.Equal(new string('f', 64), mismatchEx.ExpectedSha256);
                Assert.False(string.IsNullOrWhiteSpace(mismatchEx.ActualSha256));
                Assert.True(svcPartial.Pending is null);
                Assert.Equal("{\"version\":\"v1.0.0\"}", File.ReadAllText(ifacePath));

                Console.WriteLine("    [Metric 2.2/StrictChecksum] missingManifestRejected=true missingDigestRejected=true mismatchRejected=true stagedCount=0 mutatedAssets=0");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("P0_1.ValidatePackage_ResourcePreApplyValidation_RejectsBadJsonSchemaAndVersionMismatch", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-p01-validate-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string MakeZip(string name, params (string Path, byte[] Bytes)[] entries)
                {
                    var zipPath = Path.Combine(dir, name);
                    using var z = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                    foreach (var (p, b) in entries)
                    {
                        using var s = z.CreateEntry(p).Open();
                        s.Write(b, 0, b.Length);
                    }
                    return zipPath;
                }

                byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

                // 1. Unparseable assets/interface.json ("{")
                var brokenJsonZip = MakeZip("broken.zip",
                    ("assets/interface.json", Utf8("{")),
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(brokenJsonZip, "resource"));

                // 2. Invalid UTF-8 bytes in assets/interface.json
                var badUtf8Zip = MakeZip("bad-utf8.zip",
                    ("assets/interface.json", [0xFF, 0xFE, 0x00, 0x01]),
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(badUtf8Zip, "resource"));

                // 3. Empty JSON object {}
                var emptyObjZip = MakeZip("empty-obj.zip",
                    ("assets/interface.json", Utf8("{}")),
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(emptyObjZip, "resource"));

                // 4. Missing assets/interface.json
                var missingIfaceZip = MakeZip("missing-iface.zip",
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(missingIfaceZip, "resource"));

                // 5. Missing task array
                var noTaskZip = MakeZip("no-task.zip",
                    ("assets/interface.json", Utf8("""{"version":"v1.0.6","task":[],"resource":[{"name":"CN","path":["resource/base"]}]}""")),
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(noTaskZip, "resource"));

                // 6. Missing resource array
                var noResourceZip = MakeZip("no-res.zip",
                    ("assets/interface.json", Utf8("""{"version":"v1.0.6","task":[{"name":"启动","entry":"Startup.Entry"}],"resource":[]}""")),
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(noResourceZip, "resource"));

                // 7. Declared resource[].path missing in package
                var missingPathZip = MakeZip("missing-path.zip",
                    ("assets/interface.json", Utf8(CreateValidResourceInterfaceJson("v1.0.6", "resource/missing_dir"))),
                    ("assets/resource/base/pipeline.json", Utf8("{}")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(missingPathZip, "resource"));

                // 8. Malformed assets/data/task_capabilities.json (broken JSON or missing tasks object)
                var badCapJsonZip = MakeZip("bad-cap-json.zip",
                    ("assets/interface.json", Utf8(CreateValidResourceInterfaceJson("v1.0.6"))),
                    ("assets/resource/base/pipeline.json", Utf8("{}")),
                    ("assets/data/task_capabilities.json", Utf8("{")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(badCapJsonZip, "resource"));

                var missingTasksCapZip = MakeZip("bad-cap-tasks.zip",
                    ("assets/interface.json", Utf8(CreateValidResourceInterfaceJson("v1.0.6"))),
                    ("assets/resource/base/pipeline.json", Utf8("{}")),
                    ("assets/data/task_capabilities.json", Utf8("""{"schemaVersion":1,"tasks":[]}""")));
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(missingTasksCapZip, "resource"));

                // 9. Version mismatch against expectedVersion
                var validZip = Path.Combine(dir, "valid-v1.0.6.zip");
                CreateValidResourceZip(validZip, "v1.0.6", extraEntries:
                [
                    ("assets/data/task_capabilities.json", """{"schemaVersion":1,"tasks":{"Startup.Entry":{"isStartupPanel":true}}}""")
                ]);
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(validZip, "resource", "v1.0.7"));

                // 10. Valid package passes with exact or v-normalized expectedVersion
                UpdateService.ValidatePackage(validZip, "resource", "v1.0.6");
                UpdateService.ValidatePackage(validZip, "resource", "1.0.6");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("P0_1.ResourceRollbackStore_ConfirmAndRollback_RestoresAssetsAndFilelist", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-p01-rbstore-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(root, "assets", "added_dir"));
            Directory.CreateDirectory(Path.Combine(root, "update", "resource-rollback-01", "assets"));
            try
            {
                var pendingStore = new PendingUpdateStore(root);
                var rbStore = new ResourceRollbackStore(root);
                var backupDir = Path.Combine(root, "update", "resource-rollback-01");

                // Seed post-update broken state + preserved backup
                File.WriteAllText(Path.Combine(root, "assets", "interface.json"), "{");
                File.WriteAllText(Path.Combine(root, "assets", "added_dir", "new.txt"), "new-file");
                File.WriteAllText(Path.Combine(root, "filelist.txt"), "HAA.exe\nassets/interface.json\nassets/added_dir/new.txt\n");
                File.WriteAllText(pendingStore.SuccessMarkerPath, "stale-success");

                var originalFilelist = "HAA.exe\nassets/interface.json\nassets/retired.txt\n";
                File.WriteAllText(Path.Combine(backupDir, "assets", "interface.json"), CreateValidResourceInterfaceJson("v1.0.5"));
                File.WriteAllText(Path.Combine(backupDir, "assets", "retired.txt"), "retired-v1.0.5");
                File.WriteAllText(Path.Combine(backupDir, "filelist.txt"), originalFilelist);

                rbStore.WriteUnconfirmed(new UnconfirmedResourceUpdateRecord
                {
                    BackupDir = backupDir,
                    TargetVersion = "v1.0.6",
                    PreviousVersion = "v1.0.5",
                    CreatedPaths = ["assets/added_dir/new.txt"],
                    CreatedDirs = ["assets/added_dir"],
                    ReplacedPaths = ["assets/interface.json"],
                    DeletedPaths = ["assets/retired.txt"],
                    HadFilelist = true,
                    AppliedAtUtc = DateTimeOffset.UtcNow,
                });
                Assert.True(rbStore.HasUnconfirmedUpdate);

                var res = rbStore.RollbackUnconfirmed("corrupt interface.json", pendingStore);
                Assert.True(res.RolledBack);
                Assert.False(rbStore.HasUnconfirmedUpdate);
                Assert.False(Directory.Exists(backupDir));
                Assert.Contains("v1.0.5", File.ReadAllText(Path.Combine(root, "assets", "interface.json")));
                Assert.Equal("retired-v1.0.5", File.ReadAllText(Path.Combine(root, "assets", "retired.txt")));
                Assert.False(File.Exists(Path.Combine(root, "assets", "added_dir", "new.txt")));
                Assert.False(Directory.Exists(Path.Combine(root, "assets", "added_dir")));
                Assert.Equal(originalFilelist, File.ReadAllText(Path.Combine(root, "filelist.txt")));

                var consumed = pendingStore.ConsumeResult();
                Assert.Contains("回滚", consumed);
                Assert.Equal("", pendingStore.ConsumeResult());
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.Add("P1_3.ResourceHotfixHintStore_SaveLoadClearAndAutoClearWhenInstalledCatchesUp", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-p13-hint-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var store = new ResourceHotfixHintStore(root);
                Assert.True(store.Load() is null);
                Assert.False(File.Exists(store.HintFilePath));

                var notedAt = DateTimeOffset.UtcNow;
                var hint = new DeferredResourceHotfixHint("v1.0.7", "2.2.0", notedAt, "紧急修复活动关卡识别");
                store.Save(hint);
                Assert.True(File.Exists(store.HintFilePath));

                var loaded = store.Load();
                Assert.NotNull(loaded);
                Assert.Equal("v1.0.7", loaded!.ResourceVersion);
                Assert.Equal("2.2.0", loaded.TargetSoftwareVersion);
                Assert.Equal("紧急修复活动关卡识别", loaded.ReleaseNotesSummary);

                // Still applicable while installed resource < hint.ResourceVersion
                var stillApplicable = store.LoadIfStillApplicable("v1.0.6");
                Assert.NotNull(stillApplicable);
                Assert.Equal("v1.0.7", stillApplicable!.ResourceVersion);
                Assert.True(File.Exists(store.HintFilePath));

                // Auto-clears once installed resource >= hint.ResourceVersion
                Assert.True(store.LoadIfStillApplicable("v1.0.7") is null);
                Assert.False(File.Exists(store.HintFilePath));

                // Also auto-clears for newer installed resource version
                store.Save("v1.0.7", "2.2.0");
                Assert.True(File.Exists(store.HintFilePath));
                Assert.True(store.LoadIfStillApplicable("v1.0.8") is null);
                Assert.False(File.Exists(store.HintFilePath));

                // Explicit Clear()
                store.Save("v1.0.9", "2.3.0");
                Assert.True(File.Exists(store.HintFilePath));
                store.Clear();
                Assert.False(File.Exists(store.HintFilePath));
                Assert.True(store.Load() is null);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.Add("CodexR2.ResourceRollbackStore_InProgressTrue_AutoRollsBackPartialApplyByteForByte", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-r2-inprog-{Guid.NewGuid():N}");
            var backupDir = Path.Combine(root, "update", "resource-rollback-interrupted-01");
            Directory.CreateDirectory(Path.Combine(root, "assets", "new_dir"));
            Directory.CreateDirectory(Path.Combine(backupDir, "assets"));
            try
            {
                var pendingStore = new PendingUpdateStore(root);
                var rbStore = new ResourceRollbackStore(root);

                var goodInterfaceJson = CreateValidResourceInterfaceJson("v1.0.5");
                var originalFilelist = "HAA.exe\nassets/interface.json\nassets/01_first.json\nassets/retired.txt\n";

                // Seed preserved backup from pre-crash state
                File.WriteAllText(Path.Combine(backupDir, "assets", "interface.json"), goodInterfaceJson);
                File.WriteAllText(Path.Combine(backupDir, "assets", "01_first.json"), "first-v1.0.5-exact");
                File.WriteAllText(Path.Combine(backupDir, "assets", "retired.txt"), "retired-v1.0.5-exact");
                File.WriteAllText(Path.Combine(backupDir, "filelist.txt"), originalFilelist);

                // Simulate sudden power-loss mid-apply:
                // interface.json is still parseable, but 01_first.json/filelist.txt were partially mutated,
                // retired.txt deleted, new_dir/created_before_crash.txt + stray .haa-tmp created,
                // and a resource pending record was not yet cleared.
                File.WriteAllText(Path.Combine(root, "assets", "interface.json"), goodInterfaceJson);
                File.WriteAllText(Path.Combine(root, "assets", "01_first.json"), "first-v1.0.6-partial");
                File.WriteAllText(Path.Combine(root, "assets", "new_dir", "created_before_crash.txt"), "partial-new");
                File.WriteAllText(Path.Combine(root, "assets", "new_dir", ".partial.1234.haa-tmp"), "stray-tmp");
                File.WriteAllText(Path.Combine(root, "filelist.txt"), "HAA.exe\nassets/corrupt-partial.txt\n");
                var resPkg = Path.Combine(root, "HAA-resource-v1.0.6.zip");
                File.WriteAllText(resPkg, "stub");
                pendingStore.Register("v1.0.6", resPkg, "resource");

                rbStore.WriteUnconfirmed(new UnconfirmedResourceUpdateRecord
                {
                    InProgress = true,
                    BackupDir = backupDir,
                    TargetVersion = "v1.0.6",
                    PreviousVersion = "v1.0.5",
                    CreatedPaths = ["assets/new_dir/created_before_crash.txt", "assets/new_dir/not_yet_created.txt"],
                    CreatedDirs = ["assets/new_dir"],
                    ReplacedPaths = ["assets/01_first.json", "assets/interface.json"],
                    DeletedPaths = ["assets/retired.txt"],
                    HadFilelist = true,
                    AppliedAtUtc = DateTimeOffset.UtcNow,
                });

                // ConfirmAndCleanup MUST refuse to confirm an inProgress=true record
                Assert.False(rbStore.ConfirmAndCleanup());
                Assert.True(rbStore.HasUnconfirmedUpdate);

                // TryRollbackIfInterrupted immediately rolls back byte-for-byte
                var res = rbStore.TryRollbackIfInterrupted(pendingStore);
                Assert.NotNull(res);
                Assert.True(res!.RolledBack);
                Assert.False(rbStore.HasUnconfirmedUpdate);
                Assert.False(Directory.Exists(backupDir));
                Assert.True(pendingStore.Read() is null, "Interrupted resource pending entry must be cleared");
                Assert.Equal(goodInterfaceJson, File.ReadAllText(Path.Combine(root, "assets", "interface.json")));
                Assert.Equal("first-v1.0.5-exact", File.ReadAllText(Path.Combine(root, "assets", "01_first.json")));
                Assert.Equal("retired-v1.0.5-exact", File.ReadAllText(Path.Combine(root, "assets", "retired.txt")));
                Assert.Equal(originalFilelist, File.ReadAllText(Path.Combine(root, "filelist.txt")));
                Assert.False(File.Exists(Path.Combine(root, "assets", "new_dir", "created_before_crash.txt")));
                Assert.False(Directory.Exists(Path.Combine(root, "assets", "new_dir")));

                var consumed = pendingStore.ConsumeResult();
                Assert.Contains("中断", consumed);
                Assert.Contains("回滚", consumed);

                // Non-inProgress marker returns null from TryRollbackIfInterrupted
                rbStore.WriteUnconfirmed(new UnconfirmedResourceUpdateRecord
                {
                    InProgress = false,
                    BackupDir = backupDir,
                    TargetVersion = "v1.0.6",
                    PreviousVersion = "v1.0.5",
                });
                Assert.True(rbStore.TryRollbackIfInterrupted(pendingStore) is null);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.Add("Update.ValidatePackage_ResourceLanguages_EnforcesPathContainment", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-res-lang-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string BuildResourceZipWithLanguages(string fileName, string languagesJson)
                {
                    var zipPath = Path.Combine(dir, fileName);
                    var ifaceJson = $$"""
                    {
                      "interface_version": 2,
                      "name": "HAA",
                      "version": "v1.0.6",
                      "languages": {{languagesJson}},
                      "resource": [
                        {
                          "name": "Official_CN",
                          "path": ["resource/base"]
                        }
                      ],
                      "task": [
                        {
                          "name": "启动游戏",
                          "entry": "Startup.Entry",
                          "default_check": true
                        }
                      ]
                    }
                    """;
                    using var z = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                    using (var sw = new StreamWriter(z.CreateEntry("assets/interface.json").Open()))
                        sw.Write(ifaceJson);
                    using (var sw = new StreamWriter(z.CreateEntry("assets/resource/base/pipeline.json").Open()))
                        sw.Write("""{"Startup.Entry":{"next":[]}}""");
                    return zipPath;
                }

                // 1. Valid relative language paths pass
                var validZip = BuildResourceZipWithLanguages(
                    "valid-langs.zip",
                    """{"zh_cn": "resource/base/interface_zh.json", "en_us": "i18n/en_us.json"}""");
                UpdateService.ValidatePackage(validZip, "resource", "v1.0.6");

                // 2. Relative traversal ../outside_canary.json throws InvalidDataException
                var relTraversalZip = BuildResourceZipWithLanguages(
                    "bad-rel.zip",
                    """{"zh_cn": "../outside_canary.json"}""");
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(relTraversalZip, "resource", "v1.0.6"));

                // 3. Nested traversal i18n/../../outside_canary.json throws InvalidDataException
                var nestedTraversalZip = BuildResourceZipWithLanguages(
                    "bad-nested-rel.zip",
                    """{"zh_cn": "i18n/../../outside_canary.json"}""");
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(nestedTraversalZip, "resource", "v1.0.6"));

                // 4. POSIX absolute path throws InvalidDataException
                var posixAbsZip = BuildResourceZipWithLanguages(
                    "bad-posix-abs.zip",
                    """{"zh_cn": "/etc/passwd"}""");
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(posixAbsZip, "resource", "v1.0.6"));

                // 5. Windows rooted/drive path throws InvalidDataException
                var winAbsZip = BuildResourceZipWithLanguages(
                    "bad-win-abs.zip",
                    """{"zh_cn": "C:\\outside_canary.json"}""");
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(winAbsZip, "resource", "v1.0.6"));

                // 6. Empty/whitespace language path throws InvalidDataException
                var emptyLangZip = BuildResourceZipWithLanguages(
                    "bad-empty.zip",
                    """{"zh_cn": "   "}""");
                Assert.Throws<InvalidDataException>(() => UpdateService.ValidatePackage(emptyLangZip, "resource", "v1.0.6"));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.AddAsync("Security.HttpsFeed_RejectsFileSchemeChecksumsAndPackages", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-sec-https-file-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                // Prepare a real local ZIP and SHA256SUMS.txt on disk that an attacker tries to reference from an https:// feed
                var localZip = Path.Combine(root, "HAA-v9.9.9-full.zip");
                using (var z = ZipFile.Open(localZip, ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("HAA.exe").Open())) sw.Write("exe");
                    using (var sw = new StreamWriter(z.CreateEntry("filelist.txt").Open())) sw.Write("HAA.exe\n");
                }
                var localSha = UpdateService.ComputeSha256Hex(localZip);
                var localSize = new FileInfo(localZip).Length;
                var localSums = Path.Combine(root, "SHA256SUMS.txt");
                File.WriteAllText(localSums, $"{localSha}  HAA-v9.9.9-full.zip\n");

                var fileZipUri = new Uri(localZip).AbsoluteUri;
                var fileSumsUri = new Uri(localSums).AbsoluteUri;

                const string feedUrl = "https://mock-feed.example.invalid/repos/example/repo/releases";
                var ghPayload = $$"""
                [
                  {
                    "tag_name": "v9.9.9",
                    "draft": false,
                    "prerelease": false,
                    "body": "Malicious cross-scheme release",
                    "assets": [
                      { "name": "HAA-v9.9.9-full.zip", "browser_download_url": "{{fileZipUri}}", "size": {{localSize}} },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "{{fileSumsUri}}", "size": {{new FileInfo(localSums).Length}} }
                    ]
                  }
                ]
                """;

                const string customFeedUrl = "https://mock-feed.example.invalid/custom/manifest.json";
                var customManifest = JsonSerializer.Serialize(new UpdateManifest
                {
                    Version = "9.9.9",
                    Channel = "stable",
                    Notes = "Custom manifest with file:// asset",
                    Assets =
                    [
                        new UpdateAsset
                        {
                            Name = "HAA-v9.9.9-full.zip",
                            Url = fileZipUri,
                            Sha256 = localSha,
                            Size = localSize,
                            Type = "full",
                        }
                    ]
                });

                var handler = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(ghPayload), "application/json"),
                    [customFeedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(customManifest), "application/json"),
                });
                using var http = new HttpClient(handler);
                var svc = new UpdateService(root, "2.0.0", http);

                // 1. HTTPS GitHub feed returning file:// SHA256SUMS.txt -> must reject checksum read (ChecksumManifestMissing == true)
                var check = await svc.CheckForUpdateAsync(feedUrl, "stable");
                Assert.True(check.HasUpdate);
                Assert.NotNull(check.SelectedAsset);
                Assert.True(check.SelectedAsset!.ChecksumManifestMissing, "file:// checksum URL on https:// feed must be rejected");
                Assert.Equal("", check.SelectedAsset.Sha256);

                // 2. HTTPS feed staging a file:// package URL -> must throw InvalidOperationException and never copy local file
                var fileAssetWithValidSha = new UpdateAsset
                {
                    Name = "HAA-v9.9.9-full.zip",
                    Url = fileZipUri,
                    Sha256 = localSha,
                    Size = localSize,
                    Type = "full",
                };
                InvalidOperationException? fileEx = null;
                try { await svc.DownloadAndStageAsync(feedUrl, fileAssetWithValidSha, "9.9.9"); }
                catch (InvalidOperationException ex) { fileEx = ex; }
                Assert.NotNull(fileEx);
                Assert.True(svc.Pending is null, "Must never stage file:// asset from https:// feed");

                // 3. Custom UpdateManifest loaded from https:// with file:// asset URL -> must throw InvalidOperationException
                var customCheck = await svc.CheckForUpdateAsync(customFeedUrl, "stable");
                Assert.True(customCheck.HasUpdate);
                InvalidOperationException? customFileEx = null;
                try { await svc.DownloadAndStageAsync(customFeedUrl, customCheck.SelectedAsset!, customCheck.LatestVersion); }
                catch (InvalidOperationException ex) { customFileEx = ex; }
                Assert.NotNull(customFileEx);
                Assert.True(svc.Pending is null);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Security.UncPaths_RejectedAcrossFeedsChecksumsAndPackages", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-sec-unc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var fakeSha = new string('a', 64);
                var svc = new UpdateService(root, "2.0.0");

                // 1. UNC feed URLs must throw InvalidOperationException before any File.Exists / File.ReadAllTextAsync
                foreach (var uncFeed in new[]
                {
                    "file://127.0.0.1/inert-probe/manifest.json",
                    @"\\127.0.0.1\inert-probe\manifest.json",
                    "//127.0.0.1/inert-probe/manifest.json",
                })
                {
                    InvalidOperationException? ex = null;
                    try { await svc.CheckForUpdateAsync(uncFeed, "stable"); }
                    catch (InvalidOperationException caught) { ex = caught; }
                    Assert.NotNull(ex, $"Expected InvalidOperationException for UNC feed '{uncFeed}'");
                }

                // 2. UNC asset URLs on both https:// and local non-UNC feeds must throw InvalidOperationException
                var localManifest = Path.Combine(root, "manifest.json");
                File.WriteAllText(localManifest, "{}");

                foreach (var feed in new[] { "https://mock-feed.example.invalid/repos/example/repo/releases", localManifest })
                {
                    foreach (var uncAssetUrl in new[]
                    {
                        "file://127.0.0.1/inert-probe/pkg.zip",
                        @"\\127.0.0.1\inert-probe\pkg.zip",
                        "//127.0.0.1/inert-probe/pkg.zip",
                    })
                    {
                        var asset = new UpdateAsset
                        {
                            Name = "pkg.zip",
                            Url = uncAssetUrl,
                            Sha256 = fakeSha,
                            Size = 123,
                            Type = "full",
                        };
                        InvalidOperationException? ex = null;
                        try { await svc.DownloadAndStageAsync(feed, asset, "9.9.9"); }
                        catch (InvalidOperationException caught) { ex = caught; }
                        Assert.NotNull(ex, $"Expected InvalidOperationException for UNC asset '{uncAssetUrl}' on feed '{feed}'");
                    }
                }

                // 3. Local non-UNC feed referencing a UNC checksum URL must mark ChecksumManifestMissing == true
                var localGhFeed = Path.Combine(root, "releases-unc-sums.json");
                File.WriteAllText(localGhFeed, """
                [
                  {
                    "tag_name": "v9.9.9",
                    "draft": false,
                    "prerelease": false,
                    "body": "UNC checksum probe",
                    "assets": [
                      { "name": "HAA-9.9.9-full.zip", "browser_download_url": "https://example.invalid/HAA-9.9.9-full.zip", "size": 100 },
                      { "name": "SHA256SUMS.txt", "browser_download_url": "file://127.0.0.1/inert-probe/SHA256SUMS.txt", "size": 100 }
                    ]
                  }
                ]
                """);
                var uncCheck = await svc.CheckForUpdateAsync(localGhFeed, "stable");
                Assert.True(uncCheck.HasUpdate);
                Assert.True(uncCheck.SelectedAsset!.ChecksumManifestMissing, "UNC checksum URL must be rejected even on local feed");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Security.HttpsRedirects_DisablesAutoRedirectAndBlocksDowngrades", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-sec-redir-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                // 1. Verify CreateHttpClient disables HttpClientHandler.AllowAutoRedirect
                var defaultSvc = new UpdateService(root, "2.0.0");
                var createMethod = typeof(UpdateService).GetMethod("CreateHttpClient", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(createMethod);
                var args = new object?[] { null, false };
                using var createdClient = (HttpClient)createMethod!.Invoke(defaultSvc, args)!;
                var invokerHandlerField = typeof(HttpMessageInvoker).GetField("_handler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(invokerHandlerField);
                var innerHandler = invokerHandlerField!.GetValue(createdClient) as HttpClientHandler;
                Assert.NotNull(innerHandler);
                Assert.False(innerHandler!.AllowAutoRedirect, "CreateHttpClient must set HttpClientHandler.AllowAutoRedirect = false");

                // Build a valid full ZIP for redirect download tests
                var zipPath = Path.Combine(root, "HAA-3.0.0-full.zip");
                using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("HAA.exe").Open())) sw.Write("exe");
                    using (var sw = new StreamWriter(z.CreateEntry("filelist.txt").Open())) sw.Write("HAA.exe\n");
                }
                var zipBytes = File.ReadAllBytes(zipPath);
                var zipSha = UpdateService.ComputeSha256Hex(zipPath);

                const string feedStart = "https://api.github.com/repos/SokkouSato/HAA/releases";
                const string feedRelTarget = "https://api.github.com/v2/repos/SokkouSato/HAA/releases";
                const string pkgStart = "https://github.com/SokkouSato/HAA/releases/download/v3.0.0/HAA-3.0.0-full.zip";
                const string pkgCdn = "https://objects.githubusercontent.com/github-production-release-asset/HAA-3.0.0-full.zip";
                const string pkgDowngrade = "https://github.com/SokkouSato/HAA/releases/download/v3.0.0/downgrade.zip";
                const string pkgFileRedirect = "https://github.com/SokkouSato/HAA/releases/download/v3.0.0/to-file.zip";
                const string feedDowngrade = "https://mock-feed.example.invalid/downgrade-feed";
                const string feedLoop = "https://mock-feed.example.invalid/loop";

                var manifestJson = JsonSerializer.Serialize(new UpdateManifest
                {
                    Version = "3.0.0",
                    Channel = "stable",
                    Notes = "Redirect test",
                    Assets =
                    [
                        new UpdateAsset
                        {
                            Name = "HAA-3.0.0-full.zip",
                            Url = pkgStart,
                            Sha256 = zipSha,
                            Size = zipBytes.Length,
                            Type = "full",
                        }
                    ]
                });

                var redirectHandler = new MockRedirectHttpHandler(req =>
                {
                    var u = req.RequestUri!.AbsoluteUri;
                    if (u == feedStart)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Found);
                        r.Headers.Location = new Uri("/v2/repos/SokkouSato/HAA/releases", UriKind.Relative);
                        return r;
                    }
                    if (u == feedRelTarget)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(manifestJson))
                        };
                    }
                    if (u == pkgStart)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Found);
                        r.Headers.Location = new Uri(pkgCdn, UriKind.Absolute);
                        return r;
                    }
                    if (u == pkgCdn)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(zipBytes)
                        };
                        r.Content.Headers.ContentLength = zipBytes.Length;
                        return r;
                    }
                    if (u == pkgDowngrade || u == feedDowngrade)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Found);
                        r.Headers.Location = new Uri("http://insecure.example.invalid/payload", UriKind.Absolute);
                        return r;
                    }
                    if (u == pkgFileRedirect)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Found);
                        r.Headers.Location = new Uri(new Uri(zipPath).AbsoluteUri, UriKind.Absolute);
                        return r;
                    }
                    if (u == feedLoop)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                        r.Headers.Location = new Uri(feedLoop, UriKind.Absolute);
                        return r;
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                using var http = new HttpClient(redirectHandler);
                var svc = new UpdateService(root, "2.0.0", http);

                // 2. Valid relative HTTPS redirect + cross-host HTTPS redirect (GitHub -> objects.githubusercontent.com) must succeed
                var check = await svc.CheckForUpdateAsync(feedStart, "stable");
                Assert.True(check.HasUpdate);
                var staged = await svc.DownloadAndStageAsync(feedStart, check.SelectedAsset!, check.LatestVersion);
                Assert.Equal("3.0.0", staged.TargetVersion);
                Assert.True(File.Exists(staged.PackagePath));

                // 3. https -> http downgrade on feed fetch must throw InvalidOperationException
                InvalidOperationException? feedDownEx = null;
                try { await svc.CheckForUpdateAsync(feedDowngrade, "stable"); }
                catch (InvalidOperationException ex) { feedDownEx = ex; }
                Assert.NotNull(feedDownEx);

                // 4. https -> http downgrade on package download must throw InvalidOperationException
                var downAsset = new UpdateAsset { Name = "downgrade.zip", Url = pkgDowngrade, Sha256 = zipSha, Size = zipBytes.Length, Type = "full" };
                InvalidOperationException? pkgDownEx = null;
                try { await svc.DownloadAndStageAsync(feedStart, downAsset, "3.0.0"); }
                catch (InvalidOperationException ex) { pkgDownEx = ex; }
                Assert.NotNull(pkgDownEx);

                // 5. https -> file:// redirect on package download must throw InvalidOperationException
                var fileRedirAsset = new UpdateAsset { Name = "to-file.zip", Url = pkgFileRedirect, Sha256 = zipSha, Size = zipBytes.Length, Type = "full" };
                InvalidOperationException? pkgFileEx = null;
                try { await svc.DownloadAndStageAsync(feedStart, fileRedirAsset, "3.0.0"); }
                catch (InvalidOperationException ex) { pkgFileEx = ex; }
                Assert.NotNull(pkgFileEx);

                // 6. Redirect loop exceeding max hops must throw InvalidOperationException
                InvalidOperationException? loopEx = null;
                try { await svc.CheckForUpdateAsync(feedLoop, "stable"); }
                catch (InvalidOperationException ex) { loopEx = ex; }
                Assert.NotNull(loopEx);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Perf.SingleThreadSyncContext_NeverRunsProbeHashOrValidateOnUiThread", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-perf-ui-{Guid.NewGuid():N}");
            var feedDir = Path.Combine(root, "feed");
            var appDir = Path.Combine(root, "app");
            Directory.CreateDirectory(feedDir);
            Directory.CreateDirectory(appDir);
            try
            {
                var resZip = Path.Combine(feedDir, "HAA-resource-v2.0.1.zip");
                CreateValidResourceZip(resZip, "v2.0.1", extraEntries:
                [
                    ("assets/resource/base/pipeline/combat.json", """{"Combat.Node":{"next":[]}}"""),
                    ("assets/blob.bin", new string('X', 256 * 1024)),
                ]);
                var resBytes = File.ReadAllBytes(resZip);
                var resSha = UpdateService.ComputeSha256Hex(resZip);

                var softZip = Path.Combine(feedDir, "HAA-2.2.0-full.zip");
                using (var z = ZipFile.Open(softZip, ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("HAA.exe").Open())) sw.Write("exe");
                    using (var sw = new StreamWriter(z.CreateEntry("filelist.txt").Open())) sw.Write("HAA.exe\n");
                    using (var sw = new StreamWriter(z.CreateEntry("payload.bin").Open())) sw.Write(new string('Y', 128 * 1024));
                }
                var softBytes = File.ReadAllBytes(softZip);
                var softSha = UpdateService.ComputeSha256Hex(softZip);

                const string httpsFeed = "https://mock-feed.example.invalid/releases";
                const string resUrl = "https://mock-feed.example.invalid/HAA-resource-v2.0.1.zip";
                const string softUrl = "https://mock-feed.example.invalid/HAA-2.2.0-full.zip";

                var handler = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [resUrl] = (HttpStatusCode.OK, resBytes, "application/zip"),
                    [softUrl] = (HttpStatusCode.OK, softBytes, "application/zip"),
                });
                using var http = new HttpClient(handler);

                var probeThreads = new ConcurrentBag<int>();
                var hashThreads = new ConcurrentBag<int>();
                var validateThreads = new ConcurrentBag<int>();

                UpdateService.OnSha256ComputationThreadForTests = tid => hashThreads.Add(tid);
                UpdateService.OnValidatePackageThreadForTests = tid => validateThreads.Add(tid);

                try
                {
                    using var uiContext = new SingleThreadSynchronizationContext();
                    await uiContext.RunAsync(async () =>
                    {
                        var uiThreadId = Environment.CurrentManagedThreadId;
                        Assert.Equal(uiContext.ThreadId, uiThreadId);

                        var svc = new UpdateService(
                            appDir,
                            "2.1.0",
                            http,
                            updaterCapabilityProbe: _ =>
                            {
                                probeThreads.Add(Environment.CurrentManagedThreadId);
                                return new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true);
                            });

                        var resAsset = new UpdateAsset
                        {
                            Name = "HAA-resource-v2.0.1.zip",
                            Url = resUrl,
                            Sha256 = resSha,
                            Size = resBytes.Length,
                            Type = "resource",
                        };

                        // 1. Fresh HTTPS resource update download + probe + incremental hash + validate
                        var res1 = await svc.DownloadAndPrepareResourceUpdateAsync(httpsFeed, resAsset, "v2.0.1");
                        Assert.Equal(ResourceUpdateApplyMode.StagedForRestart, res1.Mode);
                        Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

                        // 2. Local-cache hit resource update (ComputeSha256Hex + ValidatePackage off UI thread)
                        var res2 = await svc.DownloadAndPrepareResourceUpdateAsync(httpsFeed, resAsset, "v2.0.1");
                        Assert.Equal(ResourceUpdateApplyMode.StagedForRestart, res2.Mode);
                        Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

                        // 3. Fresh HTTPS software update download
                        var softHttpsAsset = new UpdateAsset
                        {
                            Name = "HAA-2.2.0-full.zip",
                            Url = softUrl,
                            Sha256 = softSha,
                            Size = softBytes.Length,
                            Type = "full",
                        };
                        var stagedHttps = await svc.DownloadAndStageAsync(httpsFeed, softHttpsAsset, "2.2.0");
                        Assert.Equal("2.2.0", stagedHttps.TargetVersion);
                        Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

                        // 4. Fresh local-file software update copy + incremental hash + validate
                        var softLocalAsset = new UpdateAsset
                        {
                            Name = "HAA-2.2.0-local-full.zip",
                            Url = new Uri(softZip).AbsoluteUri,
                            Sha256 = softSha,
                            Size = softBytes.Length,
                            Type = "full",
                        };
                        var stagedLocal = await svc.DownloadAndStageAsync(feedDir, softLocalAsset, "2.2.0");
                        Assert.Equal("2.2.0", stagedLocal.TargetVersion);
                        Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

                        // 5. Local-cache hit software update
                        var stagedCached = await svc.DownloadAndStageAsync(feedDir, softLocalAsset, "2.2.0");
                        Assert.Equal("2.2.0", stagedCached.TargetVersion);
                        Assert.Equal(uiThreadId, Environment.CurrentManagedThreadId);

                        Assert.True(!probeThreads.IsEmpty, "Expected capability probe to execute");
                        Assert.True(!hashThreads.IsEmpty, "Expected SHA-256 hashing to execute");
                        Assert.True(!validateThreads.IsEmpty, "Expected ValidatePackage to execute");

                        Assert.False(probeThreads.Contains(uiThreadId), "Capability probing must NOT run on UI SynchronizationContext thread");
                        Assert.False(hashThreads.Contains(uiThreadId), "SHA-256 hashing must NOT run on UI SynchronizationContext thread");
                        Assert.False(validateThreads.Contains(uiThreadId), "ValidatePackage must NOT run on UI SynchronizationContext thread");
                    });
                }
                finally
                {
                    UpdateService.OnSha256ComputationThreadForTests = null;
                    UpdateService.OnValidatePackageThreadForTests = null;
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Perf.UpdaterCapabilities_CachesByFingerprint_InvalidatesOnChange_AndBypassesForInjectedProbe", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-perf-capcache-{Guid.NewGuid():N}");
            var updaterDir = Path.Combine(root, "updater");
            Directory.CreateDirectory(updaterDir);
            var updaterExe = Path.Combine(updaterDir, "HAA.Updater.exe");
            File.WriteAllText(updaterExe, "fake-updater-v1");
            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(updaterExe, t0);

            try
            {
                UpdateService.ClearUpdaterCapabilityCache();
                var processProbeCount = 0;
                UpdateService.ProbeProcessRunnerAsyncForTests = (_, _, _) =>
                {
                    var call = Interlocked.Increment(ref processProbeCount);
                    var caps = new UpdaterCapabilities(true, $"0.3.{call}", ["full", "ota", "resource"], true);
                    return Task.FromResult((caps, true));
                };

                try
                {
                    var svc = new UpdateService(root, "2.1.0");

                    // 1. First async probe populates cache
                    var c1 = await svc.GetUpdaterCapabilitiesAsync();
                    Assert.True(c1.Available && c1.SupportsTransactionalResource);
                    Assert.Equal("0.3.1", c1.Version);
                    Assert.Equal(1, processProbeCount);

                    // 2. Repeated async and sync probes (including LaunchPendingUpdate's SupportsTransactionalResourceUpdater) hit cache
                    var c2 = await svc.GetUpdaterCapabilitiesAsync();
                    var c3 = svc.GetUpdaterCapabilities();
                    Assert.True(svc.SupportsTransactionalResourceUpdater());
                    Assert.Equal("0.3.1", c2.Version);
                    Assert.Equal("0.3.1", c3.Version);
                    Assert.Equal(1, processProbeCount);

                    // 3. Updating LastWriteTimeUtc invalidates cache
                    File.SetLastWriteTimeUtc(updaterExe, t0.AddSeconds(10));
                    var c4 = await svc.GetUpdaterCapabilitiesAsync();
                    Assert.Equal("0.3.2", c4.Version);
                    Assert.Equal(2, processProbeCount);

                    // 4. Updating file size invalidates cache
                    File.WriteAllText(updaterExe, "fake-updater-v2-longer-payload");
                    File.SetLastWriteTimeUtc(updaterExe, t0.AddSeconds(10));
                    var c5 = await svc.GetUpdaterCapabilitiesAsync();
                    Assert.Equal("0.3.3", c5.Version);
                    Assert.Equal(3, processProbeCount);

                    // 5. Injected _updaterCapabilityProbe bypasses cache on both sync and async paths
                    var injectedCalls = 0;
                    var injectedSvc = new UpdateService(
                        root,
                        "2.1.0",
                        updaterCapabilityProbe: _ =>
                        {
                            var n = Interlocked.Increment(ref injectedCalls);
                            return new UpdaterCapabilities(true, $"injected-{n}", ["full", "resource"], true);
                        });
                    var i1 = await injectedSvc.GetUpdaterCapabilitiesAsync();
                    var i2 = await injectedSvc.GetUpdaterCapabilitiesAsync();
                    var i3 = injectedSvc.GetUpdaterCapabilities();
                    Assert.Equal("injected-1", i1.Version);
                    Assert.Equal("injected-2", i2.Version);
                    Assert.Equal("injected-3", i3.Version);
                    Assert.Equal(3, injectedCalls);
                    Assert.Equal(3, processProbeCount);
                }
                finally
                {
                    UpdateService.ProbeProcessRunnerAsyncForTests = null;
                    UpdateService.ClearUpdaterCapabilityCache();
                }

                // 6. Real async process probe + timeout verification on POSIX environments
                if (!OperatingSystem.IsWindows())
                {
                    var probeLog = Path.Combine(root, "probe-invocations.log");
                    var fastScript = Path.Combine(root, "fast-updater.sh");
                    File.WriteAllText(
                        fastScript,
                        "#!/bin/sh\n" +
                        $"echo hit >> \"{probeLog}\"\n" +
                        "echo '{\"schema\":1,\"version\":\"0.4.0\",\"packageTypes\":[\"full\",\"ota\",\"resource\"],\"transactionalResource\":true,\"managedAssetSnapshot\":true,\"firstBootRollback\":true}'\n");
                    File.SetUnixFileMode(
                        fastScript,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                    var real1 = await UpdateService.ProbeUpdaterCapabilitiesAsync(fastScript, timeoutMs: 3000);
                    var real2 = UpdateService.ProbeUpdaterCapabilities(fastScript, timeoutMs: 3000);
                    Assert.True(real1.Available && real1.SupportsTransactionalResource);
                    Assert.Equal("0.4.0", real1.Version);
                    Assert.Equal("0.4.0", real2.Version);
                    Assert.Equal(1, File.ReadAllLines(probeLog).Length);

                    var slowScript = Path.Combine(root, "slow-updater.sh");
                    File.WriteAllText(slowScript, "#!/bin/sh\nsleep 5\n");
                    File.SetUnixFileMode(
                        slowScript,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                    var swTimeout = Stopwatch.StartNew();
                    var timedOut = await UpdateService.ProbeUpdaterCapabilitiesAsync(slowScript, timeoutMs: 120);
                    swTimeout.Stop();
                    Assert.False(timedOut.Available);
                    Assert.True(swTimeout.ElapsedMilliseconds < 2500, $"Expected prompt timeout kill, got {swTimeout.ElapsedMilliseconds} ms");
                }
            }
            finally
            {
                UpdateService.ClearUpdaterCapabilityCache();
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Perf.IncrementalHash_RejectsDigestMismatchAndAvoidsPostDownloadDiskReRead", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-perf-inchash-{Guid.NewGuid():N}");
            var feedDir = Path.Combine(root, "feed");
            var appDir = Path.Combine(root, "app");
            Directory.CreateDirectory(feedDir);
            Directory.CreateDirectory(appDir);

            try
            {
                var resZip = Path.Combine(feedDir, "HAA-resource-v1.9.0.zip");
                CreateValidResourceZip(resZip, "v1.9.0", extraEntries: [("assets/data.bin", new string('A', 200_000))]);
                var resBytes = File.ReadAllBytes(resZip);
                var validSha = UpdateService.ComputeSha256Hex(resZip);
                var wrongSha = new string('0', 64);

                const string httpsFeed = "https://mock-feed.example.invalid/releases";
                const string resUrl = "https://mock-feed.example.invalid/HAA-resource-v1.9.0.zip";
                var handler = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [resUrl] = (HttpStatusCode.OK, resBytes, "application/zip"),
                });
                using var http = new HttpClient(handler);
                var svc = new UpdateService(
                    appDir,
                    "2.1.0",
                    http,
                    updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));

                var postDownloadReReads = 0;
                UpdateService.OnPostDownloadDiskReReadForTests = () => Interlocked.Increment(ref postDownloadReReads);
                try
                {
                    // 1. HTTPS digest mismatch rejected via IncrementalHash with zero post-download ComputeSha256Hex disk re-reads
                    var badHttpsAsset = new UpdateAsset
                    {
                        Name = "HAA-resource-bad-https.zip",
                        Url = resUrl,
                        Sha256 = wrongSha,
                        Size = resBytes.Length,
                        Type = "resource",
                    };
                    UpdateVerificationException? httpsEx = null;
                    try { await svc.DownloadAndPrepareResourceUpdateAsync(httpsFeed, badHttpsAsset, "v1.9.0"); }
                    catch (UpdateVerificationException ex) { httpsEx = ex; }
                    Assert.NotNull(httpsEx);
                    Assert.Equal(UpdateVerificationErrorCode.DigestMismatch, httpsEx!.ErrorCode);
                    Assert.Equal(wrongSha, httpsEx.ExpectedSha256);
                    Assert.Equal(validSha, httpsEx.ActualSha256);
                    Assert.Equal(0, postDownloadReReads);
                    Assert.False(File.Exists(Path.Combine(appDir, "update", "packages", "HAA-resource-bad-https.zip.download")));
                    Assert.Null(svc.Pending);

                    // 2. Local file copy digest mismatch rejected via IncrementalHash with zero post-download ComputeSha256Hex disk re-reads
                    var badLocalAsset = new UpdateAsset
                    {
                        Name = "HAA-resource-bad-local.zip",
                        Url = new Uri(resZip).AbsoluteUri,
                        Sha256 = wrongSha,
                        Size = resBytes.Length,
                        Type = "resource",
                    };
                    UpdateVerificationException? localEx = null;
                    try { await svc.DownloadAndPrepareResourceUpdateAsync(feedDir, badLocalAsset, "v1.9.0"); }
                    catch (UpdateVerificationException ex) { localEx = ex; }
                    Assert.NotNull(localEx);
                    Assert.Equal(UpdateVerificationErrorCode.DigestMismatch, localEx!.ErrorCode);
                    Assert.Equal(validSha, localEx.ActualSha256);
                    Assert.Equal(0, postDownloadReReads);
                    Assert.Null(svc.Pending);

                    // 3. Valid HTTPS download succeeds with zero post-download ComputeSha256Hex disk re-reads
                    var goodAsset = new UpdateAsset
                    {
                        Name = "HAA-resource-v1.9.0.zip",
                        Url = resUrl,
                        Sha256 = validSha,
                        Size = resBytes.Length,
                        Type = "resource",
                    };
                    var ok = await svc.DownloadAndPrepareResourceUpdateAsync(httpsFeed, goodAsset, "v1.9.0");
                    Assert.Equal(ResourceUpdateApplyMode.StagedForRestart, ok.Mode);
                    Assert.Equal(0, postDownloadReReads);
                }
                finally
                {
                    UpdateService.OnPostDownloadDiskReReadForTests = null;
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.Add("Perf.ValidatePackage_ResourceArchive_ParsesInterfaceJsonExactlyOnce", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-perf-singleparse-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var resZip = Path.Combine(root, "HAA-resource-v1.8.0.zip");
                CreateValidResourceZip(resZip, "v1.8.0", extraEntries:
                [
                    ("assets/resource/base/pipeline/extra.json", """{"Extra.Node":{"next":[]}}""")
                ]);

                var parseCount = 0;
                UpdateService.OnInterfaceJsonParsedForTests = () => Interlocked.Increment(ref parseCount);
                try
                {
                    UpdateService.ValidatePackage(resZip, "resource", "v1.8.0");
                }
                finally
                {
                    UpdateService.OnInterfaceJsonParsedForTests = null;
                }

                Assert.Equal(1, parseCount, "assets/interface.json must be parsed exactly once during ValidatePackage");

                // Verify ResourceEntryValidator.Validate uses the pre-parsed JsonElement and never re-opens interface.json
                var openedPaths = new List<string>();
                using (var doc = JsonDocument.Parse(CreateValidResourceInterfaceJson("v1.8.0")))
                {
                    ResourceEntryValidator.Validate(
                        doc.RootElement,
                        ["interface.json", "resource/base/pipeline.json"],
                        p =>
                        {
                            openedPaths.Add(p);
                            return new MemoryStream(Encoding.UTF8.GetBytes("""{"Startup.Entry":{"next":[]}}"""));
                        });
                }
                Assert.False(openedPaths.Any(p => p.EndsWith("interface.json", StringComparison.OrdinalIgnoreCase)));
                Assert.Equal(1, openedPaths.Count);

                // Verify ResourceEntryValidator.ValidateDirectory behavior remains unchanged
                var extractedAssets = Path.Combine(root, "extracted-assets");
                Directory.CreateDirectory(Path.Combine(extractedAssets, "resource", "base"));
                File.WriteAllText(Path.Combine(extractedAssets, "interface.json"), CreateValidResourceInterfaceJson("v1.8.0"));
                File.WriteAllText(Path.Combine(extractedAssets, "resource", "base", "pipeline.json"), """{"Startup.Entry":{"next":[]}}""");
                ResourceEntryValidator.ValidateDirectory(extractedAssets);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });

        runner.AddAsync("Perf.Benchmark_ResourceDownloadAndVerify_EliminatesUiBlockingAndDuplicateDiskReads", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"haa-perf-bench-{Guid.NewGuid():N}");
            var appDir = Path.Combine(root, "app");
            Directory.CreateDirectory(appDir);

            try
            {
                // Build a representative ~3 MB resource ZIP with multiple pipeline files
                var zipPath = Path.Combine(root, "HAA-resource-v2.5.0.zip");
                var extra = new List<(string Path, string Content)>();
                var pipelineNodes = new StringBuilder("{");
                for (int i = 0; i < 40; i++)
                {
                    if (i > 0) pipelineNodes.Append(',');
                    pipelineNodes.Append($"\"Node_{i}\":{{\"recognition\":\"DirectHit\",\"next\":[\"Node_{i + 1}\"]}}");
                }
                pipelineNodes.Append('}');
                var pipelineJson = pipelineNodes.ToString();
                for (int i = 0; i < 16; i++)
                    extra.Add(($"assets/resource/base/pipeline/module_{i:D2}.json", pipelineJson));
                CreateValidResourceZip(zipPath, "v2.5.0", extraEntries: extra.ToArray());
                // Add deterministic incompressible image-like blobs so the archive is ~3 MB on disk
                using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Update))
                {
                    var rng = new Random(42);
                    var blob = new byte[256 * 1024];
                    for (int i = 0; i < 12; i++)
                    {
                        rng.NextBytes(blob);
                        using var s = z.CreateEntry($"assets/resource/base/image/sheet_{i:D2}.bin", CompressionLevel.NoCompression).Open();
                        s.Write(blob, 0, blob.Length);
                    }
                }
                var zipBytes = File.ReadAllBytes(zipPath);
                var expectedSha = UpdateService.ComputeSha256Hex(zipPath);

                const string httpsFeed = "https://mock-feed.example.invalid/releases";
                const string resUrl = "https://mock-feed.example.invalid/HAA-resource-v2.5.0.zip";
                var handler = new MockCountingHttpHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
                {
                    [resUrl] = (HttpStatusCode.OK, zipBytes, "application/zip"),
                });
                using var http = new HttpClient(handler);

                // Baseline (before): simulate synchronous probe + post-download disk re-read + ValidatePackage on the UI thread
                double beforeUiBlockMs = 0;
                double beforeTotalMs = 0;
                using (var baselineUi = new SingleThreadSynchronizationContext())
                {
                    await baselineUi.RunAsync(() =>
                    {
                        var sw = Stopwatch.StartNew();
                        _ = UpdateService.ComputeSha256Hex(zipPath);
                        UpdateService.ValidatePackage(zipPath, "resource", "v2.5.0");
                        sw.Stop();
                        beforeUiBlockMs = sw.Elapsed.TotalMilliseconds;
                        beforeTotalMs = sw.Elapsed.TotalMilliseconds;
                        return Task.CompletedTask;
                    });
                }

                // After: async DownloadAndPrepareResourceUpdateAsync under SingleThreadSynchronizationContext
                var postDownloadReReads = 0;
                UpdateService.OnPostDownloadDiskReReadForTests = () => Interlocked.Increment(ref postDownloadReReads);
                double afterUiBlockMs;
                double afterTotalMs;
                try
                {
                    using var afterUi = new SingleThreadSynchronizationContext();
                    var svc = new UpdateService(
                        appDir,
                        "2.1.0",
                        http,
                        updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));
                    var asset = new UpdateAsset
                    {
                        Name = "HAA-resource-v2.5.0.zip",
                        Url = resUrl,
                        Sha256 = expectedSha,
                        Size = zipBytes.Length,
                        Type = "resource",
                    };

                    var swTotal = Stopwatch.StartNew();
                    await afterUi.RunAsync(async () =>
                    {
                        var res = await svc.DownloadAndPrepareResourceUpdateAsync(httpsFeed, asset, "v2.5.0");
                        Assert.Equal(ResourceUpdateApplyMode.StagedForRestart, res.Mode);
                    });
                    swTotal.Stop();
                    afterTotalMs = swTotal.Elapsed.TotalMilliseconds;
                    afterUiBlockMs = afterUi.TotalCallbackExecutionMs;
                }
                finally
                {
                    UpdateService.OnPostDownloadDiskReReadForTests = null;
                }

                Console.WriteLine(
                    $"    [Metric Perf/UpdateAsync] zipBytes={zipBytes.Length} beforeUiBlockMs={beforeUiBlockMs:F2} afterUiBlockMs={afterUiBlockMs:F2} beforeTotalMs={beforeTotalMs:F2} afterTotalMs={afterTotalMs:F2} postDownloadDiskReReads={postDownloadReReads}");

                Assert.Equal(0, postDownloadReReads, "Freshly downloaded package must perform zero post-download disk re-reads for SHA-256");
                Assert.True(
                    afterUiBlockMs < Math.Max(20.0, beforeUiBlockMs),
                    $"Expected UI-thread blocking ({afterUiBlockMs:F2} ms) to be near zero and below baseline ({beforeUiBlockMs:F2} ms)");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        });
    }

    private static string CreateValidResourceInterfaceJson(string version, string resourcePath = "resource/base") =>
        $$"""
        {
          "interface_version": 2,
          "name": "HAA",
          "version": "{{version}}",
          "resource": [
            {
              "name": "Official_CN",
              "path": ["{{resourcePath}}"]
            }
          ],
          "task": [
            {
              "name": "启动游戏",
              "entry": "Startup.Entry",
              "default_check": true
            }
          ]
        }
        """;

    private static void CreateValidResourceZip(
        string zipPath,
        string version,
        string resourcePath = "resource/base",
        (string Path, string Content)[]? extraEntries = null)
    {
        using var z = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        using (var sw = new StreamWriter(z.CreateEntry("assets/interface.json").Open()))
            sw.Write(CreateValidResourceInterfaceJson(version, resourcePath));
        using (var sw = new StreamWriter(z.CreateEntry($"assets/{resourcePath}/pipeline.json").Open()))
            sw.Write("""{"Startup.Entry":{"next":[]}}""");
        if (extraEntries is not null)
        {
            foreach (var (path, content) in extraEntries)
            {
                using var sw = new StreamWriter(z.CreateEntry(path).Open());
                sw.Write(content);
            }
        }
    }

    private sealed class MockCountingHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, byte[] Body, string MediaType)> _routes;
        private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.OrdinalIgnoreCase);

        public MockCountingHttpHandler(Dictionary<string, (HttpStatusCode Status, byte[] Body, string MediaType)> routes)
        {
            _routes = new Dictionary<string, (HttpStatusCode, byte[], string)>(routes, StringComparer.OrdinalIgnoreCase);
        }

        public int GetHitCount(string url) => _hits.TryGetValue(url, out var c) ? c : 0;

        public void ResetCounts() => _hits.Clear();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            _hits.AddOrUpdate(url, 1, (_, prev) => prev + 1);

            if (_routes.TryGetValue(url, out var entry))
            {
                var resp = new HttpResponseMessage(entry.Status)
                {
                    Content = new ByteArrayContent(entry.Body)
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(entry.MediaType);
                resp.Content.Headers.ContentLength = entry.Body.Length;
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class MockRedirectHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;
        private long _callbackTicks;

        public int ThreadId => _thread.ManagedThreadId;
        public double TotalCallbackExecutionMs => _callbackTicks * 1000.0 / Stopwatch.Frequency;

        public SingleThreadSynchronizationContext()
        {
            _thread = new Thread(Pump)
            {
                IsBackground = true,
                Name = "HaaTestUiContext"
            };
            _thread.Start();
        }

        private void Pump()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                var start = Stopwatch.GetTimestamp();
                callback(state);
                Interlocked.Add(ref _callbackTicks, Stopwatch.GetTimestamp() - start);
            }
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (Environment.CurrentManagedThreadId == _thread.ManagedThreadId)
            {
                d(state);
                return;
            }

            using var done = new ManualResetEventSlim(false);
            Exception? error = null;
            Post(_ =>
            {
                try { d(state); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            }, null);
            done.Wait();
            if (error is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }

        public Task RunAsync(Func<Task> action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    await action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            if (Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
                _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }
    }
}
