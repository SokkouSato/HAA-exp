using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haa.Core.EngineBridge;
using Haa.Core.Runner;

namespace Haa.Core.Tests;

public static class EngineBridgeTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        runner.Add("EngineBridge.Addressing_MatchesHaaEngineAndSingleInstanceGuardHash", () =>
        {
            var dirA = @"D:\Games\HAA\InstanceAlpha";
            var dirAVariant = @"d:\games\haa\instancealpha\";
            var dirAVariantSlash = @"D:/Games/HAA/InstanceAlpha/";
            var dirB = @"D:\Games\HAA\InstanceBeta";

            var normA = EngineBridgeAddressing.NormalizeInstallDirectory(dirA);
            Assert.Equal(normA, EngineBridgeAddressing.NormalizeInstallDirectory(dirAVariant));
            Assert.Equal(normA, EngineBridgeAddressing.NormalizeInstallDirectory(dirAVariantSlash));
            Assert.Equal(normA, SingleInstanceGuard.NormalizeInstallDirectory(dirA));

            // Independent SHA-256 check matching HAA-engine PathHashing.ComputeInstallPathHash
            var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normA)).AsSpan(0, 8));
            var hashA = EngineBridgeAddressing.ComputeInstallHash(dirA);
            Assert.Equal(16, hashA.Length);
            Assert.Equal(expectedHash, hashA);
            Assert.Equal(SingleInstanceGuard.ComputeInstallPathHash(dirA), hashA);
            Assert.Equal(hashA, EngineBridgeAddressing.ComputeInstallHash(dirAVariant));

            var pipeA = EngineBridgeAddressing.BuildEnginePipeName(dirA);
            var pipeB = EngineBridgeAddressing.BuildEnginePipeName(dirB);
            Assert.Equal($"HAA_ENGINE_{expectedHash}", pipeA);
            Assert.False(string.Equals(pipeA, pipeB, StringComparison.Ordinal));

            var client = HaaEnginePipeClient.ForInstallDirectory(dirA);
            Assert.Equal(pipeA, client.PipeName);
        });

        runner.AddAsync("EngineBridge.Framing_RoundTripsLargePayloadAndEnforcesBounds", async () =>
        {
            // 1) Multi-frame round-trip including empty string and >64 KiB payload (256 KiB with CJK)
            var largeChunk = "HAA_ENGINE_PAYLOAD_测试_0123456789ABCDEF_";
            var sb = new StringBuilder(260 * 1024);
            while (Encoding.UTF8.GetByteCount(sb.ToString()) < 256 * 1024)
                sb.Append(largeChunk);
            var largePayload = sb.ToString();
            Assert.True(Encoding.UTF8.GetByteCount(largePayload) > 256 * 1024);

            using (var ms = new MemoryStream())
            {
                await EngineBridgeFraming.WriteFrameAsync(ms, "");
                await EngineBridgeFraming.WriteFrameAsync(ms, "{\"ok\":true}");
                await EngineBridgeFraming.WriteFrameAsync(ms, largePayload);

                ms.Position = 0;
                Assert.Equal("", await EngineBridgeFraming.ReadFrameAsync(ms));
                Assert.Equal("{\"ok\":true}", await EngineBridgeFraming.ReadFrameAsync(ms));
                Assert.Equal(largePayload, await EngineBridgeFraming.ReadFrameAsync(ms));
                Assert.Null(await EngineBridgeFraming.ReadFrameAsync(ms));
            }

            // 2) Oversized write rejected
            var oversizedPayload = new string('x', EngineBridgeFraming.MaxFrameBytes + 1);
            using (var ms = new MemoryStream())
            {
                var threw = false;
                try
                {
                    await EngineBridgeFraming.WriteFrameAsync(ms, oversizedPayload);
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }
                Assert.True(threw, "Expected InvalidOperationException for oversized outgoing frame.");
            }

            // 3) Oversized incoming header rejected
            using (var ms = new MemoryStream())
            {
                var header = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)(EngineBridgeFraming.MaxFrameBytes + 1));
                ms.Write(header);
                ms.Position = 0;

                var threw = false;
                try
                {
                    await EngineBridgeFraming.ReadFrameAsync(ms);
                }
                catch (InvalidDataException)
                {
                    threw = true;
                }
                Assert.True(threw, "Expected InvalidDataException for oversized incoming frame header.");
            }

            // 4) Truncated header throws EndOfStreamException
            using (var ms = new MemoryStream([0x01, 0x02]))
            {
                var threw = false;
                try
                {
                    await EngineBridgeFraming.ReadFrameAsync(ms);
                }
                catch (EndOfStreamException)
                {
                    threw = true;
                }
                Assert.True(threw, "Expected EndOfStreamException for truncated 2-byte header.");
            }

            // 5) Truncated body throws EndOfStreamException
            using (var ms = new MemoryStream())
            {
                var header = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(header, 100);
                ms.Write(header);
                ms.Write(new byte[40]);
                ms.Position = 0;

                var threw = false;
                try
                {
                    await EngineBridgeFraming.ReadFrameAsync(ms);
                }
                catch (EndOfStreamException)
                {
                    threw = true;
                }
                Assert.True(threw, "Expected EndOfStreamException for truncated frame body.");
            }
        });

        runner.AddAsync("EngineBridge.NoHostRunning_IsHostAvailableReturnsFalseGracefully", async () =>
        {
            var missingPipe = $"HAA_ENGINE_MISSING_{Guid.NewGuid():N}";
            var client = new HaaEnginePipeClient(
                missingPipe,
                connectTimeout: TimeSpan.FromMilliseconds(150),
                requestTimeout: TimeSpan.FromSeconds(2));

            Assert.False(await client.IsHostAvailableAsync());

            // Pre-cancelled token propagates OperationCanceledException
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceled = false;
            try
            {
                await client.IsHostAvailableAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            Assert.True(canceled, "Expected OperationCanceledException for pre-cancelled token.");
        });

        runner.AddAsync("EngineBridge.MockPipeServer_RoundTripsAllRpcMethodsAndErrors", async () =>
        {
            var pipeName = $"HAA_ENGINE_MOCK_{Guid.NewGuid():N}";
            var now = DateTimeOffset.UtcNow;
            var largeOptionText = new string('A', 70 * 1024);
            var receivedMethods = new List<string>();

            await using var mockServer = new MockEnginePipeServer(pipeName, req =>
            {
                lock (receivedMethods)
                    receivedMethods.Add(req.Method);

                return req.Method switch
                {
                    "host.ping" => OkResult(req.Id, new EnginePingResult(true, pipeName, "0123456789ABCDEF", now), EngineBridgeJsonContext.Default.EnginePingResult),

                    "catalog.describe" => OkResult(req.Id, new EngineCatalogDescribeResult(
                        InterfaceVersion: 2,
                        Name: "HAA",
                        Version: "2.2.0",
                        LanguageCode: "zh_cn",
                        AvailableLanguages: ["zh_cn", "en_us"],
                        Tasks:
                        [
                            new EngineCatalogTaskSummary(
                                Entry: "Startup.Entry",
                                Name: "Startup",
                                Label: "启动游戏",
                                StableId: "startup",
                                DefaultCheck: true,
                                Options: ["large_opt"],
                                Capabilities: new EngineTaskCapabilitySpec("Startup.Entry", IsStartupPanel: true))
                        ],
                        Options: new Dictionary<string, EngineCatalogOptionSummary>
                        {
                            ["large_opt"] = new(
                                Name: "large_opt",
                                Type: "select",
                                Label: largeOptionText,
                                DefaultCase: "c1",
                                Cases: [new EngineCatalogOptionCaseSummary("c1", "Case1", "s1", [])],
                                Inputs: [])
                        },
                        Diagnostics: []), EngineBridgeJsonContext.Default.EngineCatalogDescribeResult),

                    "state.snapshot" => OkResult(req.Id, new EngineStateSnapshot(
                        InstallHash: "0123456789ABCDEF",
                        ObservedAtUtc: now,
                        AppState: new EngineAppStateSnapshot(
                            Exists: true,
                            SourceSection: "app_state",
                            ReadAtUtc: now,
                            Ap: new EngineResourceMetricSnapshot(120, 150, now, 5.0, true, false),
                            Dp: new EngineResourceMetricSnapshot(8, 10, now, 5.0, true, false),
                            Stone: 250,
                            Rf: 1000,
                            Coin: 500000,
                            WeeklyMissionsJson: null,
                            Warnings: []),
                        ActiveIntentId: "intent-1",
                        ActiveState: EngineRunState.Running,
                        RecentIntents: [],
                        LastEventSeq: 42,
                        Inventory: new EngineInventorySummary([], 3)), EngineBridgeJsonContext.Default.EngineStateSnapshot),

                    "diagnose.inspect" => OkResult(req.Id, new EngineDiagnosticReport(
                        Ok: true,
                        OverallStatus: "healthy",
                        InstallHash: "0123456789ABCDEF",
                        PipeName: pipeName,
                        RootDirectory: @"D:\mock",
                        AssetsDirectory: @"D:\mock\assets",
                        GeneratedAtUtc: now,
                        CatalogLoaded: true,
                        CatalogTaskCount: 5,
                        CatalogOptionCount: 12,
                        CatalogError: null,
                        AppState: new EngineAppStateSnapshot(false, null, now, null, null, null, null, null, null, []),
                        Inventory: new EngineInventorySummary([], 0),
                        Ledger: new EngineLedgerDiagnosticSummary(1, 0, 0, 0, 1, 0, 0, 42, [], []),
                        Checks: [new EngineDiagnosticCheck("catalog", "config", "ok", "Catalog loaded")]), EngineBridgeJsonContext.Default.EngineDiagnosticReport),

                    "inventory.query" => OkResult(req.Id, new EngineInventoryQueryResult(
                        Ok: true,
                        ErrorCode: null,
                        Message: null,
                        TotalSpacesMatched: 1,
                        ReturnedResourceCount: 1,
                        ReturnedItemCount: 1,
                        ReturnedCharacterCount: 0,
                        ReturnedArCardCount: 0,
                        Truncated: false,
                        Spaces:
                        [
                            new EngineInventoryQuerySpaceResult(
                                PlayerSpaceId: "main",
                                LastCapturedAtUtc: now,
                                Resources: [new EngineInventoryQueriedResource("ap", 120, 150, now, "mitm", "evt-1")],
                                Items: [new EngineInventoryQueriedItem("item-001", 25, "Stamina Drink", "consumable", now, "mitm", "evt-1")],
                                Characters: [],
                                ArCards: [])
                        ]), EngineBridgeJsonContext.Default.EngineInventoryQueryResult),

                    "run.preview" => OkResult(req.Id, new EngineRunPreviewResult(
                        Ok: true,
                        Commitment: new EngineCompiledCommitment(
                            PreviewId: "prev-1",
                            ContentDigest: "sha256-digest-001",
                            InterfaceVersion: "2",
                            LanguageCode: "zh_cn",
                            DeviceId: "127.0.0.1:16384",
                            PlayerSpaceId: "main",
                            Tasks: [new EngineCompiledTaskCommitment("Startup.Entry", "startup", "Startup", new Dictionary<string, string>(), "{}")],
                            Budget: new EngineRunBudget(MaxRuns: 1),
                            Policy: new EngineSanitizedExecutionPolicy(true, false, true, ["PreRunScript"]),
                            Warnings: [],
                            CreatedAtUtc: now,
                            ExpiresAtUtc: now.AddMinutes(10)),
                        Errors: [],
                        Warnings: []), EngineBridgeJsonContext.Default.EngineRunPreviewResult),

                    "run.submit" => OkResult(req.Id, new EngineRunSubmitResult(
                        Ok: true,
                        ErrorCode: null,
                        Message: "Accepted",
                        IntentId: "intent-99",
                        State: EngineRunState.Pending,
                        IdempotentReplay: false,
                        ContentDigest: "sha256-digest-001",
                        CreatedAtUtc: now), EngineBridgeJsonContext.Default.EngineRunSubmitResult),

                    "run.cancel" => OkResult(req.Id, new EngineRunCancelResult(
                        Ok: true,
                        ErrorCode: null,
                        Message: "Cancelled",
                        IntentId: "intent-99",
                        State: EngineRunState.Cancelled,
                        ForceRequested: true), EngineBridgeJsonContext.Default.EngineRunCancelResult),

                    "events.read" => OkResult(req.Id, new EngineEventsReadResult(
                        Events:
                        [
                            new EngineRunEventRecord(1, "intent-99", "run.submitted", EngineRunState.Pending, "SUBMITTED", "Queued", now),
                            new EngineRunEventRecord(2, "intent-99", "run.cancelled", EngineRunState.Cancelled, "USER_CANCEL", "Stopped", now)
                        ],
                        NextAfterSeq: 2,
                        HasMore: false,
                        LatestReceipt: new EngineRunReceipt(
                            IntentId: "intent-99",
                            ContentDigest: "sha256-digest-001",
                            TerminalState: EngineRunState.Cancelled,
                            StartedAtUtc: now,
                            FinishedAtUtc: now,
                            ReasonCode: "USER_CANCEL",
                            Message: "Stopped",
                            GracefulStopRequested: true,
                            ForceStopInvoked: true,
                            Budget: new EngineRunBudget(MaxRuns: 1))), EngineBridgeJsonContext.Default.EngineEventsReadResult),

                    _ => new EngineRpcResponse("2.0", req.Id, null, new EngineRpcError(-32601, $"Method not found: '{req.Method}'", "METHOD_NOT_FOUND"))
                };
            });

            mockServer.Start();
            var client = new HaaEnginePipeClient(pipeName, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

            Assert.True(await client.IsHostAvailableAsync());

            var catalog = await client.DescribeCatalogAsync("zh_cn");
            Assert.Equal("HAA", catalog.Name);
            Assert.Equal(1, catalog.Tasks.Count);
            Assert.Equal(largeOptionText.Length, catalog.Options["large_opt"].Label.Length);

            var state = await client.GetStateSnapshotAsync();
            Assert.Equal("0123456789ABCDEF", state.InstallHash);
            Assert.Equal(120, state.AppState.Ap!.Value);
            Assert.Equal(EngineRunState.Running, state.ActiveState);
            Assert.Equal(42L, state.LastEventSeq);

            var diag = await client.InspectDiagnosticsAsync();
            Assert.True(diag.Ok);
            Assert.Equal("healthy", diag.OverallStatus);
            Assert.Equal(pipeName, diag.PipeName);
            Assert.Equal(1, diag.Checks.Count);

            var inv = await client.QueryInventoryAsync(new EngineInventoryQueryRequest(PlayerSpaceId: "main", ItemId: "item-001"));
            Assert.True(inv.Ok);
            Assert.Equal(1, inv.ReturnedItemCount);
            Assert.Equal("Stamina Drink", inv.Spaces[0].Items[0].Name);

            var preview = await client.PreviewRunAsync(new EngineRunDraft([new EngineTaskDraft("Startup.Entry")], new EngineRunBudget(MaxRuns: 1)));
            Assert.True(preview.Ok);
            Assert.NotNull(preview.Commitment);
            Assert.Equal("sha256-digest-001", preview.Commitment!.ContentDigest);
            Assert.True(preview.Commitment.Policy.ScriptsStripped);

            var submit = await client.SubmitRunAsync(new EngineRunSubmitRequest("sha256-digest-001", "idem-1", "test"));
            Assert.True(submit.Ok);
            Assert.Equal("intent-99", submit.IntentId);
            Assert.Equal(EngineRunState.Pending, submit.State);

            var cancel = await client.CancelRunAsync(new EngineRunCancelRequest("intent-99", Force: true));
            Assert.True(cancel.Ok);
            Assert.Equal(EngineRunState.Cancelled, cancel.State);
            Assert.True(cancel.ForceRequested);

            var events = await client.ReadEventsAsync(new EngineEventsReadRequest(AfterSeq: 0, Limit: 50, IntentId: "intent-99"));
            Assert.Equal(2, events.Events.Count);
            Assert.Equal(2L, events.NextAfterSeq);
            Assert.NotNull(events.LatestReceipt);
            Assert.True(events.LatestReceipt!.TerminalState.IsTerminal());

            // Error code propagation test
            EngineBridgeException? caught = null;
            try
            {
                await client.CallAsync<object?, EnginePingResult>(
                    "unknown.method",
                    null,
                    null,
                    EngineBridgeJsonContext.Default.EnginePingResult);
            }
            catch (EngineBridgeException ex)
            {
                caught = ex;
            }
            Assert.NotNull(caught);
            Assert.Equal("METHOD_NOT_FOUND", caught!.ErrorCode);
            Assert.Equal(-32601, caught.RpcCode);
        });

        runner.AddAsync("EngineBridge.MockPipeServer_EnforcesRequestTimeoutOnHungServer", async () =>
        {
            var pipeName = $"HAA_ENGINE_HANG_{Guid.NewGuid():N}";
            using var releaseServer = new CancellationTokenSource();

            var serverTask = Task.Run(async () =>
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(releaseServer.Token);
                _ = await EngineBridgeFraming.ReadFrameAsync(server, releaseServer.Token);
                try { await Task.Delay(5000, releaseServer.Token); } catch (OperationCanceledException) { }
            });

            // Small yield to let server bind the pipe
            await Task.Delay(30);

            var client = new HaaEnginePipeClient(
                pipeName,
                connectTimeout: TimeSpan.FromSeconds(2),
                requestTimeout: TimeSpan.FromMilliseconds(200));

            var timedOut = false;
            try
            {
                await client.GetStateSnapshotAsync();
            }
            catch (TimeoutException)
            {
                timedOut = true;
            }
            finally
            {
                releaseServer.Cancel();
                try { await serverTask; } catch { }
            }

            Assert.True(timedOut, "Expected TimeoutException when pipe server never replies.");
        });

        runner.AddAsync("EngineBridge.E2E_RealHaaEngineServe_RoundTripsOverDerivedPipe", async () =>
        {
            var haaCliInfo = ResolveRealHaaEngineCli(repoRoot);
            if (haaCliInfo is null)
            {
                Console.WriteLine("    [SKIP] Real HAA-engine CLI binary not found beside repo; skipping cross-process E2E.");
                return;
            }

            var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-bridge-e2e-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            Process? serverProcess = null;
            try
            {
                var assetsDir = Path.Combine(repoRoot, "assets");
                var expectedPipe = EngineBridgeAddressing.BuildEnginePipeName(tempRoot);
                var expectedHash = EngineBridgeAddressing.ComputeInstallHash(tempRoot);

                var psi = new ProcessStartInfo
                {
                    FileName = haaCliInfo.Value.FileName,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                foreach (var arg in haaCliInfo.Value.PrefixArgs)
                    psi.ArgumentList.Add(arg);
                psi.ArgumentList.Add("serve");
                psi.ArgumentList.Add("--root");
                psi.ArgumentList.Add(tempRoot);
                psi.ArgumentList.Add("--assets");
                psi.ArgumentList.Add(assetsDir);
                psi.ArgumentList.Add("--backend");
                psi.ArgumentList.Add("dry-run");

                serverProcess = Process.Start(psi);
                Assert.NotNull(serverProcess, "Failed to start real haa serve process.");

                var readyLine = await ReadReadyLineAsync(serverProcess!, TimeSpan.FromSeconds(10));
                Assert.NotNull(readyLine, "haa serve did not emit READY line within 10 seconds.");
                Assert.Equal($"READY {expectedPipe}", readyLine!.Trim());

                var client = HaaEnginePipeClient.ForInstallDirectory(
                    tempRoot,
                    connectTimeout: TimeSpan.FromSeconds(3),
                    requestTimeout: TimeSpan.FromSeconds(10));
                Assert.Equal(expectedPipe, client.PipeName);

                // 1) host.ping
                Assert.True(await client.IsHostAvailableAsync(), "Expected real haa serve host to respond to ping.");

                // 2) catalog.describe
                var catalog = await client.DescribeCatalogAsync("zh_cn");
                Assert.True(catalog.Tasks.Count > 0, "Expected real catalog tasks from assets.");

                // 3) state.snapshot
                var state = await client.GetStateSnapshotAsync();
                Assert.Equal(expectedHash, state.InstallHash);

                // 4) diagnose.inspect
                var diag = await client.InspectDiagnosticsAsync();
                Assert.True(diag.Ok, $"Expected real diagnostic report Ok=true, got status={diag.OverallStatus}");
                Assert.Equal(expectedPipe, diag.PipeName);
                Assert.Equal(expectedHash, diag.InstallHash);
                Assert.True(diag.CatalogLoaded);

                // 5) inventory.query
                var inv = await client.QueryInventoryAsync(new EngineInventoryQueryRequest(Limit: 50));
                Assert.True(inv.Ok);

                // 6) run.preview
                var firstTaskEntry = catalog.Tasks[0].Entry;
                var preview = await client.PreviewRunAsync(new EngineRunDraft(
                    Tasks: [new EngineTaskDraft(firstTaskEntry)],
                    Budget: new EngineRunBudget(MaxRuns: 1),
                    LanguageCode: "zh_cn"));
                Assert.True(preview.Ok, $"Real run.preview failed: {string.Join("; ", preview.Errors.Select(e => e.Message))}");
                Assert.NotNull(preview.Commitment);
                Assert.False(string.IsNullOrWhiteSpace(preview.Commitment!.ContentDigest));

                // 7) run.submit
                var submit = await client.SubmitRunAsync(new EngineRunSubmitRequest(
                    PreviewDigest: preview.Commitment.ContentDigest,
                    IdempotencyKey: $"e2e-{Guid.NewGuid():N}",
                    Caller: "exp-bridge-e2e"));
                Assert.True(submit.Ok, $"Real run.submit failed: {submit.ErrorCode} {submit.Message}");
                Assert.False(string.IsNullOrWhiteSpace(submit.IntentId));

                // 8) events.read
                var events = await client.ReadEventsAsync(new EngineEventsReadRequest(
                    AfterSeq: 0,
                    Limit: 50,
                    IntentId: submit.IntentId));
                Assert.True(events.Events.Count > 0, "Expected ledger events after run.submit.");

                // 9) run.cancel (dry-run completes almost immediately, so either Ok or ALREADY_TERMINAL is valid)
                var cancel = await client.CancelRunAsync(new EngineRunCancelRequest(submit.IntentId!, Force: false));
                Assert.Equal(submit.IntentId, cancel.IntentId);
                Assert.True(
                    cancel.Ok || string.Equals(cancel.ErrorCode, "ALREADY_TERMINAL", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected run.cancel outcome: ok={cancel.Ok}, code={cancel.ErrorCode}, msg={cancel.Message}");

                // Stop server and confirm host availability returns false cleanly
                try { serverProcess!.Kill(entireProcessTree: true); } catch { }
                await serverProcess!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

                var probeClient = HaaEnginePipeClient.ForInstallDirectory(
                    tempRoot,
                    connectTimeout: TimeSpan.FromMilliseconds(200),
                    requestTimeout: TimeSpan.FromSeconds(2));
                Assert.False(await probeClient.IsHostAvailableAsync(), "Expected IsHostAvailableAsync==false after haa serve stops.");
            }
            finally
            {
                if (serverProcess is not null)
                {
                    try
                    {
                        if (!serverProcess.HasExited)
                            serverProcess.Kill(entireProcessTree: true);
                    }
                    catch { }
                    serverProcess.Dispose();
                }

                try
                {
                    if (Directory.Exists(tempRoot))
                        Directory.Delete(tempRoot, recursive: true);
                }
                catch { }
            }
        });
    }

    private static (string FileName, string[] PrefixArgs)? ResolveRealHaaEngineCli(string repoRoot)
    {
        var envExe = Environment.GetEnvironmentVariable("HAA_ENGINE_CLI_EXE");
        if (!string.IsNullOrWhiteSpace(envExe) && File.Exists(envExe))
            return (envExe, []);

        var parentDir = Directory.GetParent(Path.GetFullPath(repoRoot))?.FullName;
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            var siblingExe = Path.Combine(parentDir, "HAA-engine", "src", "Haa.Cli", "bin", "Release", "net10.0", "haa.exe");
            if (File.Exists(siblingExe))
                return (siblingExe, []);

            var siblingDll = Path.Combine(parentDir, "HAA-engine", "src", "Haa.Cli", "bin", "Release", "net10.0", "haa.dll");
            if (File.Exists(siblingDll))
            {
                var dotnetExe = Path.Combine(parentDir, "HAA", ".tools", "dotnet", "dotnet.exe");
                if (File.Exists(dotnetExe))
                    return (dotnetExe, [siblingDll]);
            }
        }

        return null;
    }

    private static async Task<string?> ReadReadyLineAsync(Process process, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            var line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (line is null)
                return null;
            if (line.StartsWith("READY ", StringComparison.Ordinal))
                return line;
        }
        return null;
    }

    private static EngineRpcResponse OkResult<T>(
        string? id,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
        using var doc = JsonDocument.Parse(bytes);
        return new EngineRpcResponse("2.0", id, doc.RootElement.Clone(), null);
    }

    private sealed class MockEnginePipeServer : IAsyncDisposable
    {
        private readonly string _pipeName;
        private readonly Func<EngineRpcRequest, EngineRpcResponse> _handler;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loopTask;

        public MockEnginePipeServer(string pipeName, Func<EngineRpcRequest, EngineRpcResponse> handler)
        {
            _pipeName = pipeName;
            _handler = handler;
        }

        public void Start()
        {
            var initial = CreateListener();
            _loopTask = Task.Run(() => RunLoopAsync(initial));
        }

        private NamedPipeServerStream CreateListener() => new(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        private async Task RunLoopAsync(NamedPipeServerStream initial)
        {
            NamedPipeServerStream? active = initial;
            try
            {
                while (!_cts.IsCancellationRequested && active is not null)
                {
                    try
                    {
                        await active.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var connected = active;
                    active = _cts.IsCancellationRequested ? null : CreateListener();

                    await using (connected)
                    {
                        var frame = await EngineBridgeFraming.ReadFrameAsync(connected, _cts.Token).ConfigureAwait(false);
                        if (frame is null)
                            continue;

                        var req = JsonSerializer.Deserialize(frame, EngineBridgeJsonContext.Default.EngineRpcRequest)!;
                        var resp = _handler(req);
                        var outJson = JsonSerializer.Serialize(resp, EngineBridgeJsonContext.Default.EngineRpcResponse);
                        await EngineBridgeFraming.WriteFrameAsync(connected, outJson, _cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (active is not null)
                    await active.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            if (_loopTask is not null)
            {
                try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
        }
    }
}
