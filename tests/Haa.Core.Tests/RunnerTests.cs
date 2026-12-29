using System.Diagnostics;
using System.Xml.Linq;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.EngineBridge;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Primitives;
using Haa.Core.Runner;

namespace Haa.Core.Tests;

public static class RunnerTests
{
    private sealed class FakeMaaSession : IMaaSession
    {
        public string FrameworkVersion => "6.0.0-fake";
        public bool IsConnected { get; private set; }
        public bool IsAgentConnected { get; private set; }
        public string RunId { get; set; } = "";
        public MaaConnectOptions? LastConnectOptions { get; private set; }
        public List<MaaConnectOptions> ConnectAttempts { get; } = [];
        public List<(string Entry, string OverrideJson)> ExecutedTasks { get; } = [];
        public Func<IReadOnlyList<string>, CancellationToken, Task<bool>>? OnLoadResources { get; set; }
        public Func<MaaConnectOptions, CancellationToken, Task<bool>>? OnConnectController { get; set; }
        public Func<TimeSpan, CancellationToken, Task<bool>>? OnConnectAgent { get; set; }
        public Func<string, CancellationToken, Task<MaaTaskRunResult>>? OnRunTask { get; set; }
        public Action? OnDispose { get; set; }
        public bool StopRequested { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsDisposed { get; private set; }
        public int DisconnectAgentCallCount { get; private set; }
        public int CachedFrameCallCount { get; private set; }
        public List<int> CachedFrameMaxWidths { get; } = [];
        public MaaImageFrame? CachedFrameToReturn { get; set; }
        public int CaptureScreenCallCount { get; private set; }
        public Func<CancellationToken, Task<MaaImageFrame?>>? OnCaptureScreen { get; set; }
        public event Action<MaaEventMessage>? TaskerEvent;
        public event Action<StageTimingRecord>? StageTimingRecorded;
        public void EmitTaskerEvent(string message, string detailsJson = "{}")
            => TaskerEvent?.Invoke(new MaaEventMessage(message, detailsJson));
        public void EmitStageTiming(string stage, double durationMs, bool ok, string detail = "")
            => StageTimingRecorded?.Invoke(new StageTimingRecord(RunId, stage, durationMs, ok, detail));

        public void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw) { }

        public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default)
            => OnLoadResources is not null ? OnLoadResources(bundlePaths, ct) : Task.FromResult(bundlePaths.Count > 0);

        public async Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default)
        {
            LastConnectOptions = options;
            ConnectAttempts.Add(options);
            if (OnConnectController is not null)
            {
                var ok = await OnConnectController(options, ct).ConfigureAwait(false);
                IsConnected = ok;
                return ok;
            }
            IsConnected = true;
            return true;
        }

        public string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000)
            => "54321";

        public async Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            if (OnConnectAgent is not null)
            {
                var ok = await OnConnectAgent(timeout, ct).ConfigureAwait(false);
                IsAgentConnected = ok;
                return ok;
            }
            IsAgentConnected = true;
            return true;
        }

        public void DisconnectAgent()
        {
            DisconnectAgentCallCount++;
            IsAgentConnected = false;
        }

        public async Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default)
        {
            ExecutedTasks.Add((entry, pipelineOverrideJson));
            TaskerEvent?.Invoke(new MaaEventMessage("Tasker.Task.Starting", "{}"));
            if (OnRunTask is not null)
                return await OnRunTask(entry, ct);
            return new MaaTaskRunResult(true, MaaStatus.Succeeded);
        }

        public void PostStop() => StopRequested = true;
        public Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default)
        {
            CaptureScreenCallCount++;
            return OnCaptureScreen is not null
                ? OnCaptureScreen(ct)
                : Task.FromResult<MaaImageFrame?>(null);
        }
        public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320)
        {
            var startTs = Stopwatch.GetTimestamp();
            CachedFrameCallCount++;
            CachedFrameMaxWidths.Add(maxWidth);
            var frame = CachedFrameToReturn is null
                ? null
                : (maxWidth > 0 ? CachedFrameToReturn.Downscale(maxWidth) : CachedFrameToReturn);
            var ms = Math.Max(0.0, Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
            StageTimingRecorded?.Invoke(new StageTimingRecord(RunId, "screenshot", ms, frame is not null, $"cached_frame:maxW={maxWidth}"));
            return frame;
        }
        public (int Width, int Height)? GetResolution() => (1280, 720);
        public void Dispose()
        {
            Disposed = true;
            IsDisposed = true;
            OnDispose?.Invoke();
        }
    }

    private sealed class FakeRuntimeFactory(FakeMaaSession session) : IMaaRuntimeFactory
    {
        public IMaaSession CreateSession() => session;
    }

    private sealed class FakeAgentLauncher : IAgentProcessLauncher
    {
        public sealed class FakeHandle(bool waitForExitResult = true) : IAgentProcessHandle
        {
            public bool Killed { get; private set; }
            public bool Disposed { get; private set; }
            public bool HasExited => waitForExitResult || Killed;
            public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(waitForExitResult);
            public void KillTree() => Killed = true;
            public void Dispose() => Disposed = true;
        }

        public bool WaitForExitResult { get; set; } = true;
        public FakeHandle? LastHandle { get; private set; }
        public int StartCount { get; private set; }
        public string? LastRunId { get; private set; }
        public Action<string, bool>? LastOutputCallback { get; private set; }
        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine)
            => Start(pythonExe, agentScriptPath, identifier, workingDirectory, onOutputLine, runId: null);

        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine, string? runId)
        {
            StartCount++;
            LastRunId = runId;
            LastOutputCallback = onOutputLine;
            onOutputLine("16:00:00.000 | INFO  | AgentServer已启动", false);
            var handle = new FakeHandle(WaitForExitResult);
            LastHandle = handle;
            return handle;
        }
    }

    private sealed class FakePostActionSystem : IPostActionSystem
    {
        public List<string> Calls { get; } = [];
        public Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default) { Calls.Add("close_emu"); return Task.CompletedTask; }
        public Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default) { Calls.Add($"run:{programPath}"); return Task.CompletedTask; }
        public Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default) { Calls.Add($"other:{profileId}"); return Task.CompletedTask; }
        public Task CloseSoftwareAsync(CancellationToken ct = default) { Calls.Add("close_sw"); return Task.CompletedTask; }
        public Task ShutdownSystemAsync(CancellationToken ct = default) { Calls.Add("shutdown"); return Task.CompletedTask; }
    }

    private sealed class EmptyEnv : IEmulatorEnvironment
    {
        public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() => [];
        public string? ReadRegistryString(bool localMachine, string subKey, string valueName) => null;
        public bool FileExists(string path) => false;
        public bool DirectoryExists(string path) => false;
        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => [];
        public Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
            => Task.FromResult(new CommandResult(1, "", ""));
    }

    public static void Register(TestRunner runner, string repoRoot)
    {
        var doc = new InterfaceLoader().Load(Path.Combine(repoRoot, "assets"), "zh_cn");

        runner.AddAsync("Runner.Preflight_ZeroTasksFailsImmediatelyWithoutLocking", async () =>
        {
            var session = new FakeMaaSession();
            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            var logs = new List<HaaLogEntry>();
            taskRunner.LogEmitted += logs.Add;

            var profile = HaaProfile.CreateDefault();
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = false });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.PreflightFailed);
            Assert.False(outcome.Succeeded);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
            Assert.True(logs.Any(l => l.Level == LogLevel.Error && l.Message.Contains("未勾选任何任务")));
        });

        runner.AddAsync("Runner.Preflight_MissingAdbFailsImmediatelyAndStaysIdle", async () =>
        {
            var session = new FakeMaaSession();
            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());

            var profile = HaaProfile.CreateDefault();
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.PreflightFailed);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.AddAsync("Runner.FullFlow_ExecutesTasksAndPostActions", async () =>
        {
            var session = new FakeMaaSession();
            var agent = new FakeAgentLauncher();
            var postSys = new FakePostActionSystem();
            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), agent, postSys);

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Connection.LdExtrasEnabled = true;
            profile.PostAction.CloseController = true;
            profile.PostAction.ExitMode = PostActionExitMode.CloseSoftware;
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });
            profile.Tasks.Add(new TaskEntryConfig { Name = "领取奖励", Entry = "Reward.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.Equal(2, session.ExecutedTasks.Count);
            Assert.Equal("Startup.Entry", session.ExecutedTasks[0].Entry);
            Assert.Equal("Reward.Entry", session.ExecutedTasks[1].Entry);
            Assert.True((session.LastConnectOptions!.ScreencapMethods & MaaAdbScreencapMethods.EmulatorExtras) != 0);
            Assert.Equal(1, agent.StartCount);
            Assert.True(postSys.Calls.Contains("close_emu"));
            Assert.True(postSys.Calls.Contains("close_sw"));
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.AddAsync("Runner.Stop_CancelsRunningTaskCleanly", async () =>
        {
            var session = new FakeMaaSession();
            var started = new TaskCompletionSource();
            session.OnRunTask = async (_, ct) =>
            {
                started.TrySetResult();
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { }
                return new MaaTaskRunResult(false, MaaStatus.Cancelled);
            };

            var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var runTask = taskRunner.RunAsync(profile, doc);
            await started.Task;
            taskRunner.Stop();
            var outcome = await runTask;

            Assert.False(outcome.Succeeded);
            Assert.True(session.StopRequested);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.AddAsync("Runner.PostActionPolicy_RespectsSkipOnErrorAndMutualExclusion", async () =>
        {
            var sys = new FakePostActionSystem();
            var cfg = new PostActionConfig
            {
                CloseController = true,
                RunProgram = true,
                ProgramPath = "note.exe",
                ExitMode = PostActionExitMode.Shutdown,
                SkipOnError = true
            };

            // Failed run + SkipOnError -> executes nothing
            var skipped = await PostActionPolicy.ExecuteAsync(cfg, "dnplayer.exe", runSucceeded: false, sys);
            Assert.Equal(0, skipped.Count);
            Assert.Equal(0, sys.Calls.Count);

            // SetDoNothing clears all actions
            PostActionPolicy.SetDoNothing(cfg);
            Assert.True(PostActionPolicy.IsDoNothing(cfg));
            Assert.False(cfg.CloseController);
            Assert.False(cfg.RunProgram);
            Assert.Equal(PostActionExitMode.None, cfg.ExitMode);
        });

        runner.Add("Runner.LogCompactor_StripsAnsiAndCompactsRepeats", () =>
        {
            var c = new LogCompactor();
            var e1 = c.IngestRawLine("\x1b[32m16:00:01.000 | INFO  | 等待画面\x1b[0m");
            Assert.NotNull(e1);
            Assert.Equal(LogLevel.Info, e1!.Level);
            Assert.Equal("等待画面", e1.Message);

            var e2 = c.IngestRawLine("16:00:02.000 | INFO  | 等待画面");
            Assert.NotNull(e2);
            Assert.Contains("×2", e2!.Message);

            // Debug lines from Agent are suppressed in UI log stream
            var dbg = c.IngestRawLine("16:00:03.000 | DEBUG | 细节噪音");
            Assert.Null(dbg);
        });

        runner.Add("Runner.DebugCleanupService_RemovesExpiredAndOverCapImages", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-dbg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var now = DateTime.UtcNow;
                var oldLog = Path.Combine(dir, "old.log");
                File.WriteAllText(oldLog, "old");
                File.SetLastWriteTimeUtc(oldLog, now.AddDays(-5));

                for (int i = 0; i < 5; i++)
                {
                    var img = Path.Combine(dir, $"cap_{i}.png");
                    File.WriteAllBytes(img, [1, 2, 3]);
                    File.SetLastWriteTimeUtc(img, now.AddMinutes(-i));
                }

                var report = DebugCleanupService.Clean(dir, retentionDays: 1, maxImages: 2, nowUtc: now);
                Assert.Equal(4, report.DeletedFiles); // 1 old log + 3 over-cap images
                Assert.Equal(2, Directory.GetFiles(dir, "*.png").Length);
                Assert.False(File.Exists(oldLog));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Runner.ScheduledTaskService_TriggersOncePerMinuteAndDeduplicates", () =>
        {
            var cfg = new ScheduleConfig();
            cfg.EnsureSlotCount();
            Assert.Equal(8, cfg.Slots.Count);
            cfg.Slots[0].Enabled = true;
            cfg.Slots[0].Hour = 4;
            cfg.Slots[0].Minute = 5;

            var now = new DateTime(2026, 12, 9, 4, 5, 10);
            var svc = new ScheduledTaskService(() => cfg, () => now);
            var first = svc.EvaluateOnce();
            Assert.Equal(1, first.Count);
            Assert.Equal(0, first[0].Index);

            // Same minute -> deduped
            var second = svc.EvaluateOnce();
            Assert.Equal(0, second.Count);

            // Next day same minute -> fires again
            now = now.AddDays(1);
            var nextDay = svc.EvaluateOnce();
            Assert.Equal(1, nextDay.Count);
        });

        runner.AddAsync("Runner.Module12_HiddenDebugLogsNeverCaptureFramesAndLeaveZeroResidual", async () =>
        {
            var session = new FakeMaaSession
            {
                CachedFrameToReturn = new MaaImageFrame(1920, 1080, 3, new byte[1920 * 1080 * 3])
            };
            var agent = new FakeAgentLauncher();
            var taskRunner = new TaskRunner(
                repoRoot,
                new FakeRuntimeFactory(session),
                new EmulatorDiscovery(new EmptyEnv()),
                agent,
                new FakePostActionSystem());

            var logs = new List<HaaLogEntry>();
            taskRunner.LogEmitted += logs.Add;

            int debugCaptureDelta = -1;
            int debugEventCount = 0;
            session.OnRunTask = (_, _) =>
            {
                var before = session.CachedFrameCallCount;
                string[] debugEvents =
                [
                    "Node.Action.Starting",
                    "Node.PipelineNode.Succeeded",
                    "Node.Recognition.Succeeded",
                    "Node.NextList.Starting"
                ];
                for (int round = 0; round < 5; round++)
                {
                    foreach (var evt in debugEvents)
                    {
                        session.EmitTaskerEvent(evt, $"{{\"name\":\"CombatStep_{round}\"}}");
                        debugEventCount++;
                    }
                    agent.LastOutputCallback?.Invoke($"16:00:0{round}.000 | DEBUG | 隐藏调试跟踪 #{round}", false);
                    debugEventCount++;
                }
                debugCaptureDelta = session.CachedFrameCallCount - before;
                return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
            };

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.Equal(0, debugCaptureDelta, $"Hidden Debug events must trigger 0 frame captures, got {debugCaptureDelta}.");

            var residualDebugLogs = logs.Count(l => l.Level == LogLevel.Debug);
            var residualDebugFrames = logs.Count(l => l.Level == LogLevel.Debug && l.Thumbnail is not null);
            Assert.Equal(0, residualDebugLogs, $"Expected 0 hidden Debug log entries, got {residualDebugLogs}.");
            Assert.Equal(0, residualDebugFrames, $"Expected 0 residual Debug frames, got {residualDebugFrames}.");

            // Visible task completion still captures its bounded (<= 1280px) thumbnail normally
            Assert.Equal(1, session.CachedFrameCallCount, $"Expected exactly 1 visible task-end frame capture, got {session.CachedFrameCallCount}.");
            Assert.Equal(1280, session.CachedFrameMaxWidths[0]);
            var completionEntry = logs.FirstOrDefault(l => l.Level == LogLevel.Success && l.Message.Contains("完成任务"));
            Assert.NotNull(completionEntry);
            Assert.NotNull(completionEntry!.Thumbnail);
            Assert.Equal(1280, completionEntry.Thumbnail!.Width);
            Assert.Equal(720, completionEntry.Thumbnail.Height);

            Console.WriteLine($"    [Metric 1.2/Core] debugEvents={debugEventCount} debugFrameCaptures={debugCaptureDelta} residualDebugFrames={residualDebugFrames} visibleCaptures={session.CachedFrameCallCount} endThumb={completionEntry.Thumbnail.Width}x{completionEntry.Thumbnail.Height}");
        });

        runner.AddAsync("Runner.Module23_ScheduledTaskLoop_ContinuousExceptions_BoundedBackoffRateLimitedLogAndZeroBusyLoop", async () =>
        {
            int evalAttempts = 0;
            var errorLogs = new List<string>();
            var svc = new ScheduledTaskService(
                getSchedule: () =>
                {
                    Interlocked.Increment(ref evalAttempts);
                    throw new InvalidOperationException("Simulated continuous schedule failure");
                },
                clock: () => DateTime.UtcNow,
                pollInterval: TimeSpan.FromMilliseconds(20),
                initialErrorBackoff: TimeSpan.FromMilliseconds(30),
                maxErrorBackoff: TimeSpan.FromMilliseconds(120),
                errorLogMinInterval: TimeSpan.FromMilliseconds(160),
                onError: (msg, _) =>
                {
                    lock (errorLogs) errorLogs.Add(msg);
                });

            // Deterministic exponential backoff cap verification: 30 -> 60 -> 120 -> 120 -> 120
            Assert.Equal(30, (int)svc.ComputeErrorBackoff(1).TotalMilliseconds);
            Assert.Equal(60, (int)svc.ComputeErrorBackoff(2).TotalMilliseconds);
            Assert.Equal(120, (int)svc.ComputeErrorBackoff(3).TotalMilliseconds);
            Assert.Equal(120, (int)svc.ComputeErrorBackoff(8).TotalMilliseconds);

            var sw = Stopwatch.StartNew();
            svc.Start();
            await Task.Delay(420);
            await svc.StopAsync();
            sw.Stop();

            var count = Volatile.Read(ref evalAttempts);
            int logCount;
            lock (errorLogs) logCount = errorLogs.Count;

            // With 30+60+120+120+120=450ms backoff over ~420ms wall window, bounded to a handful of calls (zero busy-loop!)
            Assert.True(count >= 2 && count <= 10, $"Expected bounded backoff attempts in {sw.ElapsedMilliseconds}ms window, got {count}.");
            Assert.True(logCount >= 1 && logCount < count, $"Expected rate-limited error logs (1 <= logs < attempts), got logs={logCount}, attempts={count}.");

            Console.WriteLine($"    [Metric 2.3/LoopBackoff] windowMs={sw.ElapsedMilliseconds} evalCount={count} errorLogs={logCount} maxBackoffMs=120 busyLoop=false");
        });

        runner.Add("Runner.Module23_BuildWakeTaskXml_ParsesCleanlyAndEnablesWakeToRun", () =>
        {
            const string exePath = @"C:\Program Files\HAA & Co\HAA.exe";
            var xml = ScheduledTaskService.BuildWakeTaskXml(
                hour: 4,
                minute: 5,
                exePath: exePath,
                arguments: "--autorun --schedule-slot 1",
                description: "HAA 定时启动任务 1",
                startDate: new DateTime(2026, 12, 19));

            var parsed = XDocument.Parse(xml);
            var ns = ScheduledTaskService.TaskSchedulerNamespace;
            var root = parsed.Root;
            Assert.NotNull(root);
            Assert.Equal("Task", root!.Name.LocalName);
            Assert.Equal(ns, root.Name.Namespace);
            Assert.Equal("1.2", root.Attribute("version")?.Value);

            var settings = root.Element(ns + "Settings");
            Assert.NotNull(settings);
            Assert.Equal("true", settings!.Element(ns + "WakeToRun")?.Value);
            Assert.Equal("false", settings.Element(ns + "DisallowStartIfOnBatteries")?.Value);
            Assert.Equal("false", settings.Element(ns + "StopIfGoingOnBatteries")?.Value);
            Assert.Equal("IgnoreNew", settings.Element(ns + "MultipleInstancesPolicy")?.Value);

            var trigger = root.Element(ns + "Triggers")?.Element(ns + "CalendarTrigger");
            Assert.NotNull(trigger);
            Assert.Equal("2026-12-19T04:05:00", trigger!.Element(ns + "StartBoundary")?.Value);
            Assert.Equal("1", trigger.Element(ns + "ScheduleByDay")?.Element(ns + "DaysInterval")?.Value);

            var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
            Assert.NotNull(exec);
            Assert.Equal(exePath, exec!.Element(ns + "Command")?.Value);
            Assert.Equal("--autorun --schedule-slot 1", exec.Element(ns + "Arguments")?.Value);
            Assert.Equal(@"C:\Program Files\HAA & Co", exec.Element(ns + "WorkingDirectory")?.Value);

            Console.WriteLine("    [Metric 2.3/WakeXml] parsed=true wakeToRun=true startBoundary=2026-12-19T04:05:00");
        });

        runner.AddAsync("Runner.Module23_SyncWindowsWakeTasksAsync_CreatesXmlDeletesDisabledAndValidatesExitCodes", async () =>
        {
            var calls = new List<(string FileName, IReadOnlyList<string> Args, string? XmlContent, string? TempXmlPath)>();
            var fakeRunner = new FakeScheduledTaskCommandRunner((file, args) =>
            {
                string? xmlContent = null;
                string? tempPath = null;
                for (int i = 0; i < args.Count - 1; i++)
                {
                    if (args[i] == "/XML")
                    {
                        tempPath = args[i + 1];
                        Assert.True(File.Exists(tempPath), $"Temp XML must exist during schtasks /Create: {tempPath}");
                        xmlContent = File.ReadAllText(tempPath);
                    }
                }
                calls.Add((file, args.ToArray(), xmlContent, tempPath));
                return new ScheduledTaskCommandResult(0, "SUCCESS", "");
            });

            var cfg = new ScheduleConfig { WakeComputerAndLaunch = true };
            cfg.EnsureSlotCount();
            cfg.Slots[0].Enabled = true;
            cfg.Slots[0].Hour = 4;
            cfg.Slots[0].Minute = 5;
            cfg.Slots[2].Enabled = true;
            cfg.Slots[2].Hour = 18;
            cfg.Slots[2].Minute = 30;

            var createRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", fakeRunner);
            Assert.True(createRes.Ok, createRes.Message);
            Assert.Equal(2, createRes.CreatedTasks.Count);
            Assert.Equal(6, createRes.DeletedTasks.Count);
            Assert.Equal(8, calls.Count);

            var createCalls = calls.Where(c => c.Args.Contains("/Create")).ToList();
            Assert.Equal(2, createCalls.Count);
            foreach (var cc in createCalls)
            {
                Assert.NotNull(cc.XmlContent);
                var docXml = XDocument.Parse(cc.XmlContent!);
                var wakeEl = docXml.Root?.Element(ScheduledTaskService.TaskSchedulerNamespace + "Settings")
                    ?.Element(ScheduledTaskService.TaskSchedulerNamespace + "WakeToRun");
                Assert.Equal("true", wakeEl?.Value);
                Assert.False(File.Exists(cc.TempXmlPath!), "Temp XML must be cleaned up after schtasks /Create.");
            }

            // Disabling WakeComputerAndLaunch executes /Delete for all 8 slots
            calls.Clear();
            cfg.WakeComputerAndLaunch = false;
            var delRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", fakeRunner);
            Assert.True(delRes.Ok, delRes.Message);
            Assert.Equal(0, delRes.CreatedTasks.Count);
            Assert.Equal(8, delRes.DeletedTasks.Count);
            Assert.True(calls.All(c => c.Args.Contains("/Delete")));

            // Not-found on /Delete is idempotent (Ok=true), whereas Access Denied fails strictly (Ok=false)
            var notFoundRunner = new FakeScheduledTaskCommandRunner((_, _) =>
                new ScheduledTaskCommandResult(1, "", "ERROR: The system cannot find the file specified."));
            var idempotentDel = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", notFoundRunner);
            Assert.True(idempotentDel.Ok, idempotentDel.Message);

            var deniedRunner = new FakeScheduledTaskCommandRunner((_, _) =>
                new ScheduledTaskCommandResult(5, "", "ERROR: Access is denied."));
            cfg.WakeComputerAndLaunch = true;
            var deniedCreate = await ScheduledTaskService.SyncWindowsWakeTasksAsync(cfg, @"C:\HAA\HAA.exe", deniedRunner);
            Assert.False(deniedCreate.Ok);
            Assert.True(deniedCreate.Errors.Count >= 2);
            Assert.Contains("Access is denied", deniedCreate.Message);

            // Real async process runner check (no blocking WaitForExit)
            var okProc = await ProcessScheduledTaskCommandRunner.Instance.RunAsync(
                "cmd.exe", ["/c", "echo haa-async-ok"], TimeSpan.FromSeconds(5));
            Assert.Equal(0, okProc.ExitCode);
            Assert.Contains("haa-async-ok", okProc.StandardOutput);

            var failProc = await ProcessScheduledTaskCommandRunner.Instance.RunAsync(
                "cmd.exe", ["/c", "exit 7"], TimeSpan.FromSeconds(5));
            Assert.Equal(7, failProc.ExitCode);

            Console.WriteLine($"    [Metric 2.3/WakeSync] creates={createRes.CreatedTasks.Count} deletesOnDisable={delRes.DeletedTasks.Count} deniedErrors={deniedCreate.Errors.Count} asyncProcExitOk={okProc.ExitCode} asyncProcExitFail={failProc.ExitCode}");
        });

        runner.AddAsync("Runner.SyncWindowsWakeTasksAsync_DifferentialAndBoundedParallelSync", async () =>
        {
            static ScheduleConfig CloneSchedule(ScheduleConfig src) => new()
            {
                WakeComputerAndLaunch = src.WakeComputerAndLaunch,
                Slots = src.Slots.Select(s => new ScheduleSlotConfig
                {
                    Enabled = s.Enabled,
                    Hour = s.Hour,
                    Minute = s.Minute,
                    ProfileId = s.ProfileId,
                }).ToList()
            };

            // 1. Bounded concurrency + deterministic slot ordering (1..8) even when later slots finish faster
            int inFlight = 0;
            int peakInFlight = 0;
            var createdTempPaths = new System.Collections.Concurrent.ConcurrentBag<string>();
            var recordedSlots = new System.Collections.Concurrent.ConcurrentBag<(string TaskName, bool IsCreate)>();

            var parallelRunner = new FakeScheduledTaskCommandRunner(async (_, args, ct) =>
            {
                var current = Interlocked.Increment(ref inFlight);
                int observedPeak;
                do
                {
                    observedPeak = Volatile.Read(ref peakInFlight);
                    if (current <= observedPeak) break;
                } while (Interlocked.CompareExchange(ref peakInFlight, current, observedPeak) != observedPeak);

                try
                {
                    var tnIndex = -1;
                    for (int i = 0; i < args.Count - 1; i++)
                    {
                        if (args[i] == "/TN") tnIndex = i + 1;
                        if (args[i] == "/XML")
                        {
                            var xmlPath = args[i + 1];
                            Assert.True(File.Exists(xmlPath), $"Temp XML must exist during /Create: {xmlPath}");
                            createdTempPaths.Add(xmlPath);
                        }
                    }

                    var taskName = tnIndex >= 0 ? args[tnIndex] : "";
                    var slotNum = int.TryParse(taskName.Split('_').LastOrDefault(), out var n) ? n : 1;
                    // Reverse delay so slot 8 completes before slot 1
                    await Task.Delay(Math.Max(5, (9 - slotNum) * 8), ct);
                    recordedSlots.Add((taskName, args.Contains("/Create")));
                    return new ScheduledTaskCommandResult(0, "SUCCESS", "");
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            });

            var baseline = new ScheduleConfig { WakeComputerAndLaunch = true };
            baseline.EnsureSlotCount();
            baseline.Slots[0].Enabled = true;
            baseline.Slots[0].Hour = 4;
            baseline.Slots[0].Minute = 5;
            baseline.Slots[3].Enabled = true;
            baseline.Slots[3].Hour = 12;
            baseline.Slots[3].Minute = 15;
            baseline.Slots[7].Enabled = true;
            baseline.Slots[7].Hour = 21;
            baseline.Slots[7].Minute = 45;

            var coldRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                baseline,
                @"C:\HAA\HAA.exe",
                parallelRunner,
                previousSyncedSchedule: null,
                maxConcurrency: 4);

            Assert.True(coldRes.Ok, coldRes.Message);
            Assert.Equal(8, recordedSlots.Count);
            Assert.True(peakInFlight >= 2 && peakInFlight <= 4, $"Expected bounded concurrency in [2..4], got peak={peakInFlight}");
            Assert.True(
                coldRes.CreatedTasks.SequenceEqual(["HAA_Schedule_1", "HAA_Schedule_4", "HAA_Schedule_8"]),
                $"CreatedTasks must be in deterministic slot order: {string.Join(", ", coldRes.CreatedTasks)}");
            Assert.True(
                coldRes.DeletedTasks.SequenceEqual(["HAA_Schedule_2", "HAA_Schedule_3", "HAA_Schedule_5", "HAA_Schedule_6", "HAA_Schedule_7"]),
                $"DeletedTasks must be in deterministic slot order: {string.Join(", ", coldRes.DeletedTasks)}");
            foreach (var tempPath in createdTempPaths)
                Assert.False(File.Exists(tempPath), $"Temp XML leaked after parallel sync: {tempPath}");

            // 2. Differential sync: ProfileId-only change triggers 0 calls
            var diffCalls = new System.Collections.Concurrent.ConcurrentBag<(string TaskName, bool IsCreate)>();
            var diffRunner = new FakeScheduledTaskCommandRunner((_, args) =>
            {
                var tnIdx = Array.IndexOf(args.ToArray(), "/TN");
                var taskName = tnIdx >= 0 && tnIdx + 1 < args.Count ? args[tnIdx + 1] : "";
                diffCalls.Add((taskName, args.Contains("/Create")));
                return new ScheduledTaskCommandResult(0, "SUCCESS", "");
            });

            var profileOnlyEdit = CloneSchedule(baseline);
            profileOnlyEdit.Slots[0].ProfileId = "alt-profile";
            var profileRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                profileOnlyEdit,
                @"C:\HAA\HAA.exe",
                diffRunner,
                previousSyncedSchedule: baseline,
                maxConcurrency: 4);
            Assert.True(profileRes.Ok, profileRes.Message);
            Assert.Equal(0, diffCalls.Count);

            // 3. Differential sync: single-slot time edit triggers exactly 1 /Create call
            var singleTimeEdit = CloneSchedule(profileOnlyEdit);
            singleTimeEdit.Slots[0].Hour = 5;
            singleTimeEdit.Slots[0].Minute = 15;
            var timeEditRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                singleTimeEdit,
                @"C:\HAA\HAA.exe",
                diffRunner,
                previousSyncedSchedule: profileOnlyEdit,
                maxConcurrency: 4);
            Assert.True(timeEditRes.Ok, timeEditRes.Message);
            Assert.Equal(1, diffCalls.Count);
            Assert.True(timeEditRes.CreatedTasks.SequenceEqual(["HAA_Schedule_1"]));
            Assert.Equal(0, timeEditRes.DeletedTasks.Count);

            // 4. Differential sync: disabling wake-launch deletes only the 3 active slots
            diffCalls.Clear();
            var wakeOff = CloneSchedule(singleTimeEdit);
            wakeOff.WakeComputerAndLaunch = false;
            var wakeOffRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                wakeOff,
                @"C:\HAA\HAA.exe",
                diffRunner,
                previousSyncedSchedule: singleTimeEdit,
                maxConcurrency: 4);
            Assert.True(wakeOffRes.Ok, wakeOffRes.Message);
            Assert.Equal(3, diffCalls.Count);
            Assert.True(wakeOffRes.DeletedTasks.SequenceEqual(["HAA_Schedule_1", "HAA_Schedule_4", "HAA_Schedule_8"]));

            // 5. Failed sync preserves deterministic error order and retrying with null baseline forces full 8-slot resync
            var failRunner = new FakeScheduledTaskCommandRunner(async (_, args, ct) =>
            {
                var tnIdx = Array.IndexOf(args.ToArray(), "/TN");
                var taskName = tnIdx >= 0 && tnIdx + 1 < args.Count ? args[tnIdx + 1] : "";
                var slotNum = int.TryParse(taskName.Split('_').LastOrDefault(), out var n) ? n : 1;
                await Task.Delay(Math.Max(5, (9 - slotNum) * 5), ct);
                if (slotNum is 1 or 8)
                    return new ScheduledTaskCommandResult(5, "", $"Access denied on {taskName}");
                return new ScheduledTaskCommandResult(0, "SUCCESS", "");
            });

            var failedRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                singleTimeEdit,
                @"C:\HAA\HAA.exe",
                failRunner,
                previousSyncedSchedule: null,
                maxConcurrency: 4);
            Assert.False(failedRes.Ok);
            Assert.Equal(2, failedRes.Errors.Count);
            Assert.Contains("HAA_Schedule_1", failedRes.Errors[0]);
            Assert.Contains("HAA_Schedule_8", failedRes.Errors[1]);

            diffCalls.Clear();
            var retryFullRes = await ScheduledTaskService.SyncWindowsWakeTasksAsync(
                singleTimeEdit,
                @"C:\HAA\HAA.exe",
                diffRunner,
                previousSyncedSchedule: null,
                maxConcurrency: 4);
            Assert.True(retryFullRes.Ok, retryFullRes.Message);
            Assert.Equal(8, diffCalls.Count);

            Console.WriteLine($"    [Metric/WakeSyncParallel] peakInFlight={peakInFlight} coldCalls=8 profileCalls=0 timeEditCalls=1 wakeOffCalls=3 retryFullCalls=8");
        });

        runner.Add("Runner.Module23_AppLaunchOptionsAndSingleInstanceGuard_PreventsConcurrentDuplicates", () =>
        {
            var autoOpts = AppLaunchOptions.Parse(["--autorun", "--schedule-slot", "3"]);
            Assert.True(autoOpts.AutoRun);
            Assert.False(autoOpts.SmokeUi);
            Assert.Equal(2, autoOpts.ScheduleSlotIndex);

            var eqOpts = AppLaunchOptions.Parse(["--AUTORUN", "--schedule-slot=1"]);
            Assert.True(eqOpts.AutoRun);
            Assert.Equal(0, eqOpts.ScheduleSlotIndex);

            var smokeOpts = AppLaunchOptions.Parse(["--capture-ui", @"C:\tmp\shots"]);
            Assert.True(smokeOpts.SmokeUi);
            Assert.Equal(@"C:\tmp\shots", smokeOpts.CaptureUiDir);
            Assert.False(smokeOpts.AutoRun);

            var emptyOpts = AppLaunchOptions.Parse([]);
            Assert.False(emptyOpts.AutoRun);
            Assert.False(emptyOpts.SmokeUi);
            Assert.True(emptyOpts.ScheduleSlotIndex is null);

            // Verify production Host <-> Updater cross-process mutex name contract
            Assert.Equal(@"Global\HAA_INSTANCE_MUTEX", SingleInstanceGuard.DefaultMutexName);

            var uniqueMutex = $@"Global\HAA_TEST_SINGLE_INSTANCE_{Guid.NewGuid():N}";
            var activated = new ManualResetEventSlim(false);
            using (var primary = SingleInstanceGuard.TryAcquire(uniqueMutex))
            {
                Assert.True(primary.IsPrimaryInstance, "First instance must acquire single-instance Global mutex.");
                primary.StartActivationListener(() => activated.Set());

                using var duplicate = SingleInstanceGuard.TryAcquire(uniqueMutex);
                Assert.False(duplicate.IsPrimaryInstance, "Concurrent duplicate instance must be blocked.");
                Assert.True(duplicate.TrySignalPrimaryInstance(), "Duplicate instance should signal primary activation event.");
                Assert.True(activated.Wait(TimeSpan.FromSeconds(2)), "Primary instance must receive activation callback.");

                bool crossThreadPrimary = true;
                bool updaterWaitAcquiredWhileRunning = true;
                var t = new Thread(() =>
                {
                    using var dup2 = SingleInstanceGuard.TryAcquire(uniqueMutex);
                    crossThreadPrimary = dup2.IsPrimaryInstance;

                    // Mirror Haa.Updater's WaitOne check on the same Global mutex
                    using var updaterMutex = new Mutex(false, uniqueMutex);
                    updaterWaitAcquiredWhileRunning = updaterMutex.WaitOne(0, exitContext: false);
                    if (updaterWaitAcquiredWhileRunning)
                        updaterMutex.ReleaseMutex();
                });
                t.Start();
                t.Join();
                Assert.False(crossThreadPrimary, "Cross-thread concurrent duplicate instance must also be blocked.");
                Assert.False(updaterWaitAcquiredWhileRunning, "Updater mutex check must see Global mutex held while host is running.");
            }

            // After primary disposes, a fresh launch acquires cleanly
            using var relaunched = SingleInstanceGuard.TryAcquire(uniqueMutex);
            Assert.True(relaunched.IsPrimaryInstance, "Global mutex must be cleanly released when primary exits.");

            Console.WriteLine("    [Metric 2.3/SingleInstance] defaultMutex=Global\\HAA_INSTANCE_MUTEX primaryAcquired=true duplicateBlocked=true updaterContractHeld=true activationSignaled=true relaunchAcquired=true");
        });

        runner.AddAsync("Runner.Module40_StageTelemetry_CorrelatesRunIdWithoutRegressingDebugOrInstanceId", async () =>
        {
            var session = new FakeMaaSession
            {
                CachedFrameToReturn = new MaaImageFrame(1920, 1080, 3, new byte[1920 * 1080 * 3])
            };
            var agent = new FakeAgentLauncher();
            var taskRunner = new TaskRunner(
                repoRoot,
                new FakeRuntimeFactory(session),
                new EmulatorDiscovery(new EmptyEnv()),
                agent,
                new FakePostActionSystem());

            var recordedEvents = new List<StageTimingRecord>();
            var eventsLock = new object();
            taskRunner.StageTimingRecorded += rec =>
            {
                lock (eventsLock) recordedEvents.Add(rec);
            };

            var logs = new List<HaaLogEntry>();
            taskRunner.LogEmitted += logs.Add;

            int debugCaptureDelta = -1;
            session.OnRunTask = (_, _) =>
            {
                var before = session.CachedFrameCallCount;
                session.EmitTaskerEvent("Node.Recognition.Succeeded", "{\"name\":\"TelemetryProbe\"}");
                agent.LastOutputCallback?.Invoke("16:00:00.100 | DEBUG | [Telemetry] runId=probe stage=ocr durationMs=1.23 ok=true", false);
                debugCaptureDelta = session.CachedFrameCallCount - before;
                return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
            };

            // Include duplicate InstanceId to confirm 1.3 uniqueness + writeback remains intact
            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { InstanceId = "dup-1", Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });
            profile.Tasks.Add(new TaskEntryConfig { InstanceId = "dup-1", Name = "领取奖励", Entry = "Reward.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.True(!string.IsNullOrWhiteSpace(outcome.RunId), "RunId must be minted and non-empty.");
            Assert.Equal(outcome.RunId, session.RunId);
            Assert.Equal(outcome.RunId, agent.LastRunId);

            // Preserve 1.3 InstanceId uniqueness
            Assert.True(profile.Tasks[0].InstanceId != profile.Tasks[1].InstanceId, "Duplicate InstanceId must be deduplicated.");
            Assert.Equal(TaskRunState.Succeeded, outcome.TaskStates[profile.Tasks[0].InstanceId]);
            Assert.Equal(TaskRunState.Succeeded, outcome.TaskStates[profile.Tasks[1].InstanceId]);

            // Preserve 1.2 zero hidden Debug capture / residual frames
            Assert.Equal(0, debugCaptureDelta, $"Hidden Debug events must trigger 0 captures, got {debugCaptureDelta}.");
            Assert.Equal(0, logs.Count(l => l.Level == LogLevel.Debug));
            Assert.Equal(0, logs.Count(l => l.Level == LogLevel.Debug && l.Thumbnail is not null));

            // Verify telemetry records on both outcome and event stream
            Assert.NotNull(outcome.StageTimings);
            var timings = outcome.StageTimings!;
            List<StageTimingRecord> eventsSnapshot;
            lock (eventsLock) eventsSnapshot = recordedEvents.ToList();

            Assert.Equal(timings.Count, eventsSnapshot.Count);
            Assert.True(timings.All(t => t.RunId == outcome.RunId), "All stage timings must correlate to outcome.RunId.");
            Assert.True(timings.All(t => t.DurationMs >= 0.0), "All stage timings must have non-negative durationMs.");
            Assert.True(timings.Any(t => t.Stage == "startup" && t.Ok), "Missing startup stage timing.");
            Assert.True(timings.Any(t => t.Stage == "screenshot" && t.Ok), "Missing screenshot stage timing.");
            Assert.True(timings.Any(t => t.Stage == "summary" && t.Ok), "Missing summary stage timing.");
            Assert.True(timings.Any(t => t.Stage == "stop" && t.Ok), "Missing stop stage timing.");

            foreach (var rec in timings)
            {
                var line = rec.ToTelemetryLine();
                Assert.Contains($"[Telemetry] runId={outcome.RunId} stage={rec.Stage} durationMs=", line);
            }

            // Second run must mint a distinct runId
            var outcome2 = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome2.Succeeded, outcome2.Summary);
            Assert.True(!string.IsNullOrWhiteSpace(outcome2.RunId));
            Assert.True(outcome2.RunId != outcome.RunId, "Each run must mint a unique runId.");

            // Direct NativeMaaSession telemetry check (constructor/TryGetCachedFrame/Dispose, zero duplicate stop)
            var nativeDir = Path.Combine(repoRoot, "runtime", "maafw");
            if (Directory.Exists(nativeDir))
            {
                MaaNative.RegisterNativeSearchPaths(nativeDir);
                var nativeEvents = new List<StageTimingRecord>();
                using (var native = new NativeMaaSession())
                {
                    native.RunId = "native-test-1";
                    native.StageTimingRecorded += nativeEvents.Add;
                    Assert.True(native.TryGetCachedFrame() is null);
                    native.Dispose();
                    native.Dispose(); // idempotent: must not emit duplicate stop record
                }
                Assert.Equal(1, nativeEvents.Count(e => e.Stage == "stop" && e.Detail == "dispose"));
                Assert.True(nativeEvents.All(e => e.RunId == "native-test-1" && e.DurationMs >= 0.0));
            }

            var startupMs = timings.First(t => t.Stage == "startup").DurationMs;
            var shotMs = timings.First(t => t.Stage == "screenshot").DurationMs;
            var stopMs = timings.First(t => t.Stage == "stop").DurationMs;
            Console.WriteLine($"    [Metric 4.0/Telemetry] runId={outcome.RunId} stages={timings.Count} startupMs={startupMs:0.00} screenshotMs={shotMs:0.00} stopMs={stopMs:0.00} debugCaptures={debugCaptureDelta} uniqueRunId=true");
        });

        runner.Add("Runner.P1_2_SingleInstanceGuard_ForwardsScheduleTriggerPayloadOverIpcAndKeepsActivationCompat", () =>
        {
            var uniqueMutex = $@"Global\HAA_TEST_P12_IPC_{Guid.NewGuid():N}";
            var receivedPayloads = new List<ScheduleTriggerPayload>();
            var payloadLock = new object();
            var firstPayloadArrived = new ManualResetEventSlim(false);
            var secondPayloadArrived = new ManualResetEventSlim(false);
            int activationCount = 0;
            var activated = new ManualResetEventSlim(false);

            using (var primary = SingleInstanceGuard.TryAcquire(uniqueMutex))
            {
                Assert.True(primary.IsPrimaryInstance);
                primary.StartActivationListener(
                    onActivationRequested: () =>
                    {
                        Interlocked.Increment(ref activationCount);
                        activated.Set();
                    },
                    onScheduleTriggerReceived: payload =>
                    {
                        int count;
                        lock (payloadLock)
                        {
                            receivedPayloads.Add(payload);
                            count = receivedPayloads.Count;
                        }
                        if (count == 1) firstPayloadArrived.Set();
                        else if (count >= 2) secondPayloadArrived.Set();
                    });

                using var secondary = SingleInstanceGuard.TryAcquire(uniqueMutex);
                Assert.False(secondary.IsPrimaryInstance);

                var ts1 = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                var p1 = new ScheduleTriggerPayload(AutoRun: true, ScheduleSlotIndex: 2, TriggeredAtLocal: ts1);
                Assert.True(secondary.TrySignalPrimaryInstance(p1), "Secondary --autorun must forward IPC payload to primary.");
                Assert.True(firstPayloadArrived.Wait(TimeSpan.FromSeconds(3)), "Primary did not receive first IPC payload.");

                var ts2 = new DateTime(2026, 12, 20, 4, 6, 8, DateTimeKind.Local);
                var p2 = new ScheduleTriggerPayload(AutoRun: true, ScheduleSlotIndex: 4, TriggeredAtLocal: ts2);
                Assert.True(secondary.TrySignalPrimaryInstance(p2), "Rapid second IPC payload must also succeed.");
                Assert.True(secondPayloadArrived.Wait(TimeSpan.FromSeconds(3)), "Primary did not receive second IPC payload.");

                // Schedule IPC forwarding must NOT spuriously fire interactive activation callback
                Assert.Equal(0, Volatile.Read(ref activationCount));

                // Interactive activation event remains 100% backward compatible
                Assert.True(secondary.TrySignalPrimaryInstance());
                Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
                Assert.Equal(1, Volatile.Read(ref activationCount));

                lock (payloadLock)
                {
                    Assert.Equal(2, receivedPayloads.Count);
                    Assert.True(receivedPayloads[0].AutoRun);
                    Assert.Equal(2, receivedPayloads[0].ScheduleSlotIndex);
                    Assert.Equal(ts1, receivedPayloads[0].TriggeredAtLocal);
                    Assert.True(receivedPayloads[1].AutoRun);
                    Assert.Equal(4, receivedPayloads[1].ScheduleSlotIndex);
                    Assert.Equal(ts2, receivedPayloads[1].TriggeredAtLocal);
                }
            }

            Console.WriteLine("    [Metric P1-2/Core-IPC] forwardedPayloads=2 activationCompat=true");
        });

        runner.Add("Runner.P1_2_ScheduledTaskService_LateWakeCatchUp_GraceWindowMidnightWrapDedupAndDisabledGuards", () =>
        {
            // 1. Cross-minute late wake: 04:04:55 -> 04:06:05 triggers 04:05 enabled slot exactly ONCE; subsequent eval & IPC deduped
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = true;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                var now = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);

                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                var lateFired = svc.EvaluateOnce();
                Assert.Equal(1, lateFired.Count);
                Assert.Equal(0, lateFired[0].Index);

                // Subsequent eval & warm IPC with same (date, slot, HH:mm) -> 0 duplicates
                now = new DateTime(2026, 12, 20, 4, 6, 20, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                var dupIpc = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 6, 25, DateTimeKind.Local)));
                Assert.False(dupIpc.ShouldRun);
                Assert.Equal("duplicate", dupIpc.SkipReason);
                Assert.Equal("2026-12-20|0|04:05", dupIpc.DedupKey);
            }

            // 2. Grace window boundary: inclusive 15m00s fires once; beyond 15m01s fires 0 times
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = true;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                // Beyond window (04:04:55 -> 04:20:01) -> 0 fires
                var nowBeyond = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svcBeyond = new ScheduledTaskService(() => cfg, () => nowBeyond);
                Assert.Equal(0, svcBeyond.EvaluateOnce().Count);
                nowBeyond = new DateTime(2026, 12, 20, 4, 20, 1, DateTimeKind.Local);
                Assert.Equal(0, svcBeyond.EvaluateOnce().Count);

                // Exact inclusive boundary (04:04:55 -> 04:20:00) -> 1 fire
                var nowExact = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svcExact = new ScheduledTaskService(() => cfg, () => nowExact);
                Assert.Equal(0, svcExact.EvaluateOnce().Count);
                nowExact = new DateTime(2026, 12, 20, 4, 20, 0, DateTimeKind.Local);
                Assert.Equal(1, svcExact.EvaluateOnce().Count);
            }

            // 3. Midnight wraparound (23:58:50 -> 00:02:10) triggers 23:59 slot once and retains yesterday's key against double-fire
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[1].Enabled = true;
                cfg.Slots[1].Hour = 23;
                cfg.Slots[1].Minute = 59;

                var now = new DateTime(2026, 12, 19, 23, 58, 50, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 0, 2, 10, DateTimeKind.Local);
                var midnightHit = svc.EvaluateOnce();
                Assert.Equal(1, midnightHit.Count);
                Assert.Equal(1, midnightHit[0].Index);

                // Next poll & IPC after midnight must still dedup against 2026-12-19|1|23:59
                now = new DateTime(2026, 12, 20, 0, 2, 25, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);
                var dupMidnightIpc = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 1, new DateTime(2026, 12, 20, 0, 2, 30, DateTimeKind.Local)));
                Assert.False(dupMidnightIpc.ShouldRun);
                Assert.Equal("duplicate", dupMidnightIpc.SkipReason);
                Assert.Equal("2026-12-19|1|23:59", dupMidnightIpc.DedupKey);
            }

            // 4. Unified dedup: external cold/IPC claim BEFORE EvaluateOnce prevents both exact-minute and late-wake duplicates
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = true;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                var now = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                var claim = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 5, 5, DateTimeKind.Local)));
                Assert.True(claim.ShouldRun);
                Assert.Equal("2026-12-20|0|04:05", claim.DedupKey);

                // Regular eval at 04:05:20 -> 0
                now = new DateTime(2026, 12, 20, 4, 5, 20, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                // Late-wake eval at 04:06:05 -> 0
                now = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                // Second external IPC trigger -> 0
                var dup2 = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 6, 10, DateTimeKind.Local)));
                Assert.False(dup2.ShouldRun);
                Assert.Equal("duplicate", dup2.SkipReason);
            }

            // 5. Disabled-slot & all-slots-disabled guards -> 0 fires everywhere
            {
                var cfg = new ScheduleConfig();
                cfg.EnsureSlotCount();
                cfg.Slots[0].Enabled = false;
                cfg.Slots[0].Hour = 4;
                cfg.Slots[0].Minute = 5;

                var now = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
                var svc = new ScheduledTaskService(() => cfg, () => now);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                now = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
                Assert.Equal(0, svc.EvaluateOnce().Count);

                var disabledSlotDecision = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local)));
                Assert.False(disabledSlotDecision.ShouldRun);
                Assert.Equal("slot_disabled", disabledSlotDecision.SkipReason);

                var allDisabledBareDecision = svc.TryClaimExternalTrigger(
                    new ScheduleTriggerPayload(true, null, new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local)));
                Assert.False(allDisabledBareDecision.ShouldRun);
                Assert.Equal("schedule_disabled", allDisabledBareDecision.SkipReason);
            }

            Console.WriteLine("    [Metric P1-2/Core-LateWake] lateWakeHit=1 beyondWindow=0 midnightWrapHit=1 unifiedDup=0 disabledSlot=0 allDisabled=0");
        });

        runner.AddAsync("Runner.LaunchEmulatorOnConnectFail_RebuildsOptionsAndResolvesLiveLdPidOnRetry", async () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-runner-ldretry-{Guid.NewGuid():N}");
            try
            {
                var pyDir = Path.Combine(tempRoot, "runtime", "python");
                var agentDir = Path.Combine(tempRoot, "agent");
                var resDir = Path.Combine(tempRoot, "assets", "resource", "base");
                Directory.CreateDirectory(pyDir);
                Directory.CreateDirectory(agentDir);
                Directory.CreateDirectory(resDir);
                File.WriteAllText(Path.Combine(pyDir, "python.exe"), "");
                File.WriteAllText(Path.Combine(agentDir, "main.py"), "");

                var testDoc = doc with
                {
                    Resources = [new InterfaceResourceConfig("TestRes", "TestRes", "", [resDir], [])],
                    Agent = new InterfaceAgentConfig("python", ["agent/main.py"], ""),
                };

                var emulatorLaunched = false;
                var preLaunchResolveCalls = 0;
                var postLaunchResolveCalls = 0;
                var builder = new MaaConnectOptionsBuilder(
                    ensureTcpConnectedAsync: (_, _, _) => Task.FromResult(true),
                    resolveLdPlayerPidAsync: (_, _, _, _) =>
                    {
                        if (emulatorLaunched)
                        {
                            postLaunchResolveCalls++;
                            return Task.FromResult<(string?, int?)>((@"D:\LDPlayer9", 9123));
                        }
                        preLaunchResolveCalls++;
                        return Task.FromResult<(string?, int?)>((@"D:\LDPlayer9", null));
                    },
                    resolveMuMuInstallDir: (_, _, _) => null);

                var session = new FakeMaaSession();
                session.OnConnectController = (_, _) => Task.FromResult(emulatorLaunched);

                var taskRunner = new TaskRunner(
                    tempRoot,
                    new FakeRuntimeFactory(session),
                    new EmulatorDiscovery(new EmptyEnv()),
                    new FakeAgentLauncher(),
                    new FakePostActionSystem(),
                    launchEmulatorFunc: (_, _) =>
                    {
                        emulatorLaunched = true;
                        return true;
                    },
                    connectOptionsBuilder: builder);

                var logs = new List<HaaLogEntry>();
                taskRunner.LogEmitted += logs.Add;

                var profile = HaaProfile.CreateDefault();
                profile.Resource = "TestRes";
                profile.Connection.PresetName = "雷电模拟器";
                profile.Connection.AdbPath = @"D:\LDPlayer9\adb.exe";
                profile.Connection.Address = "emulator-5554";
                profile.Connection.EmulatorPath = @"D:\LDPlayer9\dnplayer.exe";
                profile.Connection.LdExtrasEnabled = true;
                profile.Connection.LdInstallDir = @"D:\LDPlayer9";
                profile.Connection.LdIndex = 0;
                profile.Connection.ScreencapMethod = MaaAdbScreencapMethods.Encode;
                profile.Connection.RestartAdbServerOnFail = false;
                profile.Connection.LaunchEmulatorOnConnectFail = true;
                profile.Connection.EmulatorLaunchWaitSeconds = 5;
                profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var outcome = await taskRunner.RunAsync(profile, testDoc);
                Assert.True(outcome.Succeeded, outcome.Summary);
                Assert.True(emulatorLaunched, "Emulator should have been launched after initial connect failure.");
                Assert.True(preLaunchResolveCalls >= 1, "Expected initial LDPlayer PID resolution attempt.");
                Assert.Equal(1, postLaunchResolveCalls);
                Assert.Equal(2, session.ConnectAttempts.Count);

                // Initial attempt: LDPlayer not running yet -> no extras block and no EmulatorExtras screencap bit
                Assert.Equal("{}", session.ConnectAttempts[0].ConfigJson);
                Assert.Equal(MaaAdbScreencapMethods.Encode, session.ConnectAttempts[0].ScreencapMethods);

                // Post-launch retry: LDPlayer PID resolved -> ld block present and EmulatorExtras screencap bit enabled
                Assert.Contains("\"ld\"", session.ConnectAttempts[1].ConfigJson);
                Assert.Contains("\"pid\":9123", session.ConnectAttempts[1].ConfigJson);
                Assert.Equal(MaaAdbScreencapMethods.Encode | MaaAdbScreencapMethods.EmulatorExtras, session.ConnectAttempts[1].ScreencapMethods);

                // Diagnostic logs emitted for both initial fallback and post-launch activation
                Assert.True(logs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("未解析到运行中的雷电进程")),
                    "Expected initial LDPlayer fallback warning log.");
                Assert.True(logs.Any(l => l.Level == LogLevel.Info && l.Message.Contains("PID=9123")),
                    "Expected post-launch LDPlayer activation log with resolved PID.");
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        });

        runner.AddAsync("Runner.SerializedTeardown_KeepsStoppingAndBlocksNextSessionUntilCleanupFinishes", async () =>
        {
            var events = new List<string>();
            var eventsLock = new object();
            void Record(string ev) { lock (eventsLock) events.Add(ev); }

            var allowTeardownFinish = new ManualResetEventSlim(false);
            var teardownStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionCreateCount = 0;

            var session1 = new FakeMaaSession
            {
                OnDispose = () =>
                {
                    Record("session1:dispose_start");
                    teardownStarted.TrySetResult();
                    allowTeardownFinish.Wait(TimeSpan.FromSeconds(10));
                    Record("session1:dispose_end");
                }
            };
            var session2 = new FakeMaaSession
            {
                OnDispose = () => Record("session2:dispose")
            };

            var factory = new DelegateRuntimeFactory(() =>
            {
                var n = Interlocked.Increment(ref sessionCreateCount);
                Record($"session{n}:create");
                return n == 1 ? session1 : session2;
            });

            var agentLauncher = new BlockingAgentLauncher(
                onDispose: () =>
                {
                    Record("agent1:dispose");
                });

            var taskRunner = new TaskRunner(
                repoRoot,
                factory,
                new EmulatorDiscovery(new EmptyEnv()),
                agentLauncher,
                new FakePostActionSystem());

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var run1Task = taskRunner.RunAsync(profile, doc);
            var entered = await Task.WhenAny(teardownStarted.Task, Task.Delay(5000));
            Assert.True(ReferenceEquals(entered, teardownStarted.Task), "Run 1 did not enter session Dispose teardown.");

            // Wait past the old 2.5s premature Idle timeout to confirm Phase stays Stopping and no overlap is possible.
            await Task.Delay(2700);
            Assert.Equal(RunnerPhase.Stopping, taskRunner.Phase);
            Assert.True(taskRunner.IsBusy);

            // A concurrent RunAsync attempt while teardown is active must not create a second native session.
            var overlappedAttempt = await taskRunner.RunAsync(profile, doc);
            Assert.False(overlappedAttempt.Succeeded);
            Assert.True(overlappedAttempt.PreflightFailed);
            Assert.Equal(1, Volatile.Read(ref sessionCreateCount));

            // Allow teardown to finish, then immediately run session 2.
            allowTeardownFinish.Set();
            var outcome1 = await run1Task;
            Assert.True(outcome1.Succeeded, outcome1.Summary);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);

            var outcome2 = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome2.Succeeded, outcome2.Summary);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
            Assert.Equal(2, Volatile.Read(ref sessionCreateCount));

            List<string> snapshot;
            lock (eventsLock) snapshot = events.ToList();
            var idxAgent1Dispose = snapshot.IndexOf("agent1:dispose");
            var idxSession1DisposeEnd = snapshot.IndexOf("session1:dispose_end");
            var idxSession2Create = snapshot.IndexOf("session2:create");
            Assert.True(idxAgent1Dispose >= 0 && idxSession1DisposeEnd > idxAgent1Dispose, $"Unexpected teardown order: {string.Join(" -> ", snapshot)}");
            Assert.True(idxSession2Create > idxSession1DisposeEnd, $"Session 2 created before Session 1 Dispose completed: {string.Join(" -> ", snapshot)}");
        });

        runner.AddAsync("Runner.NativeMaaSession_ConnectAgentTimeout_DisconnectsAndWaitsForWorkerBeforeDestroy", async () =>
        {
            // 1. Timeout path: Disconnect is called and ConnectAgentCoreAsync waits for worker exit before returning false.
            {
                var session = NativeMaaSession.CreateForAgentSyncTest(new nint(0x1111));
                var connectEntered = new ManualResetEventSlim(false);
                var disconnectCalled = new ManualResetEventSlim(false);
                var workerExited = 0;

                var ok = await session.ConnectAgentCoreAsync(
                    timeout: TimeSpan.FromMilliseconds(40),
                    ct: CancellationToken.None,
                    setTimeout: (_, _) => { },
                    connect: _ =>
                    {
                        connectEntered.Set();
                        disconnectCalled.Wait(TimeSpan.FromSeconds(5));
                        Thread.Sleep(60);
                        Volatile.Write(ref workerExited, 1);
                        return false;
                    },
                    disconnect: _ => disconnectCalled.Set(),
                    timeoutBuffer: TimeSpan.FromMilliseconds(10));

                Assert.False(ok);
                Assert.True(connectEntered.IsSet);
                Assert.True(disconnectCalled.IsSet);
                Assert.Equal(1, Volatile.Read(ref workerExited), "ConnectAgentCoreAsync returned before native connect worker exited.");
            }

            // 2. Concurrent Destroy path: DestroyAgentClientCore calls Disconnect and waits for worker exit before Destroy.
            {
                var session = NativeMaaSession.CreateForAgentSyncTest(new nint(0x2222));
                var order = new List<string>();
                var orderLock = new object();
                void Record(string s) { lock (orderLock) order.Add(s); }

                var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var disconnectCalled = new ManualResetEventSlim(false);

                var connectTask = session.ConnectAgentCoreAsync(
                    timeout: TimeSpan.FromSeconds(5),
                    ct: CancellationToken.None,
                    setTimeout: (_, _) => { },
                    connect: _ =>
                    {
                        Record("connect_enter");
                        connectEntered.TrySetResult();
                        disconnectCalled.Wait(TimeSpan.FromSeconds(5));
                        Thread.Sleep(60);
                        Record("connect_exit");
                        return false;
                    },
                    disconnect: _ =>
                    {
                        Record("disconnect");
                        disconnectCalled.Set();
                    },
                    timeoutBuffer: TimeSpan.FromMilliseconds(10));

                await connectEntered.Task;

                session.DestroyAgentClientCore(
                    disconnect: _ =>
                    {
                        Record("destroy_disconnect");
                        disconnectCalled.Set();
                    },
                    destroy: _ => Record("destroy"));

                var connectResult = await connectTask;
                Assert.False(connectResult);

                List<string> snapshot;
                lock (orderLock) snapshot = order.ToList();
                var idxExit = snapshot.IndexOf("connect_exit");
                var idxDestroy = snapshot.IndexOf("destroy");
                Assert.True(idxExit >= 0 && idxDestroy > idxExit, $"Destroy ran before connect worker exited: {string.Join(" -> ", snapshot)}");
            }
        });

        runner.AddAsync("Runner.Startup_ParallelizesResourceAgentAndControllerStages", async () =>
        {
            var session = new FakeMaaSession();
            var agent = new FakeAgentLauncher();
            var taskRunner = new TaskRunner(
                repoRoot,
                new FakeRuntimeFactory(session),
                new EmulatorDiscovery(new EmptyEnv()),
                agent,
                new FakePostActionSystem());

            int inFlight = 0;
            int maxInFlight = 0;
            var allThreeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            void RecordEnter()
            {
                var current = Interlocked.Increment(ref inFlight);
                int prev;
                do { prev = Volatile.Read(ref maxInFlight); }
                while (current > prev && Interlocked.CompareExchange(ref maxInFlight, current, prev) != prev);
                if (current == 3)
                    allThreeEntered.TrySetResult();
            }

            async Task<bool> SimulateStageAsync(string detail, int delayMs, CancellationToken ct)
            {
                var sw = Stopwatch.StartNew();
                RecordEnter();
                try
                {
                    // Wait briefly for all 3 startup stages to be in-flight together; fails if executed sequentially.
                    var overlap = await Task.WhenAny(allThreeEntered.Task, Task.Delay(1500, ct)).ConfigureAwait(false);
                    if (overlap != allThreeEntered.Task)
                        throw new InvalidOperationException($"Startup stage '{detail}' did not overlap with sibling stages (maxInFlight={Volatile.Read(ref maxInFlight)}).");

                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                    sw.Stop();
                    session.EmitStageTiming("startup", sw.Elapsed.TotalMilliseconds, true, detail);
                }
            }

            session.OnLoadResources = (bundles, ct) => SimulateStageAsync($"load_resources:bundles={bundles.Count}", 160, ct);
            session.OnConnectAgent = (_, ct) => SimulateStageAsync("connect_agent", 160, ct);
            session.OnConnectController = (_, ct) => SimulateStageAsync("connect_controller", 160, ct);

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var outcome = await taskRunner.RunAsync(profile, doc);
            Assert.True(outcome.Succeeded, outcome.Summary);
            Assert.Equal(3, Volatile.Read(ref maxInFlight), $"Expected all 3 startup stages to overlap concurrently, got maxInFlight={maxInFlight}.");

            Assert.NotNull(outcome.StageTimings);
            var timings = outcome.StageTimings!;
            var loadRec = timings.FirstOrDefault(t => t.Stage == "startup" && t.Detail.StartsWith("load_resources", StringComparison.Ordinal));
            var agentRec = timings.FirstOrDefault(t => t.Stage == "startup" && t.Detail == "connect_agent");
            var ctrlRec = timings.FirstOrDefault(t => t.Stage == "startup" && t.Detail == "connect_controller");
            var readyRec = timings.FirstOrDefault(t => t.Stage == "startup" && t.Detail == "ready");

            Assert.NotNull(loadRec);
            Assert.NotNull(agentRec);
            Assert.NotNull(ctrlRec);
            Assert.NotNull(readyRec);
            Assert.True(timings.All(t => t.RunId == outcome.RunId));

            var sumMs = loadRec!.DurationMs + agentRec!.DurationMs + ctrlRec!.DurationMs;
            Assert.True(readyRec!.DurationMs < sumMs * 0.75,
                $"Expected parallel startup duration ({readyRec.DurationMs:0.0} ms) to be significantly below sequential sum ({sumMs:0.0} ms).");

            Console.WriteLine($"    [Metric StartupParallel] loadMs={loadRec.DurationMs:0.0} agentMs={agentRec.DurationMs:0.0} ctrlMs={ctrlRec.DurationMs:0.0} sumMs={sumMs:0.0} totalStartupMs={readyRec.DurationMs:0.0} speedup={sumMs / Math.Max(1.0, readyRec.DurationMs):0.00}x maxConcurrency={maxInFlight}");
        });

        runner.AddAsync("Runner.Startup_SingleStageFailure_CancelsSiblingsAndCleansUpAgentProcess", async () =>
        {
            // Case 1: Controller fails while resource & agent stages are running -> cancels siblings & cleans up agent process
            {
                var session = new FakeMaaSession();
                var agent = new FakeAgentLauncher { WaitForExitResult = false };
                var taskRunner = new TaskRunner(
                    repoRoot,
                    new FakeRuntimeFactory(session),
                    new EmulatorDiscovery(new EmptyEnv()),
                    agent,
                    new FakePostActionSystem());

                var resourceCanceled = false;
                var agentCanceled = false;
                var resourceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var agentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                session.OnLoadResources = async (_, ct) =>
                {
                    resourceStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        return true;
                    }
                    catch (OperationCanceledException)
                    {
                        resourceCanceled = true;
                        throw;
                    }
                };

                session.OnConnectAgent = async (_, ct) =>
                {
                    agentStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        return true;
                    }
                    catch (OperationCanceledException)
                    {
                        agentCanceled = true;
                        throw;
                    }
                };

                session.OnConnectController = async (_, _) =>
                {
                    await Task.WhenAll(resourceStarted.Task, agentStarted.Task).ConfigureAwait(false);
                    return false;
                };

                var profile = HaaProfile.CreateDefault();
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "emulator-5554";
                profile.Connection.RestartAdbServerOnFail = false;
                profile.Connection.LaunchEmulatorOnConnectFail = false;
                profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var sw = Stopwatch.StartNew();
                var outcome = await taskRunner.RunAsync(profile, doc);
                sw.Stop();

                Assert.False(outcome.Succeeded);
                Assert.False(outcome.PreflightFailed);
                Assert.Contains("设备连接失败", outcome.Summary);
                Assert.True(resourceCanceled, "Resource stage must be canceled promptly when controller stage fails.");
                Assert.True(agentCanceled, "Agent stage must be canceled promptly when controller stage fails.");
                Assert.True(sw.ElapsedMilliseconds < 3000, $"Expected fast cancellation teardown, took {sw.ElapsedMilliseconds}ms.");
                Assert.NotNull(agent.LastHandle);
                Assert.True(agent.LastHandle!.Killed, "Unexited agent process must be force-killed on startup failure.");
                Assert.True(agent.LastHandle.Disposed, "Agent process handle must be disposed on startup failure.");
                Assert.True(session.DisconnectAgentCallCount >= 1);
                Assert.True(session.Disposed, "Session must be disposed on startup failure.");
                Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
            }

            // Case 2: Deterministic failure precedence when all 3 stages fail simultaneously -> resource wins
            {
                var session = new FakeMaaSession();
                var agent = new FakeAgentLauncher();
                var taskRunner = new TaskRunner(
                    repoRoot,
                    new FakeRuntimeFactory(session),
                    new EmulatorDiscovery(new EmptyEnv()),
                    agent,
                    new FakePostActionSystem());

                using var barrier = new Barrier(3);
                session.OnLoadResources = (_, _) => { barrier.SignalAndWait(TimeSpan.FromSeconds(2)); return Task.FromResult(false); };
                session.OnConnectAgent = (_, _) => { barrier.SignalAndWait(TimeSpan.FromSeconds(2)); return Task.FromResult(false); };
                session.OnConnectController = (_, _) => { barrier.SignalAndWait(TimeSpan.FromSeconds(2)); return Task.FromResult(false); };

                var profile = HaaProfile.CreateDefault();
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "emulator-5554";
                profile.Connection.RestartAdbServerOnFail = false;
                profile.Connection.LaunchEmulatorOnConnectFail = false;
                profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var outcome = await taskRunner.RunAsync(profile, doc);
                Assert.False(outcome.Succeeded);
                Assert.Equal("资源加载失败。", outcome.Summary);
                Assert.True(session.Disposed);
            }

            // Case 3: Deterministic failure precedence when agent & controller fail simultaneously -> agent wins
            {
                var session = new FakeMaaSession();
                var agent = new FakeAgentLauncher();
                var taskRunner = new TaskRunner(
                    repoRoot,
                    new FakeRuntimeFactory(session),
                    new EmulatorDiscovery(new EmptyEnv()),
                    agent,
                    new FakePostActionSystem());

                using var barrier = new Barrier(2);
                session.OnLoadResources = (_, _) => Task.FromResult(true);
                session.OnConnectAgent = (_, _) => { barrier.SignalAndWait(TimeSpan.FromSeconds(2)); return Task.FromResult(false); };
                session.OnConnectController = (_, _) => { barrier.SignalAndWait(TimeSpan.FromSeconds(2)); return Task.FromResult(false); };

                var profile = HaaProfile.CreateDefault();
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "emulator-5554";
                profile.Connection.RestartAdbServerOnFail = false;
                profile.Connection.LaunchEmulatorOnConnectFail = false;
                profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var outcome = await taskRunner.RunAsync(profile, doc);
                Assert.False(outcome.Succeeded);
                Assert.Equal("Agent 握手失败。", outcome.Summary);
                Assert.True(session.Disposed);
            }
        });

        runner.AddAsync("Runner.Startup_ExternalCancellation_CancelsAllStagesAndCleansUp", async () =>
        {
            var session = new FakeMaaSession();
            var agent = new FakeAgentLauncher { WaitForExitResult = false };
            var taskRunner = new TaskRunner(
                repoRoot,
                new FakeRuntimeFactory(session),
                new EmulatorDiscovery(new EmptyEnv()),
                agent,
                new FakePostActionSystem());

            int entered = 0;
            var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int canceledCount = 0;

            async Task<bool> WaitUntilCanceledAsync(CancellationToken ct)
            {
                if (Interlocked.Increment(ref entered) == 3)
                    allEntered.TrySetResult();
                try
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref canceledCount);
                    throw;
                }
            }

            session.OnLoadResources = (_, ct) => WaitUntilCanceledAsync(ct);
            session.OnConnectAgent = (_, ct) => WaitUntilCanceledAsync(ct);
            session.OnConnectController = (_, ct) => WaitUntilCanceledAsync(ct);

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var runTask = taskRunner.RunAsync(profile, doc);
            var reached = await Task.WhenAny(allEntered.Task, Task.Delay(2000)).ConfigureAwait(false);
            Assert.True(reached == allEntered.Task, "All 3 startup stages should start concurrently.");

            taskRunner.Stop();
            var outcome = await runTask;

            Assert.False(outcome.Succeeded);
            Assert.Equal("任务已停止。", outcome.Summary);
            Assert.Equal(3, Volatile.Read(ref canceledCount));
            Assert.NotNull(agent.LastHandle);
            Assert.True(agent.LastHandle!.Killed);
            Assert.True(agent.LastHandle.Disposed);
            Assert.True(session.Disposed);
            Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
        });

        runner.Add("Runner.NativeMaaSession_ConcurrentBinding_RegistersControllerSinkExactlyOnceInBothOrders", () =>
        {
            const nint taskerHandle = 0x1001;
            const nint ctrlHandle = 0x2002;
            const nint agentHandle = 0x3003;

            // Order 1: Agent binds first, then Controller binds
            {
                var taskerBinds = new List<(nint Tasker, nint Ctrl)>();
                var sinkRegs = new List<(nint Agent, nint Ctrl)>();
                using var s = new NativeMaaSession(
                    taskerHandle,
                    (t, c) => taskerBinds.Add((t, c)),
                    (a, c) => sinkRegs.Add((a, c)));

                Assert.True(s.BindAgentClientAndRegisterSink(agentHandle));
                Assert.Equal(0, sinkRegs.Count);

                s.RegisterPendingControllerHandle(ctrlHandle);
                Assert.True(s.BindControllerAndRegisterSink(ctrlHandle));
                Assert.Equal(1, taskerBinds.Count);
                Assert.Equal(1, sinkRegs.Count);
                Assert.Equal((agentHandle, ctrlHandle), sinkRegs[0]);
            }

            // Order 2: Controller binds first, then Agent binds
            {
                var taskerBinds = new List<(nint Tasker, nint Ctrl)>();
                var sinkRegs = new List<(nint Agent, nint Ctrl)>();
                using var s = new NativeMaaSession(
                    taskerHandle,
                    (t, c) => taskerBinds.Add((t, c)),
                    (a, c) => sinkRegs.Add((a, c)));

                s.RegisterPendingControllerHandle(ctrlHandle);
                Assert.True(s.BindControllerAndRegisterSink(ctrlHandle));
                Assert.Equal(1, taskerBinds.Count);
                Assert.Equal(0, sinkRegs.Count);

                Assert.True(s.BindAgentClientAndRegisterSink(agentHandle));
                Assert.Equal(1, sinkRegs.Count);
                Assert.Equal((agentHandle, ctrlHandle), sinkRegs[0]);
            }

            // Order 3: Controller handle created (connecting), Agent binds mid-connect, then Controller finishes binding
            {
                var sinkRegs = new List<(nint Agent, nint Ctrl)>();
                using var s = new NativeMaaSession(
                    taskerHandle,
                    (_, _) => { },
                    (a, c) => sinkRegs.Add((a, c)));

                s.RegisterPendingControllerHandle(ctrlHandle);
                Assert.True(s.BindAgentClientAndRegisterSink(agentHandle));
                Assert.Equal(0, sinkRegs.Count, "Sink must not be registered before controller finishes connecting and binding.");

                Assert.True(s.BindControllerAndRegisterSink(ctrlHandle));
                Assert.Equal(1, sinkRegs.Count);
                Assert.Equal((agentHandle, ctrlHandle), sinkRegs[0]);
            }

            // Order 4: Concurrent multi-threaded race across 50 iterations
            for (int iter = 0; iter < 50; iter++)
            {
                int regCount = 0;
                using var s = new NativeMaaSession(
                    taskerHandle,
                    (_, _) => { },
                    (_, _) => Interlocked.Increment(ref regCount));

                s.RegisterPendingControllerHandle(ctrlHandle);
                using var barrier = new Barrier(2);
                var t1 = Task.Run(() =>
                {
                    barrier.SignalAndWait(TimeSpan.FromSeconds(2));
                    s.BindControllerAndRegisterSink(ctrlHandle);
                });
                var t2 = Task.Run(() =>
                {
                    barrier.SignalAndWait(TimeSpan.FromSeconds(2));
                    s.BindAgentClientAndRegisterSink(agentHandle);
                });
                Task.WaitAll(t1, t2);

                Assert.Equal(1, Volatile.Read(ref regCount), $"Iteration {iter}: expected exactly 1 controller sink registration, got {regCount}.");
            }
        });

        runner.AddAsync("Runner.PostActionPolicy_NullDefaultCallbacks_DoesNotReportUnexecutedExitModes", async () =>
        {
            var defaultSys = new DefaultPostActionSystem();

            var closeCfg = new PostActionConfig { ExitMode = PostActionExitMode.CloseSoftware };
            var closeExecuted = await PostActionPolicy.ExecuteAsync(closeCfg, null, runSucceeded: true, defaultSys);
            Assert.Equal(0, closeExecuted.Count);

            var runOtherCfg = new PostActionConfig { ExitMode = PostActionExitMode.RunOther, OtherProfileId = "p2" };
            var switchExecuted = await PostActionPolicy.ExecuteAsync(runOtherCfg, null, runSucceeded: true, defaultSys);
            Assert.Equal(0, switchExecuted.Count);

            var closed = false;
            string? switchedTo = null;
            var wiredSys = new DefaultPostActionSystem
            {
                OnCloseSoftware = () => closed = true,
                OnSwitchProfile = id => { switchedTo = id; return Task.CompletedTask; }
            };

            var closeOk = await PostActionPolicy.ExecuteAsync(closeCfg, null, runSucceeded: true, wiredSys);
            Assert.True(closed);
            Assert.Equal(1, closeOk.Count);
            Assert.Equal("close_software", closeOk[0]);

            var switchOk = await PostActionPolicy.ExecuteAsync(runOtherCfg, null, runSucceeded: true, wiredSys);
            Assert.Equal("p2", switchedTo);
            Assert.Equal(1, switchOk.Count);
            Assert.Equal("run_other", switchOk[0]);

            var rejectedSys = new DefaultPostActionSystem
            {
                OnSwitchProfileWithResult = _ => Task.FromResult(false)
            };
            var rejected = await PostActionPolicy.ExecuteAsync(runOtherCfg, null, runSucceeded: true, rejectedSys);
            Assert.Equal(0, rejected.Count);
        });

        runner.AddAsync("Runner.PostIdleExitActions_RunAfterTeardownAndIdleReset_AndSupportChaining", async () =>
        {
            var docNoAgent = doc with { Agent = null };

            // 1. CloseSoftware runs only after session teardown and RunnerPhase.Idle reset
            {
                var session = new FakeMaaSession();
                TaskRunner? taskRunner = null;
                RunnerPhase? phaseAtClose = null;
                bool? disposedAtClose = null;
                var postSys = new DefaultPostActionSystem
                {
                    OnCloseSoftware = () =>
                    {
                        phaseAtClose = taskRunner!.Phase;
                        disposedAtClose = session.IsDisposed;
                    }
                };
                taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), postSys);

                var profile = HaaProfile.CreateDefault("p-close", "Close Profile");
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "emulator-5554";
                profile.PostAction.ExitMode = PostActionExitMode.CloseSoftware;
                profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var outcome = await taskRunner.RunAsync(profile, docNoAgent);
                Assert.True(outcome.Succeeded, outcome.Summary);
                Assert.Equal(RunnerPhase.Idle, phaseAtClose);
                Assert.Equal(true, disposedAtClose);
                Assert.True(outcome.ExecutedPostActions.Contains("close_software"));
            }

            // 2. RunOther chains profile A -> B after RunnerPhase.Idle without re-entrancy preflight failure
            {
                var executedOrder = new List<string>();
                TaskRunner? taskRunner = null;

                var profileA = HaaProfile.CreateDefault("profile-a", "Profile A");
                profileA.Connection.AdbPath = @"C:\adb.exe";
                profileA.Connection.Address = "emulator-5554";
                profileA.PostAction.ExitMode = PostActionExitMode.RunOther;
                profileA.PostAction.OtherProfileId = "profile-b";
                profileA.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var profileB = HaaProfile.CreateDefault("profile-b", "Profile B");
                profileB.Connection.AdbPath = @"C:\adb.exe";
                profileB.Connection.Address = "emulator-5554";
                profileB.PostAction.ExitMode = PostActionExitMode.None;
                profileB.Tasks.Add(new TaskEntryConfig { Name = "领取奖励", Entry = "Reward.Entry", Enabled = true });

                var profilesById = new Dictionary<string, HaaProfile>(StringComparer.OrdinalIgnoreCase)
                {
                    [profileA.Id] = profileA,
                    [profileB.Id] = profileB
                };

                TaskRunOutcome? outcomeB = null;
                RunnerPhase? phaseAtSwitch = null;
                var postSys = new DefaultPostActionSystem
                {
                    OnSwitchProfileWithResult = async targetId =>
                    {
                        phaseAtSwitch = taskRunner!.Phase;
                        if (!profilesById.TryGetValue(targetId, out var next))
                            return false;
                        outcomeB = await taskRunner.RunAsync(next, docNoAgent);
                        return true;
                    }
                };

                var session = new FakeMaaSession
                {
                    OnRunTask = (entry, _) =>
                    {
                        executedOrder.Add(entry);
                        return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                    }
                };

                taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(session), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), postSys);

                var outcomeA = await taskRunner.RunAsync(profileA, docNoAgent);
                Assert.True(outcomeA.Succeeded, outcomeA.Summary);
                Assert.NotNull(outcomeB);
                Assert.True(outcomeB!.Succeeded, outcomeB.Summary);
                Assert.False(outcomeB.PreflightFailed);
                Assert.Equal(RunnerPhase.Idle, phaseAtSwitch);
                Assert.Equal(2, executedOrder.Count);
                Assert.Equal("Startup.Entry", executedOrder[0]);
                Assert.Equal("Reward.Entry", executedOrder[1]);
                Assert.True(outcomeA.ExecutedPostActions.Contains("run_other"));
            }
        });

        runner.AddAsync("Runner.PostIdleProfileChaining_PreventsSelfLoopAndCycleWithWarning", async () =>
        {
            var docNoAgent = doc with { Agent = null };

            // 1. Self-loop A -> A aborts with warning and does not invoke switch callback
            {
                var switchCalls = 0;
                var logs = new List<HaaLogEntry>();
                var postSys = new DefaultPostActionSystem
                {
                    OnSwitchProfile = _ => { switchCalls++; return Task.CompletedTask; }
                };
                var taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(new FakeMaaSession()), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), postSys);
                taskRunner.LogEmitted += logs.Add;

                var profileA = HaaProfile.CreateDefault("profile-a", "Profile A");
                profileA.Connection.AdbPath = @"C:\adb.exe";
                profileA.Connection.Address = "emulator-5554";
                profileA.PostAction.ExitMode = PostActionExitMode.RunOther;
                profileA.PostAction.OtherProfileId = "profile-a";
                profileA.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var outcome = await taskRunner.RunAsync(profileA, docNoAgent);
                Assert.True(outcome.Succeeded, outcome.Summary);
                Assert.Equal(0, switchCalls);
                Assert.False(outcome.ExecutedPostActions.Contains("run_other"));
                Assert.True(logs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("跳过切换配置")));
            }

            // 2. Two-profile cycle A -> B -> A visits each profile once, emits warning, and resets chain state afterward
            {
                var visitedRuns = new List<string>();
                var logs = new List<HaaLogEntry>();
                TaskRunner? taskRunner = null;

                var profileA = HaaProfile.CreateDefault("profile-a", "Profile A");
                profileA.Connection.AdbPath = @"C:\adb.exe";
                profileA.Connection.Address = "emulator-5554";
                profileA.PostAction.ExitMode = PostActionExitMode.RunOther;
                profileA.PostAction.OtherProfileId = "profile-b";
                profileA.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var profileB = HaaProfile.CreateDefault("profile-b", "Profile B");
                profileB.Connection.AdbPath = @"C:\adb.exe";
                profileB.Connection.Address = "emulator-5554";
                profileB.PostAction.ExitMode = PostActionExitMode.RunOther;
                profileB.PostAction.OtherProfileId = "profile-a";
                profileB.Tasks.Add(new TaskEntryConfig { Name = "领取奖励", Entry = "Reward.Entry", Enabled = true });

                var profilesById = new Dictionary<string, HaaProfile>(StringComparer.OrdinalIgnoreCase)
                {
                    [profileA.Id] = profileA,
                    [profileB.Id] = profileB
                };

                var postSys = new DefaultPostActionSystem
                {
                    OnSwitchProfileWithResult = async targetId =>
                    {
                        if (!profilesById.TryGetValue(targetId, out var next))
                            return false;
                        visitedRuns.Add(next.Id);
                        await taskRunner!.RunAsync(next, docNoAgent);
                        return true;
                    }
                };

                taskRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(new FakeMaaSession()), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), postSys);
                taskRunner.LogEmitted += logs.Add;

                visitedRuns.Add(profileA.Id);
                var outcome = await taskRunner.RunAsync(profileA, docNoAgent);
                Assert.True(outcome.Succeeded, outcome.Summary);
                Assert.Equal(2, visitedRuns.Count);
                Assert.Equal("profile-a", visitedRuns[0]);
                Assert.Equal("profile-b", visitedRuns[1]);
                Assert.True(logs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("循环")));

                // After chain unwinds, a fresh run A -> B (with B stopping) works cleanly
                visitedRuns.Clear();
                profileB.PostAction.ExitMode = PostActionExitMode.None;
                visitedRuns.Add(profileA.Id);
                var freshOutcome = await taskRunner.RunAsync(profileA, docNoAgent);
                Assert.True(freshOutcome.Succeeded, freshOutcome.Summary);
                Assert.Equal(2, visitedRuns.Count);
            }
        });

        runner.AddAsync("Runner.FailedOrStoppedTask_CapturesLiveFrameAndFallsBackToCachedOnFailure", async () =>
        {
            var docNoAgent = doc with { Agent = null };

            var staleCached = new MaaImageFrame(1920, 1080, 3, new byte[1920 * 1080 * 3]);
            var liveBytes = new byte[1600 * 900 * 3];
            liveBytes[0] = 42;
            var liveFrame = new MaaImageFrame(1600, 900, 3, liveBytes);

            // 1. Failed task actively captures live frame (downscaled to 1280) instead of stale cached frame
            var failSession = new FakeMaaSession
            {
                CachedFrameToReturn = staleCached,
                OnCaptureScreen = _ => Task.FromResult<MaaImageFrame?>(liveFrame),
                OnRunTask = (_, _) => Task.FromResult(new MaaTaskRunResult(false, MaaStatus.Failed))
            };
            var failLogs = new List<HaaLogEntry>();
            var failRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(failSession), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            failRunner.LogEmitted += failLogs.Add;

            var profile = HaaProfile.CreateDefault();
            profile.Connection.AdbPath = @"C:\adb.exe";
            profile.Connection.Address = "emulator-5554";
            profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

            var failOutcome = await failRunner.RunAsync(profile, docNoAgent);
            Assert.False(failOutcome.Succeeded);
            Assert.Equal(1, failSession.CaptureScreenCallCount);
            Assert.Equal(0, failSession.CachedFrameCallCount);
            var failEntry = failLogs.FirstOrDefault(l => l.Level == LogLevel.Error && l.Message.Contains("任务失败"));
            Assert.NotNull(failEntry?.Thumbnail);
            Assert.Equal(1280, failEntry!.Thumbnail!.Width);
            Assert.Equal(42, failEntry.Thumbnail.RawBgrData[0]);

            // 2. Cancelled/stopped task still captures live frame even when run token is cancelled
            using var stopCts = new CancellationTokenSource();
            var stopSession = new FakeMaaSession
            {
                CachedFrameToReturn = staleCached,
                OnCaptureScreen = ct =>
                {
                    Assert.False(ct.IsCancellationRequested, "Live final capture must not inherit cancelled run token.");
                    return Task.FromResult<MaaImageFrame?>(liveFrame);
                },
                OnRunTask = (_, _) =>
                {
                    stopCts.Cancel();
                    return Task.FromResult(new MaaTaskRunResult(false, MaaStatus.Cancelled));
                }
            };
            var stopLogs = new List<HaaLogEntry>();
            var stopRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(stopSession), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            stopRunner.LogEmitted += stopLogs.Add;
            await stopRunner.RunAsync(profile, docNoAgent, stopCts.Token);
            Assert.Equal(1, stopSession.CaptureScreenCallCount);
            var stopEntry = stopLogs.FirstOrDefault(l => l.Level == LogLevel.Warning && l.Message.Contains("任务已停止"));
            Assert.NotNull(stopEntry?.Thumbnail);
            Assert.Equal(42, stopEntry!.Thumbnail!.RawBgrData[0]);

            // 3. When live capture fails (throws/null), falls back to cached frame cleanly
            var fallbackSession = new FakeMaaSession
            {
                CachedFrameToReturn = staleCached,
                OnCaptureScreen = _ => throw new InvalidOperationException("adb screencap error"),
                OnRunTask = (_, _) => Task.FromResult(new MaaTaskRunResult(false, MaaStatus.Failed))
            };
            var fallbackLogs = new List<HaaLogEntry>();
            var fallbackRunner = new TaskRunner(repoRoot, new FakeRuntimeFactory(fallbackSession), new EmulatorDiscovery(new EmptyEnv()), new FakeAgentLauncher(), new FakePostActionSystem());
            fallbackRunner.LogEmitted += fallbackLogs.Add;
            await fallbackRunner.RunAsync(profile, docNoAgent);
            Assert.Equal(1, fallbackSession.CaptureScreenCallCount);
            Assert.Equal(1, fallbackSession.CachedFrameCallCount);
            var fallbackEntry = fallbackLogs.FirstOrDefault(l => l.Level == LogLevel.Error && l.Message.Contains("任务失败"));
            Assert.NotNull(fallbackEntry?.Thumbnail);
            Assert.Equal(1280, fallbackEntry!.Thumbnail!.Width);
            Assert.Equal(0, fallbackEntry.Thumbnail.RawBgrData[0]);
        });

        runner.Add("Runner.PathScopedSingleInstance_AllowsDifferentInstallPathsAndBlocksSamePathDuplicates", () =>
        {
            var tag = Guid.NewGuid().ToString("N");
            var dirA = Path.Combine(Path.GetTempPath(), $"haa-multi-{tag}", "InstA");
            var dirAVariant = dirA.ToLowerInvariant() + Path.DirectorySeparatorChar;
            var dirASlashVariant = dirA.Replace('\\', '/') + "/";
            var dirB = Path.Combine(Path.GetTempPath(), $"haa-multi-{tag}", "InstB");

            Assert.Equal(
                SingleInstanceGuard.NormalizeInstallDirectory(dirA),
                SingleInstanceGuard.NormalizeInstallDirectory(dirAVariant));
            Assert.Equal(
                SingleInstanceGuard.NormalizeInstallDirectory(dirA),
                SingleInstanceGuard.NormalizeInstallDirectory(dirASlashVariant));
            Assert.False(string.Equals(
                SingleInstanceGuard.NormalizeInstallDirectory(dirA),
                SingleInstanceGuard.NormalizeInstallDirectory(dirB),
                StringComparison.Ordinal));

            Assert.Equal(
                SingleInstanceGuard.BuildMutexNameForDirectory(dirA),
                SingleInstanceGuard.BuildMutexNameForDirectory(dirAVariant));
            Assert.False(string.Equals(
                SingleInstanceGuard.BuildMutexNameForDirectory(dirA),
                SingleInstanceGuard.BuildMutexNameForDirectory(dirB),
                StringComparison.Ordinal));

            var activatedA = new ManualResetEventSlim(false);
            var activatedB = new ManualResetEventSlim(false);
            var payloadsA = new List<ScheduleTriggerPayload>();
            var payloadsB = new List<ScheduleTriggerPayload>();
            var payloadAEvent = new ManualResetEventSlim(false);

            using (var guardA = SingleInstanceGuard.TryAcquireForDirectory(dirA))
            {
                Assert.True(guardA.IsPrimaryInstance);
                guardA.StartActivationListener(
                    onActivationRequested: () => activatedA.Set(),
                    onScheduleTriggerReceived: p =>
                    {
                        lock (payloadsA) payloadsA.Add(p);
                        payloadAEvent.Set();
                    });

                using var guardB = SingleInstanceGuard.TryAcquireForDirectory(dirB);
                Assert.True(guardB.IsPrimaryInstance, "Installation in a distinct directory must acquire primary cleanly.");
                Assert.False(string.Equals(guardA.MutexName, guardB.MutexName, StringComparison.Ordinal));
                Assert.False(string.Equals(guardA.ActivationEventName, guardB.ActivationEventName, StringComparison.Ordinal));
                Assert.False(string.Equals(guardA.PipeName, guardB.PipeName, StringComparison.Ordinal));

                guardB.StartActivationListener(
                    onActivationRequested: () => activatedB.Set(),
                    onScheduleTriggerReceived: p => { lock (payloadsB) payloadsB.Add(p); });

                // Same-directory duplicate (with casing + trailing slash variance) is blocked and signals ONLY dirA
                using var dupA = SingleInstanceGuard.TryAcquireForDirectory(dirAVariant);
                Assert.False(dupA.IsPrimaryInstance, "Second launch in same directory must be blocked.");
                Assert.Equal(guardA.MutexName, dupA.MutexName);
                Assert.Equal(guardA.PipeName, dupA.PipeName);

                Assert.True(dupA.TrySignalPrimaryInstance());
                Assert.True(activatedA.Wait(TimeSpan.FromSeconds(2)));
                Assert.False(activatedB.IsSet, "Same-directory activation must never wake a different installation directory.");

                var triggerA = new ScheduleTriggerPayload(true, 1, new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Local));
                Assert.True(dupA.TrySignalPrimaryInstance(triggerA));
                Assert.True(payloadAEvent.Wait(TimeSpan.FromSeconds(3)));
                lock (payloadsA)
                {
                    Assert.Equal(1, payloadsA.Count);
                    Assert.Equal(1, payloadsA[0].ScheduleSlotIndex);
                }
                lock (payloadsB)
                    Assert.Equal(0, payloadsB.Count);

                // Distinct directory duplicate is blocked against dirB only
                using var dupB = SingleInstanceGuard.TryAcquireForDirectory(dirB);
                Assert.False(dupB.IsPrimaryInstance);
            }

            using var relaunchedA = SingleInstanceGuard.TryAcquireForDirectory(dirA);
            Assert.True(relaunchedA.IsPrimaryInstance);
        });

        runner.AddAsync("Runner.ZeroPython_EngineBridge_PreviewSubmitEventsCompleteAndConvertsOptions", async () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-zp-runner-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            try
            {
                var fakeBridge = new FakeEngineBridgeClient(EngineBridgeAddressing.BuildEnginePipeName(tempRoot));
                var session = new FakeMaaSession();
                var agent = new FakeAgentLauncher();
                var postSys = new FakePostActionSystem();
                var taskRunner = new TaskRunner(
                    tempRoot,
                    new FakeRuntimeFactory(session),
                    new EmulatorDiscovery(new EmptyEnv()),
                    agent,
                    postSys,
                    engineClientFactory: _ => fakeBridge);

                var stateEvents = new List<(string Id, TaskRunState State)>();
                taskRunner.TaskStateChanged += (id, st) => stateEvents.Add((id, st));
                var logs = new List<HaaLogEntry>();
                taskRunner.LogEmitted += logs.Add;

                var profile = HaaProfile.CreateDefault();
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "127.0.0.1:16384";
                profile.PostAction.CloseController = true;
                var task = new TaskEntryConfig
                {
                    Name = "启动游戏",
                    Entry = "Startup.Entry",
                    Enabled = true,
                    Options = new Dictionary<string, OptionValue>
                    {
                        ["server"] = new OptionValue
                        {
                            Value = "JP",
                            SelectedCases = ["JP"],
                            Inputs = new Dictionary<string, string> { ["delay"] = "5" },
                            Children = new Dictionary<string, OptionValue>
                            {
                                ["sub_flag"] = new OptionValue { Value = "true" }
                            }
                        }
                    }
                };
                profile.Tasks.Add(task);

                var outcome = await taskRunner.RunAsync(profile, doc);
                Assert.True(outcome.Succeeded, outcome.Summary);
                Assert.False(outcome.PreflightFailed);
                Assert.Equal(0, session.ExecutedTasks.Count);
                Assert.Equal(0, agent.StartCount);
                Assert.True(postSys.Calls.Contains("close_emu"));
                Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);

                Assert.NotNull(fakeBridge.LastDraft);
                Assert.Equal(1, fakeBridge.LastDraft!.Tasks.Count);
                Assert.Equal("Startup.Entry", fakeBridge.LastDraft.Tasks[0].TaskEntry);
                Assert.Equal("127.0.0.1:16384", fakeBridge.LastDraft.DeviceId);
                Assert.Equal("zh_cn", fakeBridge.LastDraft.LanguageCode);
                Assert.False(fakeBridge.LastDraft.Budget!.AllowPremium);
                var convertedOpt = fakeBridge.LastDraft.Tasks[0].Options!["server"];
                Assert.Equal("JP", convertedOpt.Value);
                Assert.Equal("5", convertedOpt.Inputs!["delay"]);
                Assert.Equal("true", convertedOpt.Children!["sub_flag"].Value);

                Assert.NotNull(fakeBridge.LastSubmit);
                Assert.Equal("digest-ok", fakeBridge.LastSubmit!.PreviewDigest);
                Assert.Equal("haa-core-zero-python", fakeBridge.LastSubmit.Caller);
                Assert.True(fakeBridge.ReadCalls.Count >= 1);
                Assert.True(fakeBridge.ReadCalls.All(r => r.WaitTimeoutMs == 1000));
                Assert.Equal(TaskRunState.Succeeded, outcome.TaskStates[task.InstanceId]);
                Assert.True(stateEvents.Any(e => e.Id == task.InstanceId && e.State == TaskRunState.Running));
                Assert.True(stateEvents.Any(e => e.Id == task.InstanceId && e.State == TaskRunState.Succeeded));
                Assert.True(logs.Any(l => l.Message.Contains("step ok")));
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        });

        runner.AddAsync("Runner.ZeroPython_EngineBridge_PreviewFailureFailsPreflight", async () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-zp-fail-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            try
            {
                var fakeBridge = new FakeEngineBridgeClient("HAA_ENGINE_TEST")
                {
                    PreviewOk = false,
                    PreviewError = "compile rejected"
                };
                var taskRunner = new TaskRunner(
                    tempRoot,
                    new FakeRuntimeFactory(new FakeMaaSession()),
                    new EmulatorDiscovery(new EmptyEnv()),
                    new FakeAgentLauncher(),
                    new FakePostActionSystem(),
                    engineClientFactory: _ => fakeBridge);

                var profile = HaaProfile.CreateDefault();
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "emulator-5554";
                profile.Tasks.Add(new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true });

                var outcome = await taskRunner.RunAsync(profile, doc);
                Assert.False(outcome.Succeeded);
                Assert.True(outcome.PreflightFailed);
                Assert.Contains("compile rejected", outcome.Summary);
                Assert.Null(fakeBridge.LastSubmit);
                Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        });

        runner.AddAsync("Runner.ZeroPython_EngineBridge_StopCancelsActiveIntentCleanly", async () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-zp-stop-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            try
            {
                var fakeBridge = new FakeEngineBridgeClient("HAA_ENGINE_STOP");
                var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var cancelReceived = new TaskCompletionSource<EngineRunCancelRequest>(TaskCreationOptions.RunContinuationsAsynchronously);

                fakeBridge.OnReadEvents = async (req, ct) =>
                {
                    readStarted.TrySetResult();
                    await Task.Delay(5000, ct);
                    return new EngineEventsReadResult([], req.AfterSeq, false, null);
                };
                fakeBridge.OnCancelRun = req =>
                {
                    cancelReceived.TrySetResult(req);
                    return new EngineRunCancelResult(true, null, "Stopped", req.IntentId, EngineRunState.Stopped, req.Force);
                };

                var taskRunner = new TaskRunner(
                    tempRoot,
                    new FakeRuntimeFactory(new FakeMaaSession()),
                    new EmulatorDiscovery(new EmptyEnv()),
                    new FakeAgentLauncher(),
                    new FakePostActionSystem(),
                    engineClientFactory: _ => fakeBridge);

                var profile = HaaProfile.CreateDefault();
                profile.Connection.AdbPath = @"C:\adb.exe";
                profile.Connection.Address = "emulator-5554";
                var task = new TaskEntryConfig { Name = "启动游戏", Entry = "Startup.Entry", Enabled = true };
                profile.Tasks.Add(task);

                var runTask = taskRunner.RunAsync(profile, doc);
                await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                taskRunner.Stop();

                var cancelReq = await cancelReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var outcome = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal("intent-zp-1", cancelReq.IntentId);
                Assert.False(outcome.Succeeded);
                Assert.Equal(TaskRunState.Stopped, outcome.TaskStates[task.InstanceId]);
                Assert.Equal(RunnerPhase.Idle, taskRunner.Phase);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        });
    }

    private sealed class FakeEngineBridgeClient(string pipeName) : IHaaEngineClient
    {
        public string PipeName { get; } = pipeName;
        public bool HostAvailable { get; set; } = true;
        public bool PreviewOk { get; set; } = true;
        public string PreviewError { get; set; } = "";
        public EngineRunDraft? LastDraft { get; private set; }
        public EngineRunSubmitRequest? LastSubmit { get; private set; }
        public List<EngineEventsReadRequest> ReadCalls { get; } = [];
        public Func<EngineEventsReadRequest, CancellationToken, Task<EngineEventsReadResult>>? OnReadEvents { get; set; }
        public Func<EngineRunCancelRequest, EngineRunCancelResult>? OnCancelRun { get; set; }

        public Task<bool> IsHostAvailableAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(HostAvailable);
        }

        public Task<EngineCatalogDescribeResult> DescribeCatalogAsync(string languageCode = "zh_cn", CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<EngineStateSnapshot> GetStateSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new EngineStateSnapshot(
                "0123456789ABCDEF",
                now,
                new EngineAppStateSnapshot(false, null, now, null, null, null, null, null, null, []),
                null,
                null,
                [],
                10,
                new EngineInventorySummary([], 0)));
        }

        public Task<EngineDiagnosticReport> InspectDiagnosticsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<EngineInventoryQueryResult> QueryInventoryAsync(EngineInventoryQueryRequest? request = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<EngineRunPreviewResult> PreviewRunAsync(EngineRunDraft draft, CancellationToken cancellationToken = default)
        {
            LastDraft = draft;
            var now = DateTimeOffset.UtcNow;
            if (!PreviewOk)
            {
                return Task.FromResult(new EngineRunPreviewResult(
                    false,
                    null,
                    [new EngineCompileIssue("ERR", EngineCompileIssueSeverity.Error, null, null, null, PreviewError)],
                    []));
            }
            return Task.FromResult(new EngineRunPreviewResult(
                true,
                new EngineCompiledCommitment(
                    "prev-zp",
                    "digest-ok",
                    "2",
                    draft.LanguageCode ?? "zh_cn",
                    draft.DeviceId,
                    "main",
                    [],
                    draft.Budget ?? new EngineRunBudget(),
                    new EngineSanitizedExecutionPolicy(true, false, true, []),
                    [],
                    now,
                    now.AddMinutes(5)),
                [],
                []));
        }

        public Task<EngineRunSubmitResult> SubmitRunAsync(EngineRunSubmitRequest request, CancellationToken cancellationToken = default)
        {
            LastSubmit = request;
            return Task.FromResult(new EngineRunSubmitResult(
                true,
                null,
                "Accepted",
                "intent-zp-1",
                EngineRunState.Pending,
                false,
                request.PreviewDigest,
                DateTimeOffset.UtcNow));
        }

        public Task<EngineRunCancelResult> CancelRunAsync(EngineRunCancelRequest request, CancellationToken cancellationToken = default)
        {
            if (OnCancelRun is not null)
                return Task.FromResult(OnCancelRun(request));
            return Task.FromResult(new EngineRunCancelResult(true, null, "Cancelled", request.IntentId, EngineRunState.Cancelled, request.Force));
        }

        public Task<EngineEventsReadResult> ReadEventsAsync(EngineEventsReadRequest? request = null, CancellationToken cancellationToken = default)
        {
            var req = request ?? new EngineEventsReadRequest();
            ReadCalls.Add(req);
            if (OnReadEvents is not null)
                return OnReadEvents(req, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new EngineEventsReadResult(
                [
                    new EngineRunEventRecord(11, req.IntentId ?? "intent-zp-1", "run.progress", EngineRunState.Running, "RUNNING", "step ok", now),
                    new EngineRunEventRecord(12, req.IntentId ?? "intent-zp-1", "run.completed", EngineRunState.Succeeded, "OK", "done", now)
                ],
                12,
                false,
                new EngineRunReceipt("intent-zp-1", "digest-ok", EngineRunState.Succeeded, now, now, "OK", "done", false, false, new EngineRunBudget())));
        }
    }

    private sealed class DelegateRuntimeFactory(Func<IMaaSession> factory) : IMaaRuntimeFactory
    {
        public IMaaSession CreateSession() => factory();
    }

    private sealed class BlockingAgentLauncher(Action? onDispose = null) : IAgentProcessLauncher
    {
        private int _disposedOnce;

        private sealed class Handle(Action? onDispose, Func<bool> markFirst) : IAgentProcessHandle
        {
            public bool HasExited => true;
            public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(true);
            public void KillTree() { }
            public void Dispose()
            {
                if (markFirst())
                    onDispose?.Invoke();
            }
        }

        public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine)
            => new Handle(onDispose, () => Interlocked.Exchange(ref _disposedOnce, 1) == 0);
    }

    private sealed class FakeScheduledTaskCommandRunner : IScheduledTaskCommandRunner
    {
        private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<ScheduledTaskCommandResult>> _handler;

        public FakeScheduledTaskCommandRunner(Func<string, IReadOnlyList<string>, ScheduledTaskCommandResult> handler)
            => _handler = (file, args, _) => Task.FromResult(handler(file, args));

        public FakeScheduledTaskCommandRunner(Func<string, IReadOnlyList<string>, CancellationToken, Task<ScheduledTaskCommandResult>> handler)
            => _handler = handler;

        public Task<ScheduledTaskCommandResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken ct = default)
            => _handler(fileName, arguments, ct);
    }
}
