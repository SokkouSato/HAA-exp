using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Haa.Core.Maa;

public sealed class NativeMaaRuntimeFactory : IMaaRuntimeFactory
{
    private readonly string[] _nativeSearchDirs;

    public NativeMaaRuntimeFactory(params string[] nativeSearchDirs)
    {
        _nativeSearchDirs = nativeSearchDirs;
        if (_nativeSearchDirs.Length > 0)
            MaaNative.RegisterNativeSearchPaths(_nativeSearchDirs);
    }

    public IMaaSession CreateSession() => new NativeMaaSession();
}

/// <summary>
/// Same-process native MaaFramework session wrapping Resource, AdbController, Tasker, and AgentClient.
/// Never blocks inside a mutex during controller/agent connection or task waits.
/// </summary>
public sealed class NativeMaaSession : IMaaSession
{
    private readonly object _handleLock = new();
    private readonly bool _ownsNativeHandles;
    private readonly Action<nint, nint> _bindTaskerController;
    private readonly Action<nint, nint> _registerControllerSink;
    private nint _resource;
    private nint _controller;
    private nint _tasker;
    private nint _agentClient;
    private Task<bool>? _activeAgentConnectTask;
    private bool _controllerBound;
    private bool _controllerSinkRegistered;
    private long _taskerSinkId;
    private MaaEventCallback? _sinkDelegate;
    private GCHandle _sinkPin;
    private bool _disposed;
    private string _runId = "";

    public string FrameworkVersion => MaaNative.GetVersionString();
    public bool IsConnected => _controller != nint.Zero && MaaNative.MaaControllerConnected(_controller) != 0;
    public bool IsAgentConnected => _agentClient != nint.Zero && MaaNative.MaaAgentClientConnected(_agentClient) != 0;
    public string RunId
    {
        get => Volatile.Read(ref _runId);
        set => Volatile.Write(ref _runId, value ?? "");
    }

    public event Action<MaaEventMessage>? TaskerEvent;
    public event Action<StageTimingRecord>? StageTimingRecorded;

    public NativeMaaSession()
    {
        _ownsNativeHandles = true;
        _bindTaskerController = static (tasker, ctrl) => MaaNative.MaaTaskerBindController(tasker, ctrl);
        _registerControllerSink = static (client, ctrl) => MaaNative.MaaAgentClientRegisterControllerSink(client, ctrl);

        _resource = MaaNative.MaaResourceCreate();
        if (_resource == nint.Zero)
            throw new InvalidOperationException("Failed to create MaaResource.");

        _tasker = MaaNative.MaaTaskerCreate();
        if (_tasker == nint.Zero)
        {
            MaaNative.MaaResourceDestroy(_resource);
            _resource = nint.Zero;
            throw new InvalidOperationException("Failed to create MaaTasker.");
        }

        _sinkDelegate = OnNativeEvent;
        _sinkPin = GCHandle.Alloc(_sinkDelegate);
        var cbPtr = Marshal.GetFunctionPointerForDelegate(_sinkDelegate);
        _taskerSinkId = MaaNative.MaaTaskerAddSink(_tasker, cbPtr, nint.Zero);
        MaaNative.MaaTaskerBindResource(_tasker, _resource);
    }

    internal NativeMaaSession(
        nint tasker,
        Action<nint, nint> bindTaskerController,
        Action<nint, nint> registerControllerSink)
    {
        _ownsNativeHandles = false;
        _tasker = tasker;
        _bindTaskerController = bindTaskerController;
        _registerControllerSink = registerControllerSink;
    }

    private void OnNativeEvent(nint handle, nint messageUtf8, nint detailsJsonUtf8, nint transArg)
    {
        try
        {
            var msg = messageUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(messageUtf8) ?? "" : "";
            var details = detailsJsonUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(detailsJsonUtf8) ?? "{}" : "{}";
            TaskerEvent?.Invoke(new MaaEventMessage(msg, details));
        }
        catch
        {
            // Never let managed exceptions cross native callback boundary.
        }
    }

    public void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw)
    {
        if (!string.IsNullOrWhiteSpace(logDir))
            MaaNative.SetGlobalLogDir(logDir);
        MaaNative.SetGlobalBoolOption(MaaGlobalOption.SaveOnError, saveOnError);
        MaaNative.SetGlobalBoolOption(MaaGlobalOption.SaveDraw, saveDraw);
    }

    public void ConfigureInference(string backend)
    {
        if (_disposed || _resource == nint.Zero)
            return;
        var ep = (backend ?? "Auto").Trim().ToLowerInvariant() switch
        {
            "cpu" => MaaInferenceExecutionProvider.CPU,
            "directml" or "gpu" => MaaInferenceExecutionProvider.DirectML,
            "webgpu" => MaaInferenceExecutionProvider.WebGPU,
            _ => MaaInferenceExecutionProvider.Auto,
        };
        MaaNative.SetResourceIntOption(_resource, MaaResOption.InferenceExecutionProvider, (int)ep);
        if (ep == MaaInferenceExecutionProvider.CPU)
            MaaNative.SetResourceIntOption(_resource, MaaResOption.InferenceDevice, -2);
        else
            MaaNative.SetResourceIntOption(_resource, MaaResOption.InferenceDevice, -1);
    }

    private void RecordStageTiming(string stage, long startTimestamp, bool ok, string detail = "")
    {
        var handler = StageTimingRecorded;
        if (handler is null)
            return;

        var durationMs = Math.Max(0.0, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        try
        {
            handler(new StageTimingRecord(RunId, stage, durationMs, ok, detail));
        }
        catch
        {
            // Never let telemetry subscribers disrupt session execution.
        }
    }

    public async Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var startTs = Stopwatch.GetTimestamp();
        var ok = false;
        try
        {
            MaaNative.MaaResourceClear(_resource);

            foreach (var path in bundlePaths)
            {
                ct.ThrowIfCancellationRequested();
                var resId = MaaNative.MaaResourcePostBundle(_resource, path);
                if (resId == 0)
                    return false;

                var status = await WaitJobAsync(() => MaaNative.MaaResourceStatus(_resource, resId), TimeSpan.FromSeconds(30), ct);
                if (status == MaaStatus.Cancelled && ct.IsCancellationRequested)
                    ct.ThrowIfCancellationRequested();
                if (status != MaaStatus.Succeeded)
                    return false;
            }

            ok = MaaNative.MaaResourceLoaded(_resource) != 0;
            return ok;
        }
        finally
        {
            RecordStageTiming("startup", startTs, ok, $"load_resources:bundles={bundlePaths.Count}");
        }
    }

    public async Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var startTs = Stopwatch.GetTimestamp();
        var ok = false;
        try
        {
            DestroyController();

            var screencap = options.ScreencapMethods == 0 ? MaaAdbScreencapMethods.Default : options.ScreencapMethods;
            var input = options.InputMethods == 0 ? MaaAdbInputMethods.Default : options.InputMethods;
            var configJson = string.IsNullOrWhiteSpace(options.ConfigJson) ? "{}" : options.ConfigJson;

            var ctrl = MaaNative.MaaAdbControllerCreate(
                options.AdbPath,
                options.Address,
                screencap,
                input,
                configJson,
                options.AgentBinaryPath ?? "");

            if (ctrl == nint.Zero)
                return false;

            RegisterPendingControllerHandle(ctrl);

            if (options.DisplayRaw)
                MaaNative.SetControllerBoolOption(ctrl, MaaCtrlOption.ScreenshotUseRawSize, true);
            else if (options.DisplayShortSide > 0)
                MaaNative.SetControllerIntOption(ctrl, MaaCtrlOption.ScreenshotTargetShortSide, options.DisplayShortSide);

            var connId = MaaNative.MaaControllerPostConnection(ctrl);
            if (connId == 0)
                return false;

            var timeout = options.Timeout ?? TimeSpan.FromSeconds(15);
            var status = await WaitJobAsync(() => MaaNative.MaaControllerStatus(ctrl, connId), timeout, ct);
            if (status == MaaStatus.Cancelled && ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            if (status != MaaStatus.Succeeded || MaaNative.MaaControllerConnected(ctrl) == 0)
                return false;

            if (!BindControllerAndRegisterSink(ctrl))
                return false;

            ok = true;
            return true;
        }
        finally
        {
            RecordStageTiming("startup", startTs, ok, "connect_controller");
        }
    }

    public string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000)
    {
        ThrowIfDisposed();
        DestroyAgentClient();

        nint client;
        if (useTcp)
        {
            client = MaaNative.MaaAgentClientCreateTcp(0);
        }
        else if (!string.IsNullOrWhiteSpace(preferredIdentifier))
        {
            var idBuf = MaaNative.MaaStringBufferCreate();
            try
            {
                MaaNative.MaaStringBufferSet(idBuf, preferredIdentifier);
                client = MaaNative.MaaAgentClientCreateV2(idBuf);
            }
            finally
            {
                MaaNative.MaaStringBufferDestroy(idBuf);
            }
        }
        else
        {
            client = MaaNative.MaaAgentClientCreateV2(nint.Zero);
        }

        if (client == nint.Zero)
            throw new InvalidOperationException("Failed to create MaaAgentClient.");

        MaaNative.MaaAgentClientSetTimeout(client, timeoutMs);
        MaaNative.MaaAgentClientBindResource(client, _resource);
        MaaNative.MaaAgentClientRegisterResourceSink(client, _resource);
        MaaNative.MaaAgentClientRegisterTaskerSink(client, _tasker);

        if (!BindAgentClientAndRegisterSink(client))
        {
            if (_ownsNativeHandles)
                MaaNative.MaaAgentClientDestroy(client);
            ThrowIfDisposed();
        }

        var outBuf = MaaNative.MaaStringBufferCreate();
        try
        {
            if (MaaNative.MaaAgentClientIdentifier(client, outBuf) == 0)
                throw new InvalidOperationException("Failed to read MaaAgentClient identifier.");
            return MaaNative.ReadStringBuffer(outBuf);
        }
        finally
        {
            MaaNative.MaaStringBufferDestroy(outBuf);
        }
    }

    public async Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var startTs = Stopwatch.GetTimestamp();
        var ok = false;
        try
        {
            ok = await ConnectAgentCoreAsync(
                timeout,
                ct,
                setTimeout: (client, ms) => MaaNative.MaaAgentClientSetTimeout(client, ms),
                connect: client => MaaNative.MaaAgentClientConnect(client) != 0,
                disconnect: client => MaaNative.MaaAgentClientDisconnect(client)).ConfigureAwait(false);
            return ok;
        }
        finally
        {
            RecordStageTiming("startup", startTs, ok, "connect_agent");
        }
    }

    internal async Task<bool> ConnectAgentCoreAsync(
        TimeSpan timeout,
        CancellationToken ct,
        Action<nint, long> setTimeout,
        Func<nint, bool> connect,
        Action<nint> disconnect,
        TimeSpan? timeoutBuffer = null)
    {
        nint client;
        Task<bool> connectTask;
        lock (_handleLock)
        {
            ThrowIfDisposed();
            client = _agentClient;
            if (client == nint.Zero)
                throw new InvalidOperationException("AgentClient not prepared.");

            setTimeout(client, (long)Math.Max(1000, timeout.TotalMilliseconds));
            connectTask = Task.Run(() => connect(client));
            _activeAgentConnectTask = connectTask;
        }

        try
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var effectiveWait = timeout + (timeoutBuffer ?? TimeSpan.FromSeconds(2));
            var delayTask = Task.Delay(effectiveWait, delayCts.Token);
            var completed = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
            if (completed != connectTask)
            {
                try { disconnect(client); } catch { }
                try { await connectTask.ConfigureAwait(false); } catch { }
                ct.ThrowIfCancellationRequested();
                return false;
            }

            delayCts.Cancel();
            return await connectTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_handleLock)
            {
                if (ReferenceEquals(_activeAgentConnectTask, connectTask))
                    _activeAgentConnectTask = null;
            }
        }
    }

    public void DisconnectAgent()
    {
        nint client;
        lock (_handleLock)
            client = _agentClient;
        if (client != nint.Zero)
        {
            var startTs = Stopwatch.GetTimestamp();
            try { MaaNative.MaaAgentClientDisconnect(client); } catch { }
            RecordStageTiming("stop", startTs, true, "disconnect_agent");
        }
    }

    public async Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var overrideJson = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
        var taskId = MaaNative.MaaTaskerPostTask(_tasker, entry, overrideJson);
        if (taskId == 0)
            return new MaaTaskRunResult(false, MaaStatus.Invalid, $"MaaTaskerPostTask failed for '{entry}'.");

        using var reg = ct.Register(PostStop);
        var status = await WaitJobAsync(
            () => MaaNative.MaaTaskerStatus(_tasker, taskId),
            TimeSpan.FromHours(12),
            ct,
            cancelGraceTimeout: TimeSpan.FromSeconds(3));
        return new MaaTaskRunResult(status == MaaStatus.Succeeded, status);
    }

    public void PostStop()
    {
        if (_tasker != nint.Zero)
            MaaNative.MaaTaskerPostStop(_tasker);
    }

    public async Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        nint ctrl;
        lock (_handleLock)
            ctrl = _controller;
        if (ctrl == nint.Zero || MaaNative.MaaControllerConnected(ctrl) == 0)
            return null;

        var startTs = Stopwatch.GetTimestamp();
        var ok = false;
        try
        {
            var capId = MaaNative.MaaControllerPostScreencap(ctrl);
            if (capId == 0) return null;

            var status = await WaitJobAsync(() => MaaNative.MaaControllerStatus(ctrl, capId), TimeSpan.FromSeconds(10), ct);
            if (status != MaaStatus.Succeeded)
                return null;

            var frame = ReadCachedImageFromController(ctrl);
            ok = frame is not null;
            return frame;
        }
        finally
        {
            RecordStageTiming("screenshot", startTs, ok, "post_screencap");
        }
    }

    public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320)
    {
        if (_disposed) return null;
        nint ctrl;
        lock (_handleLock)
            ctrl = _controller;
        if (ctrl == nint.Zero || MaaNative.MaaControllerConnected(ctrl) == 0)
            return null;

        var startTs = Stopwatch.GetTimestamp();
        var frame = ReadCachedImageFromController(ctrl);
        var result = frame is not null && maxWidth > 0 ? frame.Downscale(maxWidth) : frame;
        RecordStageTiming("screenshot", startTs, result is not null, $"cached_frame:maxW={maxWidth}");
        return result;
    }

    private static MaaImageFrame? ReadCachedImageFromController(nint ctrl)
    {
        var imgBuf = MaaNative.MaaImageBufferCreate();
        try
        {
            if (MaaNative.MaaControllerCachedImage(ctrl, imgBuf) == 0)
                return null;
            if (MaaNative.MaaImageBufferIsEmpty(imgBuf) != 0)
                return null;

            var width = MaaNative.MaaImageBufferWidth(imgBuf);
            var height = MaaNative.MaaImageBufferHeight(imgBuf);
            var channels = MaaNative.MaaImageBufferChannels(imgBuf);
            var rawPtr = MaaNative.MaaImageBufferGetRawData(imgBuf);
            if (width <= 0 || height <= 0 || channels <= 0 || rawPtr == nint.Zero)
                return null;

            var byteCount = checked(width * height * channels);
            var buffer = new byte[byteCount];
            Marshal.Copy(rawPtr, buffer, 0, byteCount);
            return new MaaImageFrame(width, height, channels, buffer);
        }
        catch
        {
            return null;
        }
        finally
        {
            MaaNative.MaaImageBufferDestroy(imgBuf);
        }
    }

    public (int Width, int Height)? GetResolution()
    {
        nint ctrl;
        lock (_handleLock)
            ctrl = _controller;
        if (ctrl == nint.Zero) return null;
        return MaaNative.MaaControllerGetResolution(ctrl, out var w, out var h) != 0 ? (w, h) : null;
    }

    public static ActiveEmulatorExtra ResolveActiveExtra(Config.ConnectionConfig conn)
    {
        ArgumentNullException.ThrowIfNull(conn);
        return ResolveActiveExtra(
            presetName: conn.PresetName,
            ldExtrasEnabled: conn.LdExtrasEnabled,
            mumuExtrasEnabled: conn.MumuExtrasEnabled,
            avdExtrasEnabled: conn.AvdExtrasEnabled,
            modAvdExtrasEnabled: conn.ModAvdExtrasEnabled,
            androwsExtrasEnabled: conn.AndrowsExtrasEnabled);
    }

    public static ActiveEmulatorExtra ResolveActiveExtra(
        string? presetName,
        bool ldExtrasEnabled,
        bool mumuExtrasEnabled,
        bool avdExtrasEnabled,
        bool modAvdExtrasEnabled,
        bool androwsExtrasEnabled)
    {
        var preset = (presetName ?? "").Trim();
        if (!string.IsNullOrEmpty(preset))
        {
            if ((preset.Equals("雷电模拟器", StringComparison.OrdinalIgnoreCase) ||
                 preset.Equals("LDPlayer", StringComparison.OrdinalIgnoreCase)) &&
                ldExtrasEnabled)
            {
                return ActiveEmulatorExtra.Ld;
            }

            if ((preset.Equals("MuMu 模拟器 12", StringComparison.OrdinalIgnoreCase) ||
                 preset.Equals("MuMu 模拟器", StringComparison.OrdinalIgnoreCase) ||
                 preset.Equals("MuMu12", StringComparison.OrdinalIgnoreCase) ||
                 preset.Equals("MuMu", StringComparison.OrdinalIgnoreCase)) &&
                mumuExtrasEnabled)
            {
                return ActiveEmulatorExtra.Mumu;
            }

            if (preset.Equals("ModAVD", StringComparison.OrdinalIgnoreCase))
            {
                if (modAvdExtrasEnabled) return ActiveEmulatorExtra.ModAvd;
                if (avdExtrasEnabled) return ActiveEmulatorExtra.Avd;
            }
            else if (preset.Equals("AVD / ModAVD", StringComparison.OrdinalIgnoreCase) ||
                     preset.Equals("AVD", StringComparison.OrdinalIgnoreCase))
            {
                if (avdExtrasEnabled) return ActiveEmulatorExtra.Avd;
                if (modAvdExtrasEnabled) return ActiveEmulatorExtra.ModAvd;
            }

            if (preset.Equals("Androws", StringComparison.OrdinalIgnoreCase) && androwsExtrasEnabled)
            {
                return ActiveEmulatorExtra.Androws;
            }
        }

        if (ldExtrasEnabled) return ActiveEmulatorExtra.Ld;
        if (mumuExtrasEnabled) return ActiveEmulatorExtra.Mumu;
        if (avdExtrasEnabled) return ActiveEmulatorExtra.Avd;
        if (modAvdExtrasEnabled) return ActiveEmulatorExtra.ModAvd;
        if (androwsExtrasEnabled) return ActiveEmulatorExtra.Androws;
        return ActiveEmulatorExtra.None;
    }

    public static string BuildAdbExtraConfigJson(bool ldExtrasEnabled, string? ldInstallDir, int? ldPid)
        => BuildAdbExtraConfigJson(
            ldExtrasEnabled: ldExtrasEnabled,
            ldInstallDir: ldInstallDir,
            ldPid: ldPid,
            ldIndex: 0);

    public static string BuildAdbExtraConfigJson(
        bool ldExtrasEnabled = false,
        string? ldInstallDir = null,
        int? ldPid = null,
        int ldIndex = 0,
        bool mumuExtrasEnabled = false,
        string? mumuInstallDir = null,
        int mumuIndex = 0,
        bool avdExtrasEnabled = false,
        bool modAvdExtrasEnabled = false,
        string? modAvdInstallDir = null,
        bool androwsExtrasEnabled = false)
    {
        var activeExtra = ResolveActiveExtra(
            presetName: null,
            ldExtrasEnabled: ldExtrasEnabled,
            mumuExtrasEnabled: mumuExtrasEnabled,
            avdExtrasEnabled: avdExtrasEnabled,
            modAvdExtrasEnabled: modAvdExtrasEnabled,
            androwsExtrasEnabled: androwsExtrasEnabled);

        var extras = new JsonObject();

        switch (activeExtra)
        {
            case ActiveEmulatorExtra.Ld:
                if (!string.IsNullOrWhiteSpace(ldInstallDir) && ldPid is > 0)
                {
                    extras["ld"] = new JsonObject
                    {
                        ["enable"] = true,
                        ["path"] = ldInstallDir,
                        ["index"] = Math.Max(0, ldIndex),
                        ["pid"] = ldPid.Value
                    };
                }
                break;

            case ActiveEmulatorExtra.Mumu:
                if (!string.IsNullOrWhiteSpace(mumuInstallDir))
                {
                    extras["mumu"] = new JsonObject
                    {
                        ["enable"] = true,
                        ["path"] = mumuInstallDir,
                        ["index"] = Math.Max(0, mumuIndex)
                    };
                }
                break;

            case ActiveEmulatorExtra.Avd:
                extras["avd"] = new JsonObject { ["enable"] = true };
                break;

            case ActiveEmulatorExtra.ModAvd:
                if (!string.IsNullOrWhiteSpace(modAvdInstallDir))
                {
                    extras["modavd"] = new JsonObject
                    {
                        ["enable"] = true,
                        ["path"] = modAvdInstallDir
                    };
                }
                break;

            case ActiveEmulatorExtra.Androws:
                extras["androws"] = new JsonObject { ["enable"] = true };
                break;
        }

        if (extras.Count == 0)
            return "{}";

        return new JsonObject { ["extras"] = extras }.ToJsonString();
    }

    public static ulong ResolveInputMethodMask(Config.ConnectionConfig conn)
    {
        if (conn.InputMethod != 0)
            return conn.InputMethod;

        var mode = (conn.TouchMode ?? "Auto").Trim();
        var activeExtra = ResolveActiveExtra(conn);
        var hasInputExtras = activeExtra is ActiveEmulatorExtra.Mumu or ActiveEmulatorExtra.ModAvd or ActiveEmulatorExtra.Androws;
        return mode switch
        {
            "MiniTouch" => MaaAdbInputMethods.MinitouchAndAdbKey,
            "MaaTouch" => MaaAdbInputMethods.Maatouch,
            "AdbShell" => MaaAdbInputMethods.AdbShell,
            "EmulatorExtras" => hasInputExtras
                ? MaaAdbInputMethods.EmulatorExtras | MaaAdbInputMethods.Default
                : MaaAdbInputMethods.Default,
            _ => hasInputExtras
                ? MaaAdbInputMethods.Default | MaaAdbInputMethods.EmulatorExtras
                : MaaAdbInputMethods.Default,
        };
    }

    public static ulong ResolveScreencapMethodMask(Config.ConnectionConfig conn, bool extrasConfigured)
    {
        var mask = conn.ScreencapMethod == 0 ? MaaAdbScreencapMethods.Default : conn.ScreencapMethod;
        if (extrasConfigured)
            mask |= MaaAdbScreencapMethods.EmulatorExtras;
        return mask;
    }

    private static async Task<MaaStatus> WaitJobAsync(
        Func<MaaStatus> pollStatus,
        TimeSpan timeout,
        CancellationToken ct,
        TimeSpan? cancelGraceTimeout = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        DateTime? cancelDeadline = null;
        while (true)
        {
            var status = pollStatus();
            if (status is MaaStatus.Succeeded or MaaStatus.Failed or MaaStatus.Cancelled or MaaStatus.Invalid)
                return status;

            var now = DateTime.UtcNow;
            if (now >= deadline)
                return MaaStatus.Failed;

            if (ct.IsCancellationRequested)
            {
                if (cancelGraceTimeout is null or { Ticks: <= 0 })
                    return MaaStatus.Cancelled;

                cancelDeadline ??= now + cancelGraceTimeout.Value;
                if (now >= cancelDeadline.Value)
                    return MaaStatus.Cancelled;
            }

            await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal void RegisterPendingControllerHandle(nint ctrl)
    {
        lock (_handleLock)
        {
            _controller = ctrl;
            _controllerBound = false;
            _controllerSinkRegistered = false;
        }
    }

    internal bool BindControllerAndRegisterSink(nint ctrl)
    {
        lock (_handleLock)
        {
            if (_disposed || _controller != ctrl || ctrl == nint.Zero)
                return false;

            if (_tasker != nint.Zero)
                _bindTaskerController(_tasker, ctrl);
            _controllerBound = true;

            if (_agentClient != nint.Zero && !_controllerSinkRegistered)
            {
                _registerControllerSink(_agentClient, ctrl);
                _controllerSinkRegistered = true;
            }
            return true;
        }
    }

    internal bool BindAgentClientAndRegisterSink(nint client)
    {
        lock (_handleLock)
        {
            if (_disposed || client == nint.Zero)
                return false;

            _agentClient = client;
            _controllerSinkRegistered = false;

            if (_controller != nint.Zero && _controllerBound)
            {
                _registerControllerSink(client, _controller);
                _controllerSinkRegistered = true;
            }
            return true;
        }
    }

    private void DestroyController()
    {
        nint ctrl;
        lock (_handleLock)
        {
            ctrl = _controller;
            _controller = nint.Zero;
            _controllerBound = false;
            _controllerSinkRegistered = false;
        }
        if (_ownsNativeHandles && ctrl != nint.Zero)
            MaaNative.MaaControllerDestroy(ctrl);
    }

    private void DestroyAgentClient()
    {
        if (_ownsNativeHandles)
        {
            DestroyAgentClientCore(
                disconnect: client => MaaNative.MaaAgentClientDisconnect(client),
                destroy: client => MaaNative.MaaAgentClientDestroy(client));
        }
        else
        {
            DestroyAgentClientCore(
                disconnect: static _ => { },
                destroy: static _ => { });
        }
    }

    internal void DestroyAgentClientCore(Action<nint> disconnect, Action<nint> destroy)
    {
        nint client;
        Task<bool>? connectTask;
        lock (_handleLock)
        {
            client = _agentClient;
            _agentClient = nint.Zero;
            connectTask = _activeAgentConnectTask;
            _controllerSinkRegistered = false;
        }
        if (client != nint.Zero)
        {
            try { disconnect(client); } catch { }
            if (connectTask is not null && !connectTask.IsCompleted)
            {
                try { connectTask.GetAwaiter().GetResult(); } catch { }
            }
            lock (_handleLock)
            {
                if (ReferenceEquals(_activeAgentConnectTask, connectTask))
                    _activeAgentConnectTask = null;
            }
            destroy(client);
        }
    }

    internal static NativeMaaSession CreateForAgentSyncTest(nint fakeAgentClient)
    {
        var session = (NativeMaaSession)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NativeMaaSession));
        typeof(NativeMaaSession).GetField("_handleLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session, new object());
        typeof(NativeMaaSession).GetField("_agentClient", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session, fakeAgentClient);
        return session;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var startTs = Stopwatch.GetTimestamp();

        try { PostStop(); } catch { }
        DestroyAgentClient();

        if (_ownsNativeHandles && _tasker != nint.Zero)
        {
            if (_taskerSinkId != 0)
                MaaNative.MaaTaskerRemoveSink(_tasker, _taskerSinkId);
            MaaNative.MaaTaskerDestroy(_tasker);
            _tasker = nint.Zero;
        }
        else
        {
            _tasker = nint.Zero;
        }

        DestroyController();

        if (_ownsNativeHandles && _resource != nint.Zero)
        {
            MaaNative.MaaResourceDestroy(_resource);
            _resource = nint.Zero;
        }
        else
        {
            _resource = nint.Zero;
        }

        if (_sinkPin.IsAllocated)
            _sinkPin.Free();

        RecordStageTiming("stop", startTs, true, "dispose");
    }
}
