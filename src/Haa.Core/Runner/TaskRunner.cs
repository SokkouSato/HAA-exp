using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.EngineBridge;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Primitives;

namespace Haa.Core.Runner;

public enum TaskRunState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Stopped,
    Skipped
}

public enum RunnerPhase
{
    Idle,
    Preflight,
    Connecting,
    Running,
    Stopping
}

public sealed record TaskRunOutcome(
    bool Succeeded,
    bool PreflightFailed,
    string Summary,
    IReadOnlyDictionary<string, TaskRunState> TaskStates,
    IReadOnlyList<string> ExecutedPostActions,
    string RunId = "",
    IReadOnlyList<StageTimingRecord>? StageTimings = null);

public interface IAgentProcessHandle : IDisposable
{
    bool HasExited { get; }
    Task<bool> WaitForExitAsync(TimeSpan timeout);
    void KillTree();
}

public interface IAgentProcessLauncher
{
    IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine);

    IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine,
        string? runId)
        => Start(pythonExe, agentScriptPath, identifier, workingDirectory, onOutputLine);
}

public sealed class DefaultAgentProcessLauncher : IAgentProcessLauncher
{
    private sealed class ProcessHandle(Process process) : IAgentProcessHandle
    {
        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch { return true; }
            }
        }

        public async Task<bool> WaitForExitAsync(TimeSpan timeout)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await process.WaitForExitAsync(cts.Token);
                return true;
            }
            catch
            {
                return HasExited;
            }
        }

        public void KillTree()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
        }

        public void Dispose()
        {
            KillTree();
            try { process.Dispose(); } catch { }
        }
    }

    public IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine)
        => Start(pythonExe, agentScriptPath, identifier, workingDirectory, onOutputLine, runId: null);

    public IAgentProcessHandle Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        Action<string, bool> onOutputLine,
        string? runId)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(agentScriptPath);
        psi.ArgumentList.Add(identifier);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        if (!string.IsNullOrWhiteSpace(runId))
            psi.Environment["HAA_RUN_ID"] = runId;
        if (File.Exists(Path.Combine(workingDirectory, "MaaAgentServer.dll")) ||
            File.Exists(Path.Combine(workingDirectory, "MaaFramework.dll")))
        {
            psi.Environment["MAAFW_BINARY_PATH"] = workingDirectory;
        }

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 Python Agent：{pythonExe}");

        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data, false); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data, true); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        return new ProcessHandle(proc);
    }
}

/// <summary>
/// Orchestrates Link Start preflight, MaaResource loading, Python Agent lifecycle, ADB connection
/// (bounded timeout, zero lock deadlocks), sequential task execution, and post-actions.
/// </summary>
public sealed class TaskRunner : IDisposable
{
    private readonly string _appRoot;
    private readonly IMaaRuntimeFactory _runtimeFactory;
    private readonly EmulatorDiscovery _discovery;
    private readonly IAgentProcessLauncher _agentLauncher;
    private readonly IPostActionSystem _postActionSystem;
    private readonly Func<string, string, bool> _launchEmulatorFunc;
    private readonly IMaaConnectOptionsBuilder _connectOptionsBuilder;
    private readonly Func<string, IHaaEngineClient> _engineClientFactory;
    private readonly bool _hasCustomEngineClientFactory;
    private readonly LogCompactor _logCompactor = new();

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _logLock = new();
    private readonly object _chainLock = new();
    private readonly HashSet<string> _visitedChainProfileIds = new(StringComparer.OrdinalIgnoreCase);
    private int _chainDepth;
    private CancellationTokenSource? _runCts;
    private IMaaSession? _activeSession;
    private IAgentProcessHandle? _activeAgentProc;
    private IHaaEngineClient? _activeBridgeClient;
    private string? _activeBridgeIntentId;
    private RunnerPhase _phase = RunnerPhase.Idle;
    private long _lastThumbnailTickMs;

    public RunnerPhase Phase
    {
        get { lock (_stateLock) return _phase; }
    }

    public bool IsBusy => Phase != RunnerPhase.Idle;

    public event Action<RunnerPhase>? PhaseChanged;
    public event Action<HaaLogEntry>? LogEmitted;
    public event Action<string, TaskRunState>? TaskStateChanged;
    public event Action<StageTimingRecord>? StageTimingRecorded;

    public static string CreateRunId() => Guid.NewGuid().ToString("N")[..12];

    public TaskRunner(
        string appRoot,
        IMaaRuntimeFactory runtimeFactory,
        EmulatorDiscovery? discovery = null,
        IAgentProcessLauncher? agentLauncher = null,
        IPostActionSystem? postActionSystem = null,
        Func<string, string, bool>? launchEmulatorFunc = null,
        IMaaConnectOptionsBuilder? connectOptionsBuilder = null,
        Func<string, IHaaEngineClient>? engineClientFactory = null)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _runtimeFactory = runtimeFactory;
        _discovery = discovery ?? new EmulatorDiscovery();
        _agentLauncher = agentLauncher ?? new DefaultAgentProcessLauncher();
        _postActionSystem = postActionSystem ?? new DefaultPostActionSystem();
        _launchEmulatorFunc = launchEmulatorFunc ?? DefaultLaunchEmulator;
        _connectOptionsBuilder = connectOptionsBuilder ?? new MaaConnectOptionsBuilder(_discovery);
        _engineClientFactory = engineClientFactory ?? (root => HaaEnginePipeClient.ForInstallDirectory(root));
        _hasCustomEngineClientFactory = engineClientFactory is not null;
    }

    public async Task<TaskRunOutcome> RunAsync(
        HaaProfile profile,
        InterfaceDocument interfaceDoc,
        CancellationToken externalCt = default)
    {
        var runId = CreateRunId();
        CancellationTokenSource runCts;
        lock (_stateLock)
        {
            if (_phase != RunnerPhase.Idle)
            {
                return new TaskRunOutcome(false, true, "已有任务正在运行中。", new Dictionary<string, TaskRunState>(), [], RunId: runId, StageTimings: []);
            }
            _phase = RunnerPhase.Preflight;
            runCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            if (profile.Runtime.LimitRunDuration)
            {
                var limitMin = Math.Clamp(profile.Runtime.MaxRunDurationMinutes, 1, 720);
                runCts.CancelAfter(TimeSpan.FromMinutes(limitMin));
            }
            _runCts = runCts;
            _lastThumbnailTickMs = 0;
        }

        _logCompactor.Reset();
        PhaseChanged?.Invoke(RunnerPhase.Preflight);

        var stageTimings = new List<StageTimingRecord>();
        var timingsLock = new object();
        var runStartTs = Stopwatch.GetTimestamp();
        var startupRecorded = false;
        var executedTaskCount = 0;

        void RecordStage(StageTimingRecord record)
        {
            lock (timingsLock)
                stageTimings.Add(record);
            Trace.WriteLine(record.ToTelemetryLine());
            try
            {
                StageTimingRecorded?.Invoke(record);
            }
            catch
            {
                // Never let telemetry subscribers disrupt execution.
            }
        }

        void OnSessionStageTiming(StageTimingRecord record)
        {
            var normalized = string.IsNullOrEmpty(record.RunId) ? record with { RunId = runId } : record;
            RecordStage(normalized);
        }

        StageTimingRecord[] SnapshotTimings()
        {
            lock (timingsLock)
                return stageTimings.ToArray();
        }

        var states = new Dictionary<string, TaskRunState>(StringComparer.Ordinal);
        var seenRunIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in profile.Tasks)
        {
            if (string.IsNullOrWhiteSpace(t.InstanceId) || !seenRunIds.Add(t.InstanceId))
            {
                string nextId;
                do { nextId = TaskEntryConfig.CreateInstanceId(); }
                while (!seenRunIds.Add(nextId));
                t.InstanceId = nextId;
            }
            var templateMissing = t.IsTemplateMissing ||
                LegacyConfigMigrator.FindTaskSpec(interfaceDoc, t.TaskTypeId, t.Entry, t.DisplayName) is null;
            states[t.InstanceId] = (t.Enabled && !templateMissing) ? TaskRunState.Pending : TaskRunState.Skipped;
        }

        IAgentProcessHandle? agentProc = null;
        IMaaSession? session = null;
        TaskRunOutcome? outcome = null;
        var gateAcquired = false;
        var shouldExecuteExitAction = false;
        var exitActionRunSucceeded = false;

        try
        {
            await _sessionGate.WaitAsync(runCts.Token).ConfigureAwait(false);
            gateAcquired = true;
            outcome = await ExecuteRunBodyAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Emit(LogLevel.Warning, "任务已停止。");
            outcome = new TaskRunOutcome(false, false, "任务已停止。", states, []);
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Error, $"执行异常：{ex.Message}");
            outcome = new TaskRunOutcome(false, false, ex.Message, states, []);
        }
        finally
        {
            if (!startupRecorded)
            {
                var startupDetail = outcome?.PreflightFailed == true ? "preflight_failed" : "aborted";
                RecordStage(new StageTimingRecord(runId, "startup", GetElapsedMs(runStartTs), false, startupDetail));
                startupRecorded = true;
            }

            // Off-UI-thread teardown: keep RunnerPhase.Stopping active and hold _sessionGate until
            // native session disposal and agent process cleanup fully complete so back-to-back runs
            // never overlap native device handles or agent cleanup.
            var activeAgentProc = Volatile.Read(ref agentProc);
            var hasTeardownWork = session is not null || activeAgentProc is not null;
            if (hasTeardownWork)
            {
                bool enteredStopping;
                lock (_stateLock)
                {
                    enteredStopping = _phase != RunnerPhase.Stopping;
                    _phase = RunnerPhase.Stopping;
                    _activeSession = null;
                    _activeAgentProc = null;
                }
                if (enteredStopping)
                    PhaseChanged?.Invoke(RunnerPhase.Stopping);
            }

            var stopStartTs = Stopwatch.GetTimestamp();
            var teardown = hasTeardownWork
                ? Task.Run(async () =>
                {
                    try
                    {
                        if (session is not null)
                        {
                            try { session.DisconnectAgent(); } catch { }
                        }
                        if (activeAgentProc is not null)
                        {
                            var exited = await activeAgentProc.WaitForExitAsync(TimeSpan.FromMilliseconds(1200)).ConfigureAwait(false);
                            if (!exited)
                                activeAgentProc.KillTree();
                            activeAgentProc.Dispose();
                        }
                        if (session is not null)
                        {
                            session.TaskerEvent -= OnTaskerEvent;
                            session.Dispose();
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup only.
                    }
                })
                : Task.CompletedTask;

            await teardown.ConfigureAwait(false);
            if (session is not null)
                session.StageTimingRecorded -= OnSessionStageTiming;

            var stopDetail = !hasTeardownWork
                ? "no_session"
                : teardown.IsCompletedSuccessfully ? "clean" : "timeout";
            RecordStage(new StageTimingRecord(runId, "stop", GetElapsedMs(stopStartTs), teardown.IsCompletedSuccessfully, stopDetail));

            RecordStage(new StageTimingRecord(
                runId,
                "summary",
                GetElapsedMs(runStartTs),
                outcome?.Succeeded == true,
                $"tasks={executedTaskCount};preflightFailed={(outcome?.PreflightFailed == true ? "true" : "false")}"));

            lock (_stateLock)
            {
                _activeAgentProc = null;
                _activeSession = null;
                _activeBridgeClient = null;
                _activeBridgeIntentId = null;
                _runCts?.Dispose();
                _runCts = null;
                _phase = RunnerPhase.Idle;
            }
            if (gateAcquired)
                _sessionGate.Release();
            PhaseChanged?.Invoke(RunnerPhase.Idle);
        }

        var finalOutcome = (outcome ?? new TaskRunOutcome(false, false, "任务已停止。", states, [])) with
        {
            RunId = runId,
            StageTimings = SnapshotTimings()
        };

        if (shouldExecuteExitAction)
        {
            var executedExitActions = await ExecutePostIdleExitActionAsync(
                profile,
                exitActionRunSucceeded).ConfigureAwait(false);
            if (executedExitActions.Count > 0)
            {
                var combined = new List<string>(finalOutcome.ExecutedPostActions.Count + executedExitActions.Count);
                combined.AddRange(finalOutcome.ExecutedPostActions);
                combined.AddRange(executedExitActions);
                finalOutcome = finalOutcome with { ExecutedPostActions = combined };
            }
        }

        return finalOutcome;

        async Task<TaskRunOutcome> ExecuteRunBodyAsync()
        {
            var ct = runCts.Token;

            // ---- Preflight 1: Enabled tasks ----
            var enabledTasks = profile.Tasks.Where(t => t.Enabled).ToList();
            if (enabledTasks.Count == 0)
            {
                Emit(LogLevel.Error, "未勾选任何任务，请至少勾选 1 项任务后再启动。");
                return new TaskRunOutcome(false, true, "未勾选任何任务。", states, []);
            }

            // ---- Preflight 2: Compile & validate all enabled task options (skip missing templates without mutating Enabled) ----
            var compiledTasks = new List<(TaskEntryConfig Task, string RunEntry, string OverrideJson)>();
            var skippedMissingTemplates = 0;
            foreach (var t in enabledTasks)
            {
                var taskTypeKey = !string.IsNullOrWhiteSpace(t.EffectiveTaskTypeId)
                    ? t.EffectiveTaskTypeId
                    : t.DisplayName;
                var taskSpec = LegacyConfigMigrator.FindTaskSpec(interfaceDoc, t.TaskTypeId, t.Entry, t.DisplayName);
                var displayLabel = string.IsNullOrWhiteSpace(t.DisplayName) ? (taskSpec?.Name ?? taskTypeKey) : t.DisplayName;

                if (t.IsTemplateMissing || taskSpec is null)
                {
                    states[t.InstanceId] = TaskRunState.Skipped;
                    TaskStateChanged?.Invoke(t.InstanceId, TaskRunState.Skipped);
                    Emit(LogLevel.Warning, $"任务「{displayLabel}」（{taskTypeKey}）任务模板缺失，已跳过执行并保留配置。");
                    skippedMissingTemplates++;
                    continue;
                }

                var runEntry = taskSpec.Entry;
                var compiled = OptionCompiler.CompileTaskOverride(interfaceDoc, runEntry, t.Options);
                if (compiled.ValidationErrors.Count > 0)
                {
                    foreach (var err in compiled.ValidationErrors)
                        Emit(LogLevel.Error, $"任务「{displayLabel}」参数校验失败：{err}");
                    return new TaskRunOutcome(false, true, compiled.ValidationErrors[0], states, []);
                }
                compiledTasks.Add((t, runEntry, OptionCompiler.ToPipelineJson(compiled.PipelineOverride)));
            }

            if (compiledTasks.Count == 0)
            {
                var msg = skippedMissingTemplates > 0
                    ? "已勾选任务的模板均缺失，已跳过执行并保留配置。"
                    : "未找到可执行的任务。";
                Emit(LogLevel.Warning, msg);
                return new TaskRunOutcome(false, true, msg, states, []);
            }

            // ---- Preflight 3: Resolve ADB & Address (with optional emulator auto-launch) ----
            var (adbOk, adbPath, address, emuPath) = await ResolveConnectionEndpointAsync(profile.Connection, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                Emit(LogLevel.Warning, "任务已由用户手动停止。");
                return new TaskRunOutcome(false, false, "任务已停止。", states, []);
            }
            if (!adbOk)
            {
                var msg = "未找到可用的 ADB 路径或设备地址，请在「启动游戏」设置面板中检测设备或手动填写 ADB 路径与地址。";
                Emit(LogLevel.Error, msg);
                return new TaskRunOutcome(false, true, msg, states, []);
            }

            // ---- Preflight 4: Resolve resource bundle paths ----
            var resSpec = interfaceDoc.Resources.FirstOrDefault(r =>
                              string.Equals(r.Name, profile.Resource, StringComparison.OrdinalIgnoreCase))
                          ?? interfaceDoc.Resources.FirstOrDefault();
            if (resSpec is null)
            {
                Emit(LogLevel.Error, "interface.json 未定义任何资源包。");
                return new TaskRunOutcome(false, true, "缺少资源包定义。", states, []);
            }

            var bundlePaths = resSpec.Paths
                .Select(p => Path.Combine(interfaceDoc.AssetsDirectory, p.Replace('/', Path.DirectorySeparatorChar)))
                .ToList();
            foreach (var bp in bundlePaths)
            {
                if (!Directory.Exists(bp))
                {
                    Emit(LogLevel.Error, $"缺少资源目录：{bp}");
                    return new TaskRunOutcome(false, true, $"缺少资源目录：{bp}", states, []);
                }
            }

            if (interfaceDoc.Agent is not null)
            {
                var (pyExe, agentScript) = ResolveAgentPaths(interfaceDoc.Agent);
                bool pythonMissing = string.IsNullOrEmpty(pyExe) || string.IsNullOrEmpty(agentScript);
                if (pythonMissing && (_hasCustomEngineClientFactory || File.Exists(Path.Combine(_appRoot, "haa-engine.exe"))))
                {
                    return await ExecuteViaEngineBridgeAsync(
                        profile,
                        interfaceDoc,
                        compiledTasks,
                        adbPath,
                        address,
                        emuPath,
                        runId,
                        runStartTs,
                        states,
                        RecordStage,
                        () => startupRecorded = true,
                        count => executedTaskCount = count,
                        succeeded =>
                        {
                            shouldExecuteExitAction = true;
                            exitActionRunSucceeded = succeeded;
                        },
                        ct).ConfigureAwait(false);
                }
            }

            // ---- Connecting Phase ----
            SetPhase(RunnerPhase.Connecting);
            session = _runtimeFactory.CreateSession();
            session.RunId = runId;
            session.StageTimingRecorded += OnSessionStageTiming;
            lock (_stateLock)
                _activeSession = session;

            session.TaskerEvent += OnTaskerEvent;
            session.ConfigureGlobal(
                Path.Combine(_appRoot, "debug"),
                profile.Runtime.SaveOnError,
                profile.Runtime.DrawDebug);
            session.ConfigureInference(profile.Runtime.InferenceBackend);

            if (!string.IsNullOrWhiteSpace(profile.Runtime.PreRunScript))
            {
                Emit(LogLevel.Info, $"执行开始前脚本：{profile.Runtime.PreRunScript}");
                await RunShellCommandLineAsync(profile.Runtime.PreRunScript, ct).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested)
            {
                Emit(LogLevel.Warning, "任务已由用户手动停止。");
                return new TaskRunOutcome(false, false, "任务已停止。", states, []);
            }

            // ---- Parallel Startup: Resource loading, Python Agent boot/handshake, and ADB Controller connection ----
            string? lastAgentError = null;
            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var startupCt = startupCts.Token;

            void CancelSiblingStartupStages()
            {
                try { startupCts.Cancel(); } catch { }
            }

            async Task<StartupStageResult> LoadResourcesStageAsync()
            {
                try
                {
                    if (startupCt.IsCancellationRequested)
                        return StartupStageResult.Canceled();

                    Emit(LogLevel.Info, $"加载资源包：{resSpec.Label}");
                    if (!await session.LoadResourcesAsync(bundlePaths, startupCt).ConfigureAwait(false))
                    {
                        CancelSiblingStartupStages();
                        return StartupStageResult.Failed(
                            preflightFailed: false,
                            errorLogMessage: "MaaResource 加载失败，请检查 assets/resource 目录完整性。",
                            outcomeSummary: "资源加载失败。");
                    }

                    return StartupStageResult.Success();
                }
                catch (OperationCanceledException) when (startupCt.IsCancellationRequested)
                {
                    return StartupStageResult.Canceled();
                }
                catch (Exception ex)
                {
                    CancelSiblingStartupStages();
                    return StartupStageResult.Faulted(ex);
                }
            }

            async Task<StartupStageResult> ConnectAgentStageAsync()
            {
                if (interfaceDoc.Agent is null)
                    return StartupStageResult.Success();

                try
                {
                    if (startupCt.IsCancellationRequested)
                        return StartupStageResult.Canceled();

                    var (pyExe, agentScript) = ResolveAgentPaths(interfaceDoc.Agent);
                    if (string.IsNullOrEmpty(pyExe) || string.IsNullOrEmpty(agentScript))
                    {
                        CancelSiblingStartupStages();
                        return StartupStageResult.Failed(
                            preflightFailed: true,
                            errorLogMessage: $"未找到 Python 运行时或 Agent 脚本（期望 python: {pyExe}, script: {agentScript}）。",
                            outcomeSummary: "缺少 Python Agent 运行环境。");
                    }

                    if (startupCt.IsCancellationRequested)
                        return StartupStageResult.Canceled();

                    var agentTimeoutSec = Math.Clamp(profile.Runtime.AgentTimeoutSeconds, 5, 120);
                    var identifier = session.PrepareAgentClient(useTcp: true, timeoutMs: agentTimeoutSec * 1000);
                    if (startupCt.IsCancellationRequested)
                        return StartupStageResult.Canceled();

                    Emit(LogLevel.Info, $"启动 Python Agent（端口 {identifier}）");

                    var startedProc = _agentLauncher.Start(
                        pyExe,
                        agentScript,
                        identifier,
                        _appRoot,
                        (line, _) =>
                        {
                            var entry = _logCompactor.IngestRawLine(line, "Agent", LogLevel.Info);
                            if (entry is not null)
                            {
                                if (entry.Level == LogLevel.Error && !string.IsNullOrWhiteSpace(entry.Message))
                                    Volatile.Write(ref lastAgentError, entry.Message);
                                var thumb = TrySnapStepThumbnail(
                                    entry.Level,
                                    force: entry.Level is LogLevel.Error or LogLevel.Warning or LogLevel.Success);
                                InvokeLogEmitted(thumb is not null ? entry with { Thumbnail = thumb } : entry);
                            }
                        },
                        runId);

                    Volatile.Write(ref agentProc, startedProc);
                    lock (_stateLock)
                        _activeAgentProc = startedProc;

                    var connected = await session.ConnectAgentAsync(TimeSpan.FromSeconds(agentTimeoutSec), startupCt).ConfigureAwait(false);
                    if (!connected)
                    {
                        CancelSiblingStartupStages();
                        return StartupStageResult.Failed(
                            preflightFailed: false,
                            errorLogMessage: "Python Agent 握手超时，请检查 debug/backend_*.log。",
                            outcomeSummary: "Agent 握手失败。");
                    }

                    Emit(LogLevel.Success, "Python Agent 已连接");
                    return StartupStageResult.Success();
                }
                catch (OperationCanceledException) when (startupCt.IsCancellationRequested)
                {
                    return StartupStageResult.Canceled();
                }
                catch (Exception ex)
                {
                    CancelSiblingStartupStages();
                    return StartupStageResult.Faulted(ex);
                }
            }

            async Task<StartupStageResult> ConnectControllerStageAsync()
            {
                try
                {
                    if (startupCt.IsCancellationRequested)
                        return StartupStageResult.Canceled();

                    // ---- Connect ADB Controller (explicit timeout, zero lock) ----
                    var conn = profile.Connection;
                    var ctrlSpec = interfaceDoc.Controllers.FirstOrDefault();
                    var connectSnapshot = DeviceConnectionSnapshot.FromConfig(
                        conn,
                        adbPathOverride: adbPath,
                        addressOverride: address,
                        emulatorPathOverride: emuPath,
                        agentBinaryPath: ResolveMaaAgentBinaryDir(),
                        displayShortSide: ctrlSpec?.DisplayShortSide ?? 720,
                        displayRaw: ctrlSpec?.DisplayRaw ?? false);

                    if (EmulatorDiscovery.IsTcpAddress(address))
                        Emit(LogLevel.Info, $"连接 ADB：{address}");

                    var connectBuild = await _connectOptionsBuilder
                        .BuildDetailedAsync(connectSnapshot, ensureTcpConnected: true, startupCt)
                        .ConfigureAwait(false);
                    EmitConnectExtrasDiagnostics(connectBuild, isPostLaunchRetry: false);

                    var connectOpts = connectBuild.Options;
                    Emit(LogLevel.Info, $"连接设备：{address}");

                    var connectOk = await session.ConnectControllerAsync(connectOpts, startupCt).ConfigureAwait(false);

                    if (!connectOk && !startupCt.IsCancellationRequested && conn.RestartAdbServerOnFail)
                    {
                        Emit(LogLevel.Warning, "首次连接失败，正在重启 ADB Server 重试...");
                        await _discovery.RestartAdbServerAsync(adbPath, startupCt).ConfigureAwait(false);
                        if (EmulatorDiscovery.IsTcpAddress(address))
                            await _discovery.EnsureTcpConnectedAsync(adbPath, address, startupCt).ConfigureAwait(false);
                        connectOk = await session.ConnectControllerAsync(connectOpts, startupCt).ConfigureAwait(false);
                    }

                    if (!connectOk && !startupCt.IsCancellationRequested && conn.LaunchEmulatorOnConnectFail && !string.IsNullOrWhiteSpace(emuPath))
                    {
                        Emit(LogLevel.Warning, $"ADB 连接失败，正在尝试启动模拟器：{Path.GetFileName(emuPath)}");
                        if (_launchEmulatorFunc(emuPath, conn.EmulatorArgs ?? ""))
                        {
                            var waitSec = Math.Clamp(conn.EmulatorLaunchWaitSeconds, 5, 180);
                            Emit(LogLevel.Info, $"等待模拟器启动（{waitSec} 秒）...");
                            await Task.Delay(TimeSpan.FromSeconds(waitSec), startupCt).ConfigureAwait(false);
                            connectBuild = await _connectOptionsBuilder
                                .BuildDetailedAsync(connectSnapshot, ensureTcpConnected: true, startupCt)
                                .ConfigureAwait(false);
                            EmitConnectExtrasDiagnostics(connectBuild, isPostLaunchRetry: true);
                            connectOpts = connectBuild.Options;
                            connectOk = await session.ConnectControllerAsync(connectOpts, startupCt).ConfigureAwait(false);
                        }
                    }

                    if (!connectOk)
                    {
                        CancelSiblingStartupStages();
                        return StartupStageResult.Failed(
                            preflightFailed: false,
                            errorLogMessage: $"设备连接失败：{address}（请确认模拟器已开启 ADB 调试）。",
                            outcomeSummary: $"设备连接失败：{address}");
                    }

                    Emit(LogLevel.Success, $"设备已连接：{address}");
                    return StartupStageResult.Success();
                }
                catch (OperationCanceledException) when (startupCt.IsCancellationRequested)
                {
                    return StartupStageResult.Canceled();
                }
                catch (Exception ex)
                {
                    CancelSiblingStartupStages();
                    return StartupStageResult.Faulted(ex);
                }
            }

            var resourceTask = Task.Run(LoadResourcesStageAsync, CancellationToken.None);
            var agentTask = Task.Run(ConnectAgentStageAsync, CancellationToken.None);
            var controllerTask = Task.Run(ConnectControllerStageAsync, CancellationToken.None);

            await Task.WhenAll(resourceTask, agentTask, controllerTask).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                Emit(LogLevel.Warning, "任务已由用户手动停止。");
                return new TaskRunOutcome(false, false, "任务已停止。", states, []);
            }

            StartupStageResult[] orderedResults = [resourceTask.Result, agentTask.Result, controllerTask.Result];
            foreach (var stageResult in orderedResults)
            {
                if (stageResult.Kind == StartupStageKind.Failed)
                {
                    Emit(LogLevel.Error, stageResult.ErrorLogMessage!);
                    return new TaskRunOutcome(false, stageResult.PreflightFailed, stageResult.OutcomeSummary!, states, []);
                }
            }

            foreach (var stageResult in orderedResults)
            {
                if (stageResult.Kind == StartupStageKind.Faulted && stageResult.Exception is not null)
                    ExceptionDispatchInfo.Capture(stageResult.Exception).Throw();
            }

            RecordStage(new StageTimingRecord(runId, "startup", GetElapsedMs(runStartTs), true, "ready"));
            startupRecorded = true;

            // ---- Running Tasks Sequentially ----
            SetPhase(RunnerPhase.Running);
            var allSucceeded = true;

            foreach (var (task, runEntry, overrideJson) in compiledTasks)
            {
                var instanceId = task.InstanceId;
                var displayLabel = string.IsNullOrWhiteSpace(task.DisplayName) ? runEntry : task.DisplayName;
                if (ct.IsCancellationRequested)
                {
                    states[instanceId] = TaskRunState.Stopped;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Stopped);
                    allSucceeded = false;
                    break;
                }

                if (task.IsTemplateMissing ||
                    LegacyConfigMigrator.FindTaskSpec(interfaceDoc, task.TaskTypeId, task.Entry, task.DisplayName) is null)
                {
                    var templateId = !string.IsNullOrWhiteSpace(task.EffectiveTaskTypeId) ? task.EffectiveTaskTypeId : runEntry;
                    states[instanceId] = TaskRunState.Skipped;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Skipped);
                    Emit(LogLevel.Warning, $"任务「{displayLabel}」（{templateId}）任务模板缺失，已跳过执行并保留配置。");
                    continue;
                }

                states[instanceId] = TaskRunState.Running;
                TaskStateChanged?.Invoke(instanceId, TaskRunState.Running);
                EmitSection($"开始任务：{displayLabel}");

                executedTaskCount++;
                var taskSw = Stopwatch.StartNew();
                var res = await session.RunTaskAsync(runEntry, overrideJson, ct).ConfigureAwait(false);
                taskSw.Stop();
                var duration = FormatDuration(taskSw.Elapsed);
                var endLevel = (ct.IsCancellationRequested || res.Status == MaaStatus.Cancelled)
                    ? LogLevel.Warning
                    : res.Succeeded ? LogLevel.Success : LogLevel.Error;
                var endThumb = endLevel is LogLevel.Error or LogLevel.Warning
                    ? await TryCaptureLiveOrCachedThumbnailAsync(endLevel).ConfigureAwait(false)
                    : TrySnapStepThumbnail(endLevel, force: true);

                if (ct.IsCancellationRequested || res.Status == MaaStatus.Cancelled)
                {
                    states[instanceId] = TaskRunState.Stopped;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Stopped);
                    Emit(LogLevel.Warning, $"任务已停止：{displayLabel}", duration, endThumb);
                    allSucceeded = false;
                    break;
                }
                else if (res.Succeeded)
                {
                    states[instanceId] = TaskRunState.Succeeded;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Succeeded);
                    Emit(LogLevel.Success, $"完成任务：{displayLabel}", duration, endThumb);
                }
                else
                {
                    states[instanceId] = TaskRunState.Failed;
                    TaskStateChanged?.Invoke(instanceId, TaskRunState.Failed);
                    Emit(LogLevel.Error, $"任务失败：{displayLabel}（{res.Status}）", duration, endThumb);
                    allSucceeded = false;
                }
            }

            var runSucceeded = allSucceeded && !ct.IsCancellationRequested;
            var postActions = await PostActionPolicy.ExecuteNonExitActionsAsync(
                profile.PostAction,
                emuPath,
                runSucceeded: runSucceeded,
                _postActionSystem,
                CancellationToken.None).ConfigureAwait(false);
            shouldExecuteExitAction = true;
            exitActionRunSucceeded = runSucceeded;

            if (!string.IsNullOrWhiteSpace(profile.Runtime.PostRunScript) &&
                (!ct.IsCancellationRequested || profile.Runtime.RunScriptsOnManualStop))
            {
                Emit(LogLevel.Info, $"执行结束后脚本：{profile.Runtime.PostRunScript}");
                await RunShellCommandLineAsync(profile.Runtime.PostRunScript, CancellationToken.None).ConfigureAwait(false);
            }

            var specificError = Volatile.Read(ref lastAgentError);
            var logSummary = ct.IsCancellationRequested
                ? "任务已由用户手动停止。"
                : allSucceeded ? "全部任务执行完成。" : "部分任务执行失败。";
            var outcomeSummary = !ct.IsCancellationRequested && !allSucceeded && !string.IsNullOrWhiteSpace(specificError)
                ? specificError
                : logSummary;
            Emit(allSucceeded && !ct.IsCancellationRequested ? LogLevel.Success : LogLevel.Warning, logSummary);

            return new TaskRunOutcome(allSucceeded && !ct.IsCancellationRequested, false, outcomeSummary, states, postActions);
        }
    }

    private async Task<TaskRunOutcome> ExecuteViaEngineBridgeAsync(
        HaaProfile profile,
        InterfaceDocument interfaceDoc,
        IReadOnlyList<(TaskEntryConfig Task, string RunEntry, string OverrideJson)> compiledTasks,
        string adbPath,
        string address,
        string emuPath,
        string runId,
        long runStartTs,
        Dictionary<string, TaskRunState> states,
        Action<StageTimingRecord> recordStage,
        Action markStartupRecorded,
        Action<int> setExecutedTaskCount,
        Action<bool> setExitActionRunSucceeded,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(profile.Runtime.PreRunScript))
        {
            Emit(LogLevel.Info, $"执行开始前脚本：{profile.Runtime.PreRunScript}");
            await RunShellCommandLineAsync(profile.Runtime.PreRunScript, ct).ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested)
        {
            Emit(LogLevel.Warning, "任务已由用户手动停止。");
            return new TaskRunOutcome(false, false, "任务已停止。", states, []);
        }

        SetPhase(RunnerPhase.Connecting);
        var client = _engineClientFactory(_appRoot);
        Process? spawnedEngineProc = null;

        try
        {
            var hostAvailable = await client.IsHostAvailableAsync(ct).ConfigureAwait(false);
            if (!hostAvailable)
            {
                var engineExePath = Path.Combine(_appRoot, "haa-engine.exe");
                if (File.Exists(engineExePath))
                {
                    Emit(LogLevel.Info, "启动内置 HAA-engine 服务...");
                    spawnedEngineProc = StartSupervisedEngineProcess(
                        engineExePath,
                        _appRoot,
                        interfaceDoc.AssetsDirectory,
                        client.PipeName,
                        adbPath);

                    var pollDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
                    while (Stopwatch.GetTimestamp() < pollDeadline && !ct.IsCancellationRequested)
                    {
                        if (spawnedEngineProc.HasExited)
                            break;
                        if (await client.IsHostAvailableAsync(ct).ConfigureAwait(false))
                        {
                            hostAvailable = true;
                            break;
                        }
                        await Task.Delay(100, ct).ConfigureAwait(false);
                    }
                }
            }

            if (!hostAvailable)
            {
                const string errMsg = "无法连接内置 HAA-engine 服务。";
                Emit(LogLevel.Error, errMsg);
                return new TaskRunOutcome(false, false, errMsg, states, []);
            }

            var engineTasks = compiledTasks
                .Select(item => new EngineTaskDraft(
                    TaskEntry: item.RunEntry,
                    Options: ConvertOptionsMap(item.Task.Options)))
                .ToList();
            var draft = new EngineRunDraft(
                Tasks: engineTasks,
                Budget: new EngineRunBudget(AllowPremium: false),
                DeviceId: address,
                LanguageCode: "zh_cn");

            var preview = await client.PreviewRunAsync(draft, ct).ConfigureAwait(false);
            if (!preview.Ok || preview.Commitment is null)
            {
                var errMsg = preview.Errors.Count > 0
                    ? string.Join("; ", preview.Errors.Select(e => e.Message))
                    : "HAA-engine 预检编译失败。";
                Emit(LogLevel.Error, errMsg);
                return new TaskRunOutcome(false, true, errMsg, states, []);
            }

            var snapshot = await client.GetStateSnapshotAsync(ct).ConfigureAwait(false);
            var cursor = snapshot.LastEventSeq;
            var submit = await client.SubmitRunAsync(
                new EngineRunSubmitRequest(
                    PreviewDigest: preview.Commitment.ContentDigest,
                    IdempotencyKey: $"core_{runId}",
                    Caller: "haa-core-zero-python"),
                ct).ConfigureAwait(false);

            if (!submit.Ok || string.IsNullOrWhiteSpace(submit.IntentId))
            {
                var errMsg = string.IsNullOrWhiteSpace(submit.Message)
                    ? $"HAA-engine 提交任务失败（{submit.ErrorCode ?? "SUBMIT_FAILED"}）。"
                    : submit.Message;
                Emit(LogLevel.Error, errMsg);
                return new TaskRunOutcome(false, false, errMsg, states, []);
            }

            var intentId = submit.IntentId;
            lock (_stateLock)
            {
                _activeBridgeClient = client;
                _activeBridgeIntentId = intentId;
            }

            if (ct.IsCancellationRequested)
            {
                try
                {
                    await client.CancelRunAsync(
                        new EngineRunCancelRequest(intentId, Force: false),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }

            recordStage(new StageTimingRecord(runId, "startup", GetElapsedMs(runStartTs), true, "ready"));
            markStartupRecorded();

            SetPhase(RunnerPhase.Running);
            setExecutedTaskCount(compiledTasks.Count);
            foreach (var (task, runEntry, _) in compiledTasks)
            {
                var displayLabel = string.IsNullOrWhiteSpace(task.DisplayName) ? runEntry : task.DisplayName;
                states[task.InstanceId] = TaskRunState.Running;
                TaskStateChanged?.Invoke(task.InstanceId, TaskRunState.Running);
                EmitSection($"开始任务：{displayLabel}");
            }

            EngineRunState? terminalState = null;
            string? terminalMessage = null;
            while (terminalState is null)
            {
                EngineEventsReadResult readResult;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    readResult = await client.ReadEventsAsync(
                        new EngineEventsReadRequest(
                            AfterSeq: cursor,
                            Limit: 100,
                            IntentId: intentId,
                            WaitTimeoutMs: 1000),
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    try
                    {
                        using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await client.CancelRunAsync(
                            new EngineRunCancelRequest(intentId, Force: false),
                            cancelCts.Token).ConfigureAwait(false);
                        var finalRead = await client.ReadEventsAsync(
                            new EngineEventsReadRequest(
                                AfterSeq: cursor,
                                Limit: 100,
                                IntentId: intentId,
                                WaitTimeoutMs: 500),
                            cancelCts.Token).ConfigureAwait(false);
                        ProcessBridgeEvents(finalRead, ref cursor, ref terminalState, ref terminalMessage);
                    }
                    catch
                    {
                    }

                    terminalState ??= EngineRunState.Stopped;
                    break;
                }

                ProcessBridgeEvents(readResult, ref cursor, ref terminalState, ref terminalMessage);
            }

            var wasCanceled = ct.IsCancellationRequested ||
                terminalState is EngineRunState.Stopped or EngineRunState.Cancelled;
            var runSucceeded = !wasCanceled && terminalState == EngineRunState.Succeeded;
            var finalTaskState = wasCanceled
                ? TaskRunState.Stopped
                : runSucceeded ? TaskRunState.Succeeded : TaskRunState.Failed;

            foreach (var (task, runEntry, _) in compiledTasks)
            {
                var instanceId = task.InstanceId;
                var displayLabel = string.IsNullOrWhiteSpace(task.DisplayName) ? runEntry : task.DisplayName;
                states[instanceId] = finalTaskState;
                TaskStateChanged?.Invoke(instanceId, finalTaskState);
                if (finalTaskState == TaskRunState.Succeeded)
                    Emit(LogLevel.Success, $"完成任务：{displayLabel}");
                else if (finalTaskState == TaskRunState.Stopped)
                    Emit(LogLevel.Warning, $"任务已停止：{displayLabel}");
                else
                    Emit(LogLevel.Error, $"任务失败：{displayLabel}（{terminalState}）");
            }

            var postActions = await PostActionPolicy.ExecuteNonExitActionsAsync(
                profile.PostAction,
                emuPath,
                runSucceeded: runSucceeded,
                _postActionSystem,
                CancellationToken.None).ConfigureAwait(false);
            setExitActionRunSucceeded(runSucceeded);

            if (!string.IsNullOrWhiteSpace(profile.Runtime.PostRunScript) &&
                (!wasCanceled || profile.Runtime.RunScriptsOnManualStop))
            {
                Emit(LogLevel.Info, $"执行结束后脚本：{profile.Runtime.PostRunScript}");
                await RunShellCommandLineAsync(profile.Runtime.PostRunScript, CancellationToken.None).ConfigureAwait(false);
            }

            var logSummary = wasCanceled
                ? "任务已由用户手动停止。"
                : runSucceeded
                    ? "全部任务执行完成。"
                    : (string.IsNullOrWhiteSpace(terminalMessage) ? "部分任务执行失败。" : terminalMessage);
            Emit(runSucceeded ? LogLevel.Success : LogLevel.Warning, logSummary);

            return new TaskRunOutcome(runSucceeded, false, logSummary, states, postActions);
        }
        finally
        {
            lock (_stateLock)
            {
                _activeBridgeClient = null;
                _activeBridgeIntentId = null;
            }

            if (spawnedEngineProc is not null)
            {
                try
                {
                    if (!spawnedEngineProc.HasExited)
                        spawnedEngineProc.Kill(entireProcessTree: true);
                }
                catch { }
                try { spawnedEngineProc.Dispose(); } catch { }
            }
        }
    }

    private void ProcessBridgeEvents(
        EngineEventsReadResult readResult,
        ref long cursor,
        ref EngineRunState? terminalState,
        ref string? terminalMessage)
    {
        foreach (var ev in readResult.Events)
        {
            if (ev.Seq > cursor)
                cursor = ev.Seq;

            if (!string.IsNullOrWhiteSpace(ev.Message))
            {
                var level = ev.State switch
                {
                    EngineRunState.Succeeded => LogLevel.Success,
                    EngineRunState.Failed or EngineRunState.OutcomeUnknown => LogLevel.Error,
                    EngineRunState.Stopped or EngineRunState.Cancelled => LogLevel.Warning,
                    _ => LogLevel.Info
                };
                Emit(level, ev.Message);
            }

            if (ev.State.IsTerminal())
            {
                terminalState = ev.State;
                if (!string.IsNullOrWhiteSpace(ev.Message))
                    terminalMessage = ev.Message;
            }
        }

        if (readResult.NextAfterSeq > cursor)
            cursor = readResult.NextAfterSeq;

        if (readResult.LatestReceipt is not null && readResult.LatestReceipt.TerminalState.IsTerminal())
        {
            terminalState = readResult.LatestReceipt.TerminalState;
            if (!string.IsNullOrWhiteSpace(readResult.LatestReceipt.Message))
                terminalMessage = readResult.LatestReceipt.Message;
        }
    }

    private Process StartSupervisedEngineProcess(
        string engineExePath,
        string appRoot,
        string assetsDir,
        string pipeName,
        string adbPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = engineExePath,
            WorkingDirectory = appRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--root");
        psi.ArgumentList.Add(appRoot);
        psi.ArgumentList.Add("--assets");
        psi.ArgumentList.Add(assetsDir);
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add("--backend");
        psi.ArgumentList.Add("maa");
        psi.ArgumentList.Add("--no-agent");
        psi.ArgumentList.Add("--native-handlers");
        psi.ArgumentList.Add("all");
        if (!string.IsNullOrWhiteSpace(adbPath))
        {
            psi.ArgumentList.Add("--adb");
            psi.ArgumentList.Add(adbPath);
        }

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动内置 HAA-engine：{engineExePath}");

        void IngestEngineLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("READY ", StringComparison.Ordinal))
                return;
            var entry = _logCompactor.IngestRawLine(line, "Agent", LogLevel.Info);
            if (entry is not null)
                InvokeLogEmitted(entry);
        }

        proc.OutputDataReceived += (_, e) => IngestEngineLine(e.Data);
        proc.ErrorDataReceived += (_, e) => IngestEngineLine(e.Data);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc;
    }

    private static Dictionary<string, EngineOptionValue>? ConvertOptionsMap(
        IReadOnlyDictionary<string, OptionValue>? options)
    {
        if (options is null || options.Count == 0)
            return null;

        var result = new Dictionary<string, EngineOptionValue>(options.Count, StringComparer.Ordinal);
        foreach (var (key, value) in options)
        {
            if (value is not null)
                result[key] = ConvertOptionValue(value);
        }
        return result.Count > 0 ? result : null;
    }

    private static EngineOptionValue ConvertOptionValue(OptionValue src)
    {
        return new EngineOptionValue
        {
            Value = src.Value,
            SelectedCases = src.SelectedCases is not null ? new List<string>(src.SelectedCases) : null,
            Inputs = src.Inputs is not null ? new Dictionary<string, string>(src.Inputs, StringComparer.Ordinal) : null,
            Children = ConvertOptionsMap(src.Children)
        };
    }

    private async Task<IReadOnlyList<string>> ExecutePostIdleExitActionAsync(
        HaaProfile profile,
        bool runSucceeded)
    {
        var cfg = profile.PostAction;
        if (PostActionPolicy.IsDoNothing(cfg) || (!runSucceeded && cfg.SkipOnError))
            return [];

        if (cfg.ExitMode == PostActionExitMode.RunOther)
        {
            var targetId = cfg.OtherProfileId?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(targetId))
                return [];

            if (string.Equals(targetId, profile.Id, StringComparison.OrdinalIgnoreCase))
            {
                Emit(LogLevel.Warning, $"跳过切换配置：目标配置与当前配置相同（{profile.Id}）。");
                return [];
            }

            lock (_chainLock)
            {
                if (_visitedChainProfileIds.Contains(targetId))
                {
                    Emit(LogLevel.Warning, $"检测到配置切换循环，已停止继续切换（目标：{targetId}）。");
                    return [];
                }
                if (!string.IsNullOrWhiteSpace(profile.Id))
                    _visitedChainProfileIds.Add(profile.Id);
                _chainDepth++;
            }

            try
            {
                return await PostActionPolicy.ExecuteExitActionAsync(
                    cfg,
                    runSucceeded,
                    _postActionSystem,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Emit(LogLevel.Warning, $"切换配置执行失败：{ex.Message}");
                return [];
            }
            finally
            {
                lock (_chainLock)
                {
                    _chainDepth--;
                    if (_chainDepth <= 0)
                    {
                        _chainDepth = 0;
                        _visitedChainProfileIds.Clear();
                    }
                }
            }
        }

        try
        {
            return await PostActionPolicy.ExecuteExitActionAsync(
                cfg,
                runSucceeded,
                _postActionSystem,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Emit(LogLevel.Warning, $"完成后动作执行失败：{ex.Message}");
            return [];
        }
    }

    public void Stop()
    {
        IMaaSession? session;
        IAgentProcessHandle? agentProc;
        IHaaEngineClient? bridgeClient;
        string? bridgeIntentId;
        CancellationTokenSource? cts;
        bool alreadyStopping;
        lock (_stateLock)
        {
            if (_phase == RunnerPhase.Idle) return;
            alreadyStopping = _phase == RunnerPhase.Stopping;
            _phase = RunnerPhase.Stopping;
            session = _activeSession;
            agentProc = _activeAgentProc;
            bridgeClient = _activeBridgeClient;
            bridgeIntentId = _activeBridgeIntentId;
            cts = _runCts;
        }

        PhaseChanged?.Invoke(RunnerPhase.Stopping);
        Emit(LogLevel.Warning, alreadyStopping ? "正在强制停止任务..." : "正在停止任务...");
        try { cts?.Cancel(); } catch { }
        try { session?.PostStop(); } catch { }
        if (bridgeClient is not null && !string.IsNullOrWhiteSpace(bridgeIntentId))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await bridgeClient.CancelRunAsync(
                        new EngineRunCancelRequest(bridgeIntentId, Force: alreadyStopping),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }

        if (alreadyStopping)
        {
            try { session?.DisconnectAgent(); } catch { }
            try { agentProc?.KillTree(); } catch { }
        }
    }

    private async Task<(bool Ok, string AdbPath, string Address, string EmulatorPath)> ResolveConnectionEndpointAsync(
        ConnectionConfig conn,
        CancellationToken ct)
    {
        var adbPath = conn.AdbPath?.Trim() ?? "";
        var address = conn.Address?.Trim() ?? "";
        var emuPath = conn.EmulatorPath?.Trim() ?? "";

        if (!string.IsNullOrWhiteSpace(adbPath) && !string.IsNullOrWhiteSpace(address))
            return (true, adbPath, address, emuPath);

        // Attempt fast auto-discovery without mutating user's saved non-empty fields.
        var devices = await _discovery.DiscoverAsync(adbPath, ct);
        var online = devices.FirstOrDefault(d => d.IsOnline);
        if (online is not null)
        {
            return (
                true,
                string.IsNullOrWhiteSpace(adbPath) ? online.AdbPath : adbPath,
                string.IsNullOrWhiteSpace(address) ? online.Address : address,
                string.IsNullOrWhiteSpace(emuPath) ? online.EmulatorPath : emuPath);
        }

        // If user configured an emulator executable, launch it and wait with countdown.
        if (!string.IsNullOrWhiteSpace(emuPath) && File.Exists(emuPath))
        {
            var waitSec = Math.Clamp(conn.EmulatorLaunchWaitSeconds, 5, 120);
            Emit(LogLevel.Info, $"未检测到在线模拟器，正在启动：{emuPath}（等待 {waitSec}s）...");
            if (_launchEmulatorFunc(emuPath, conn.EmulatorArgs ?? ""))
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(waitSec);
                while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    var retry = await _discovery.DiscoverAsync(adbPath, ct);
                    var hit = retry.FirstOrDefault(d => d.IsOnline);
                    if (hit is not null)
                    {
                        return (
                            true,
                            string.IsNullOrWhiteSpace(adbPath) ? hit.AdbPath : adbPath,
                            string.IsNullOrWhiteSpace(address) ? hit.Address : address,
                            emuPath);
                    }
                }
            }
        }

        return (false, adbPath, address, emuPath);
    }

    private (string PythonExe, string AgentScript) ResolveAgentPaths(InterfaceAgentConfig agent)
    {
        var pythonCandidates = new[]
        {
            Path.Combine(_appRoot, "runtime", "python", "python.exe"),
            Path.Combine(_appRoot, ".venv", "Scripts", "python.exe"),
        };
        var pyExe = pythonCandidates.FirstOrDefault(File.Exists) ?? "";

        var argPath = agent.ChildArgs.FirstOrDefault() ?? "agent/main.py";
        var normalized = argPath.TrimStart('.', '/', '\\').Replace('/', Path.DirectorySeparatorChar);
        var scriptCandidates = new[]
        {
            Path.Combine(_appRoot, normalized),
            Path.Combine(_appRoot, "src", normalized),
            Path.Combine(_appRoot, "agent", "main.py"),
            Path.Combine(_appRoot, "src", "agent", "main.py"),
        };
        var script = scriptCandidates.FirstOrDefault(File.Exists) ?? "";
        return (pyExe, script);
    }

    private string ResolveMaaAgentBinaryDir()
    {
        var candidates = new[]
        {
            Path.Combine(_appRoot, "MaaAgentBinary"),
            Path.Combine(_appRoot, "runtime", "python", "Lib", "site-packages", "MaaAgentBinary"),
            Path.Combine(_appRoot, ".venv", "Lib", "site-packages", "MaaAgentBinary"),
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? "";
    }

    private void OnTaskerEvent(MaaEventMessage ev)
    {
        // LogLevel.Debug step events are never rendered in the UI log stream (even in detailed mode).
        // Never capture screenshots or emit hidden Debug frame entries here so Debug logs trigger
        // zero frame grabs and leave zero residual debug frames.
        _ = ev;
    }

    private async Task<MaaImageFrame?> TryCaptureLiveOrCachedThumbnailAsync(LogLevel level)
    {
        if (level == LogLevel.Debug)
            return null;

        IMaaSession? session;
        lock (_stateLock)
        {
            if (_phase != RunnerPhase.Running && _phase != RunnerPhase.Stopping)
                return null;
            session = _activeSession;
        }
        if (session is null || !session.IsConnected)
            return null;

        try
        {
            // Use a short independent timeout so manual cancellation doesn't abort the final failure/stop capture.
            using var capCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var live = await session.CaptureScreenAsync(capCts.Token).ConfigureAwait(false);
            if (live is not null)
            {
                Interlocked.Exchange(ref _lastThumbnailTickMs, Environment.TickCount64);
                return live.Downscale(1280);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Fall back to cached frame if live screencap fails or session disconnected mid-capture.
        }

        return TrySnapStepThumbnail(level, force: true);
    }

    private MaaImageFrame? TrySnapStepThumbnail(LogLevel level, bool force, long minIntervalMs = 500)
    {
        if (level == LogLevel.Debug)
            return null;

        IMaaSession? session;
        lock (_stateLock)
        {
            if (_phase != RunnerPhase.Running && _phase != RunnerPhase.Stopping)
                return null;
            session = _activeSession;
        }
        if (session is null || !session.IsConnected)
            return null;

        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastThumbnailTickMs);
        if (!force && prev != 0 && now - prev < minIntervalMs)
            return null;

        if (Interlocked.CompareExchange(ref _lastThumbnailTickMs, now, prev) != prev && !force)
            return null;

        if (force)
            Interlocked.Exchange(ref _lastThumbnailTickMs, now);

        // Cap cached step frames to 1280px max width so preview encoding stays lightweight.
        return session.TryGetCachedFrame(maxWidth: 1280);
    }

    private static double GetElapsedMs(long startTimestamp)
        => Math.Max(0.0, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    private static string FormatDuration(TimeSpan elapsed)
    {
        var h = (int)elapsed.TotalHours;
        return $"用时 {h}h {elapsed.Minutes}m {elapsed.Seconds}s";
    }

    private void EmitConnectExtrasDiagnostics(MaaConnectBuildResult buildResult, bool isPostLaunchRetry)
    {
        var prefix = isPostLaunchRetry ? "模拟器启动后重试：" : "";
        switch (buildResult.ActiveExtra)
        {
            case ActiveEmulatorExtra.Ld:
                if (buildResult.ResolvedLdPid is > 0 && !string.IsNullOrWhiteSpace(buildResult.ResolvedLdInstallDir))
                    Emit(LogLevel.Info, $"{prefix}启用雷电截图增强（PID={buildResult.ResolvedLdPid}）");
                else
                    Emit(LogLevel.Warning, $"{prefix}已开启雷电增强但未解析到运行中的雷电进程，将回退标准截图模式。");
                break;

            case ActiveEmulatorExtra.Mumu:
                if (!string.IsNullOrWhiteSpace(buildResult.ResolvedMumuInstallDir))
                    Emit(LogLevel.Info, $"{prefix}启用 MuMu 12 增强模式（实例 #{buildResult.ResolvedMumuIndex}）");
                else
                    Emit(LogLevel.Warning, $"{prefix}已开启 MuMu 12 增强但未找到 MuMu 安装目录，将回退标准模式。");
                break;
        }
    }

    private void SetPhase(RunnerPhase phase)
    {
        lock (_stateLock) _phase = phase;
        PhaseChanged?.Invoke(phase);
    }

    private void EmitSection(string header)
    {
        InvokeLogEmitted(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", header, IsSectionDivider: true));
    }

    private void Emit(LogLevel level, string message, string? durationText = null, MaaImageFrame? thumbnail = null)
    {
        var safeThumbnail = level == LogLevel.Debug ? null : thumbnail;
        InvokeLogEmitted(new HaaLogEntry(DateTime.Now, level, "HAA", message, DurationText: durationText, Thumbnail: safeThumbnail));
    }

    private void InvokeLogEmitted(HaaLogEntry entry)
    {
        lock (_logLock)
            LogEmitted?.Invoke(entry);
    }

    private enum StartupStageKind
    {
        Succeeded,
        CanceledBySibling,
        Failed,
        Faulted
    }

    private sealed record StartupStageResult(
        StartupStageKind Kind,
        bool PreflightFailed = false,
        string? ErrorLogMessage = null,
        string? OutcomeSummary = null,
        Exception? Exception = null)
    {
        public static StartupStageResult Success() => new(StartupStageKind.Succeeded);
        public static StartupStageResult Canceled() => new(StartupStageKind.CanceledBySibling);
        public static StartupStageResult Failed(bool preflightFailed, string errorLogMessage, string outcomeSummary)
            => new(StartupStageKind.Failed, preflightFailed, errorLogMessage, outcomeSummary);
        public static StartupStageResult Faulted(Exception ex)
            => new(StartupStageKind.Faulted, Exception: ex);
    }

    private static bool DefaultLaunchEmulator(string exePath, string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task RunShellCommandLineAsync(string commandLine, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C {commandLine.Trim()}",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Script failure is logged non-fatally and never crashes the runner.
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
