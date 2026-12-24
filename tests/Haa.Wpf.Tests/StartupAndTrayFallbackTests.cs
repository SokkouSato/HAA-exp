using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Tests;

public static class StartupAndTrayFallbackTests
{
    private sealed class CountingRetentionPolicyService : IDebugRetentionPolicyService
    {
        private int _cleanCallCount;

        public int CleanCallCount => Volatile.Read(ref _cleanCallCount);
        public int LogRetentionDays => 7;
        public int MaxDebugImages => 50;
        public event Action<DebugRetentionPolicySnapshot>? PolicyChanged { add { } remove { } }

        public DebugRetentionPolicySnapshot GetCurrentPolicy() => new(LogRetentionDays, MaxDebugImages);
        public DebugRetentionPolicySnapshot UpdateDefaults(int logRetentionDays, int maxDebugImages) => new(logRetentionDays, maxDebugImages);
        public DebugRetentionPolicySnapshot ReloadFromConfig() => new(LogRetentionDays, MaxDebugImages);

        public Task<DebugCleanupResult> CleanAsync(
            int? overrideRetentionDays = null,
            int? overrideMaxImages = null,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _cleanCallCount);
            return Task.FromResult(new DebugCleanupResult(0, 0, LogRetentionDays, MaxDebugImages, overrideRetentionDays.HasValue || overrideMaxImages.HasValue));
        }

        public Task<DebugDirectoryStats> GetStatsAsync(CancellationToken ct = default)
            => Task.FromResult(new DebugDirectoryStats(0, 0, 0, 0, 0, 0));
    }

    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        runner.AddAsync("Startup.MinimizedToTray_RunsSchedulerAndAutoStartWithoutContentRendered_DefersAnnouncementUntilRestore", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-startup-tray-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
            File.WriteAllText(Path.Combine(tempDir, "assets", "announcement.md"), "### v2.2.0 更新 (NEW)\n- 最小化托盘启动回归测试\n");
            var adbFile = Path.Combine(tempDir, "adb.exe");
            File.WriteAllText(adbFile, "stub");

            try
            {
                int taskRuns = 0;
                var runDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var dialogs = new FakeDialogService { NextAnnouncementDoNotShowAgain = true };
                var env = new FakeEmulatorEnv();
                var session = new FakeSession
                {
                    RunTaskHandler = (_, _) =>
                    {
                        Interlocked.Increment(ref taskRuns);
                        runDone.TrySetResult();
                        return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                    }
                };
                var retention = new CountingRetentionPolicyService();

                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                configStore.Current.Update.AutoCheck = false;
                configStore.Current.Ui.StartMinimized = true;
                configStore.Current.Ui.MinimizeToTray = true;
                configStore.Current.Ui.AutoStartTasksOnLaunch = true;

                var discovery = new EmulatorDiscovery(env);
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(
                    repoRoot,
                    runtimeFactory,
                    discovery,
                    agentLauncher: new FakeAgentLauncher(),
                    postActionSystem: new NoopPostActionSystem());
                var updateSvc = new UpdateService(tempDir, "2.2.0");

                using var vm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    dialogs,
                    launchOptions: AppLaunchOptions.Default,
                    retentionPolicy: retention);
                vm.Connection.AdbPath = adbFile;
                vm.Connection.Address = "emulator-5554";
                foreach (var t in vm.TaskQueue.Tasks)
                    t.IsEnabled = t.Model.Entry == "Startup.Entry";

                var events = new List<string>();
                Func<Task>? contentRenderedHandler = null;
                Task? postStartupTask = null;

                App.StartMainWindowLifecycle(
                    smokeUiMode: false,
                    startMinimized: configStore.Current.Ui.StartMinimized,
                    autoRun: vm.LaunchOptions.AutoRun,
                    setWindowMinimized: () => events.Add("minimize"),
                    showWindow: () => events.Add("show"),
                    registerContentRendered: handler => contentRenderedHandler = handler,
                    runSmokeUiVerificationAsync: () => Task.CompletedTask,
                    showAnnouncementIfNeeded: () => vm.ShowAnnouncementIfNeeded(),
                    schedulePostStartupTasks: () =>
                    {
                        events.Add("post-startup");
                        postStartupTask = vm.RunPostStartupTasksAsync();
                    });

                Assert.Equal(3, events.Count);
                Assert.Equal("minimize", events[0]);
                Assert.Equal("show", events[1]);
                Assert.Equal("post-startup", events[2]);
                Assert.NotNull(postStartupTask);

                await postStartupTask!;
                var hit = await Task.WhenAny(runDone.Task, Task.Delay(5000));
                Assert.True(ReferenceEquals(hit, runDone.Task), "AutoStartTasksOnLaunch did not run while minimized to tray.");
                Assert.True(vm.HasStartedPostStartupTasks);
                Assert.True(vm.Scheduler.IsRunning, "Scheduler must start without waiting for ContentRendered.");
                Assert.Equal(1, Volatile.Read(ref taskRuns));
                Assert.Equal(1, retention.CleanCallCount);
                Assert.Equal(0, dialogs.AnnouncementShowCount);

                // Later interactive restore triggers first ContentRendered -> shows unread announcement without re-running startup tasks.
                Assert.NotNull(contentRenderedHandler);
                await contentRenderedHandler!();
                await Task.Delay(120);

                Assert.Equal(1, dialogs.AnnouncementShowCount);
                Assert.Equal(1, Volatile.Read(ref taskRuns));
                Assert.Equal(1, retention.CleanCallCount);
            }
            finally
            {
                Cleanup(tempDir);
            }
        });

        runner.AddAsync("Startup.MinimizedToTray_AutoRunClaimsSlotAndRunsWithoutContentRendered", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-startup-autorun-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
            File.WriteAllText(Path.Combine(tempDir, "assets", "announcement.md"), "### v2.2.0 更新 (NEW)\n- 定时启动不应弹出公告\n");
            var adbFile = Path.Combine(tempDir, "adb.exe");
            File.WriteAllText(adbFile, "stub");

            try
            {
                var clock = new DateTime(2026, 12, 23, 6, 30, 10, DateTimeKind.Local);
                int autoRuns = 0;
                var runDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var dialogs = new FakeDialogService { NextAnnouncementDoNotShowAgain = true };
                var env = new FakeEmulatorEnv();
                var session = new FakeSession
                {
                    RunTaskHandler = (_, _) =>
                    {
                        Interlocked.Increment(ref autoRuns);
                        runDone.TrySetResult();
                        return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                    }
                };
                var retention = new CountingRetentionPolicyService();

                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                configStore.Current.Update.AutoCheck = false;
                configStore.Current.Ui.StartMinimized = true;
                configStore.Current.Ui.MinimizeToTray = true;
                configStore.Current.Ui.AutoStartTasksOnLaunch = false;
                configStore.Current.Schedule.EnsureSlotCount();
                configStore.Current.Schedule.Slots[0].Enabled = true;
                configStore.Current.Schedule.Slots[0].Hour = 6;
                configStore.Current.Schedule.Slots[0].Minute = 30;

                var discovery = new EmulatorDiscovery(env);
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(
                    repoRoot,
                    runtimeFactory,
                    discovery,
                    agentLauncher: new FakeAgentLauncher(),
                    postActionSystem: new NoopPostActionSystem());
                var updateSvc = new UpdateService(tempDir, "2.2.0");

                using var vm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    dialogs,
                    launchOptions: AppLaunchOptions.Parse(["--autorun", "--schedule-slot", "1"]),
                    schedulerClock: () => clock,
                    retentionPolicy: retention);
                vm.Connection.AdbPath = adbFile;
                vm.Connection.Address = "emulator-5554";
                foreach (var t in vm.TaskQueue.Tasks)
                    t.IsEnabled = t.Model.Entry == "Startup.Entry";

                Func<Task>? contentRenderedHandler = null;
                Task? postStartupTask = null;

                App.StartMainWindowLifecycle(
                    smokeUiMode: false,
                    startMinimized: configStore.Current.Ui.StartMinimized,
                    autoRun: vm.LaunchOptions.AutoRun,
                    setWindowMinimized: () => { },
                    showWindow: () => { },
                    registerContentRendered: handler => contentRenderedHandler = handler,
                    runSmokeUiVerificationAsync: () => Task.CompletedTask,
                    showAnnouncementIfNeeded: () => vm.ShowAnnouncementIfNeeded(),
                    schedulePostStartupTasks: () => postStartupTask = vm.RunPostStartupTasksAsync());

                Assert.NotNull(postStartupTask);
                await postStartupTask!;
                var hit = await Task.WhenAny(runDone.Task, Task.Delay(5000));
                Assert.True(ReferenceEquals(hit, runDone.Task), "--autorun did not run while minimized to tray.");
                Assert.True(vm.Scheduler.IsRunning);
                Assert.Equal(1, Volatile.Read(ref autoRuns));
                Assert.Equal(1, retention.CleanCallCount);

                // Even after ContentRendered fires, --autorun skips announcement and never re-runs startup tasks.
                await contentRenderedHandler!();
                await Task.Delay(120);
                Assert.Equal(0, dialogs.AnnouncementShowCount);
                Assert.Equal(1, Volatile.Read(ref autoRuns));
                Assert.Equal(1, retention.CleanCallCount);
            }
            finally
            {
                Cleanup(tempDir);
            }
        });

        runner.AddAsync("Startup.RunPostStartupTasksAsync_OnceOnlyGuardPreventsDuplicateExecution", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-startup-once-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var adbFile = Path.Combine(tempDir, "adb.exe");
            File.WriteAllText(adbFile, "stub");

            try
            {
                int taskRuns = 0;
                var runDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var dialogs = new FakeDialogService();
                var env = new FakeEmulatorEnv();
                var session = new FakeSession
                {
                    RunTaskHandler = (_, _) =>
                    {
                        Interlocked.Increment(ref taskRuns);
                        runDone.TrySetResult();
                        return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                    }
                };
                var retention = new CountingRetentionPolicyService();

                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                configStore.Current.Update.AutoCheck = false;
                configStore.Current.Ui.AutoStartTasksOnLaunch = true;

                var discovery = new EmulatorDiscovery(env);
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(
                    repoRoot,
                    runtimeFactory,
                    discovery,
                    agentLauncher: new FakeAgentLauncher(),
                    postActionSystem: new NoopPostActionSystem());
                var updateSvc = new UpdateService(tempDir, "2.2.0");

                using var vm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    dialogs,
                    retentionPolicy: retention);
                vm.Connection.AdbPath = adbFile;
                vm.Connection.Address = "emulator-5554";
                foreach (var t in vm.TaskQueue.Tasks)
                    t.IsEnabled = t.Model.Entry == "Startup.Entry";

                await Task.WhenAll(
                    vm.RunPostStartupTasksAsync(),
                    vm.RunPostStartupTasksAsync());
                await vm.RunPostStartupTasksAsync();

                var hit = await Task.WhenAny(runDone.Task, Task.Delay(5000));
                Assert.True(ReferenceEquals(hit, runDone.Task), "Startup automation did not execute.");
                await Task.Delay(120);

                Assert.True(vm.HasStartedPostStartupTasks);
                Assert.True(vm.Scheduler.IsRunning);
                Assert.Equal(1, retention.CleanCallCount);
                Assert.Equal(1, Volatile.Read(ref taskRuns));
            }
            finally
            {
                Cleanup(tempDir);
            }
        });

        runner.AddAsync("Startup.SmokeUiMode_WaitsForContentRenderedAndSkipsPostStartupTasks", async () =>
        {
            bool minimized = false;
            bool shown = false;
            int postStartupCalls = 0;
            int smokeCalls = 0;
            int announcementCalls = 0;
            Func<Task>? contentRenderedHandler = null;

            App.StartMainWindowLifecycle(
                smokeUiMode: true,
                startMinimized: true,
                autoRun: false,
                setWindowMinimized: () => minimized = true,
                showWindow: () => shown = true,
                registerContentRendered: handler => contentRenderedHandler = handler,
                runSmokeUiVerificationAsync: () =>
                {
                    smokeCalls++;
                    return Task.CompletedTask;
                },
                showAnnouncementIfNeeded: () => announcementCalls++,
                schedulePostStartupTasks: () => postStartupCalls++);

            Assert.False(minimized, "Smoke UI mode must not minimize the window.");
            Assert.True(shown);
            Assert.Equal(0, postStartupCalls);
            Assert.Equal(0, smokeCalls);
            Assert.Equal(0, announcementCalls);

            Assert.NotNull(contentRenderedHandler);
            await contentRenderedHandler!();

            Assert.Equal(1, smokeCalls);
            Assert.Equal(0, postStartupCalls);
            Assert.Equal(0, announcementCalls);
        });

        runner.Add("TrayFallback.FailedNimAdd_KeepsShowInTaskbarAndPreventsHide", () =>
        {
            const uint taskbarCreatedMsg = 0xC123;
            bool allowNimAdd = false;
            var calls = new List<(uint Msg, string Tip)>();

            using var tray = new TrayIconService(
                window: null,
                onRestore: () => { },
                isRunningProvider: () => false,
                onToggleRun: () => { },
                onExit: () => { },
                notifyIconHandler: (uint msg, ref TrayIconService.NOTIFYICONDATA data) =>
                {
                    calls.Add((msg, data.szTip ?? ""));
                    if (msg == TrayIconService.NIM_ADD)
                        return allowNimAdd;
                    return true;
                },
                taskbarCreatedMsg: taskbarCreatedMsg,
                hwndOverride: (nint)0x1234,
                iconHandleProvider: () => (nint)1);

            bool showInTaskbar = true;
            int hideCalls = 0;

            var hid = MainWindow.TryHideToTray(
                ensureTrayVisible: () => tray.SetVisible(true, "HAA - 127.0.0.1:16384"),
                setShowInTaskbar: v => showInTaskbar = v,
                hideWindow: () => hideCalls++,
                out var hiddenToTray);

            Assert.False(hid);
            Assert.False(hiddenToTray);
            Assert.True(showInTaskbar, "ShowInTaskbar must remain true when NIM_ADD fails.");
            Assert.Equal(0, hideCalls);
            Assert.False(tray.IsVisible);
            Assert.True(tray.DesiredVisible);
            Assert.Equal("HAA - 127.0.0.1:16384", tray.SavedTooltip);
            Assert.Equal(1, calls.Count);
            Assert.Equal(TrayIconService.NIM_ADD, calls[0].Msg);

            // Once NIM_ADD succeeds, HideToTray hides the window and clears ShowInTaskbar.
            allowNimAdd = true;
            hid = MainWindow.TryHideToTray(
                ensureTrayVisible: () => tray.SetVisible(true, "HAA - 127.0.0.1:16384"),
                setShowInTaskbar: v => showInTaskbar = v,
                hideWindow: () => hideCalls++,
                out hiddenToTray);

            Assert.True(hid);
            Assert.True(hiddenToTray);
            Assert.False(showInTaskbar);
            Assert.Equal(1, hideCalls);
            Assert.True(tray.IsVisible);
        });

        runner.Add("TrayFallback.TaskbarCreated_RecoversAfterInitialFailureAndExplorerRestart", () =>
        {
            const uint taskbarCreatedMsg = 0xC456;
            bool allowNimAdd = false;
            var calls = new List<(uint Msg, string Tip)>();

            using var tray = new TrayIconService(
                window: null,
                onRestore: () => { },
                isRunningProvider: () => false,
                onToggleRun: () => { },
                onExit: () => { },
                notifyIconHandler: (uint msg, ref TrayIconService.NOTIFYICONDATA data) =>
                {
                    calls.Add((msg, data.szTip ?? ""));
                    if (msg == TrayIconService.NIM_ADD)
                        return allowNimAdd;
                    return true;
                },
                taskbarCreatedMsg: taskbarCreatedMsg,
                hwndOverride: (nint)0x5678,
                iconHandleProvider: () => (nint)1);

            // 1. Initial NIM_ADD fails at logon, but desired visibility and tooltip are preserved.
            Assert.False(tray.SetVisible(true, "HAA - 127.0.0.1:16384"));
            Assert.False(tray.IsVisible);
            Assert.True(tray.DesiredVisible);
            Assert.Equal("HAA - 127.0.0.1:16384", tray.SavedTooltip);

            // 2. Explorer broadcasts TaskbarCreated -> TrayIconService retries NIM_ADD with saved tooltip.
            allowNimAdd = true;
            bool handled = false;
            tray.ProcessWindowMessage((nint)0x5678, unchecked((int)taskbarCreatedMsg), nint.Zero, nint.Zero, ref handled);

            Assert.True(tray.IsVisible, "TaskbarCreated must recover tray icon after initial NIM_ADD failure.");
            Assert.Equal(2, calls.Count);
            Assert.Equal(TrayIconService.NIM_ADD, calls[1].Msg);
            Assert.Equal("HAA - 127.0.0.1:16384", calls[1].Tip);

            // 3. Updating tooltip uses NIM_MODIFY and updates saved tooltip.
            Assert.True(tray.SetVisible(true, "HAA - MuMu12"));
            Assert.Equal(3, calls.Count);
            Assert.Equal(TrayIconService.NIM_MODIFY, calls[2].Msg);
            Assert.Equal("HAA - MuMu12", calls[2].Tip);

            // 4. Subsequent Explorer restart re-adds with the latest saved tooltip.
            tray.ProcessWindowMessage((nint)0x5678, unchecked((int)taskbarCreatedMsg), nint.Zero, nint.Zero, ref handled);
            Assert.True(tray.IsVisible);
            Assert.Equal(4, calls.Count);
            Assert.Equal(TrayIconService.NIM_ADD, calls[3].Msg);
            Assert.Equal("HAA - MuMu12", calls[3].Tip);

            // 5. Hiding the tray icon clears DesiredVisible so future TaskbarCreated broadcasts do not recreate it.
            Assert.True(tray.SetVisible(false));
            Assert.False(tray.IsVisible);
            Assert.False(tray.DesiredVisible);
            Assert.Equal(5, calls.Count);
            Assert.Equal(TrayIconService.NIM_DELETE, calls[4].Msg);

            tray.ProcessWindowMessage((nint)0x5678, unchecked((int)taskbarCreatedMsg), nint.Zero, nint.Zero, ref handled);
            Assert.False(tray.IsVisible);
            Assert.Equal(5, calls.Count);
        });

        runner.Add("CloseToTray.EnabledAndTrayAvailable_CancelsCloseAndHidesToTray", () =>
        {
            using var tray = new TrayIconService(
                window: null,
                onRestore: () => { },
                isRunningProvider: () => false,
                onToggleRun: () => { },
                onExit: () => { },
                notifyIconHandler: (uint _, ref TrayIconService.NOTIFYICONDATA _) => true,
                taskbarCreatedMsg: 0xC789,
                hwndOverride: (nint)0x2222,
                iconHandleProvider: () => (nint)1);

            bool showInTaskbar = true;
            bool hiddenToTray = false;
            int hideCalls = 0;

            var intercepted = MainWindow.TryHandleClosingToTray(
                closeToTray: true,
                explicitExitRequested: false,
                smokeUiMode: false,
                tryHideToTray: () => MainWindow.TryHideToTray(
                    ensureTrayVisible: () => tray.SetVisible(true, "HAA"),
                    setShowInTaskbar: v => showInTaskbar = v,
                    hideWindow: () => hideCalls++,
                    out hiddenToTray),
                out var cancelClose);

            Assert.True(intercepted);
            Assert.True(cancelClose);
            Assert.True(hiddenToTray);
            Assert.False(showInTaskbar);
            Assert.Equal(1, hideCalls);
            Assert.True(tray.IsVisible);
        });

        runner.Add("CloseToTray.EnabledButTrayUnavailable_DegradesSafelyToNormalExit", () =>
        {
            using var tray = new TrayIconService(
                window: null,
                onRestore: () => { },
                isRunningProvider: () => false,
                onToggleRun: () => { },
                onExit: () => { },
                notifyIconHandler: (uint _, ref TrayIconService.NOTIFYICONDATA _) => false,
                taskbarCreatedMsg: 0xC790,
                hwndOverride: (nint)0x3333,
                iconHandleProvider: () => (nint)1);

            bool showInTaskbar = true;
            bool hiddenToTray = false;
            int hideCalls = 0;

            var intercepted = MainWindow.TryHandleClosingToTray(
                closeToTray: true,
                explicitExitRequested: false,
                smokeUiMode: false,
                tryHideToTray: () => MainWindow.TryHideToTray(
                    ensureTrayVisible: () => tray.SetVisible(true, "HAA"),
                    setShowInTaskbar: v => showInTaskbar = v,
                    hideWindow: () => hideCalls++,
                    out hiddenToTray),
                out var cancelClose);

            Assert.False(intercepted);
            Assert.False(cancelClose, "When tray icon fails to register, closing must degrade safely to normal exit.");
            Assert.False(hiddenToTray);
            Assert.True(showInTaskbar);
            Assert.Equal(0, hideCalls);
        });

        runner.Add("CloseToTray.ExplicitExitOrDisabledOrSmokeMode_AllowsNormalExit", () =>
        {
            int hideAttempts = 0;
            bool TryHide()
            {
                hideAttempts++;
                return true;
            }

            Assert.False(MainWindow.TryHandleClosingToTray(false, false, false, TryHide, out var cancel1));
            Assert.False(cancel1);
            Assert.False(MainWindow.TryHandleClosingToTray(true, explicitExitRequested: true, false, TryHide, out var cancel2));
            Assert.False(cancel2);
            Assert.False(MainWindow.TryHandleClosingToTray(true, false, smokeUiMode: true, TryHide, out var cancel3));
            Assert.False(cancel3);
            Assert.Equal(0, hideAttempts);
        });

        runner.Add("CloseToTray.TryHideToTray_HidesWindowBeforeClearingShowInTaskbar", () =>
        {
            var steps = new List<string>();
            var hid = MainWindow.TryHideToTray(
                ensureTrayVisible: () =>
                {
                    steps.Add("tray");
                    return true;
                },
                setShowInTaskbar: show => steps.Add(show ? "taskbar:true" : "taskbar:false"),
                hideWindow: () => steps.Add("hide"),
                out var hiddenToTray);

            Assert.True(hid);
            Assert.True(hiddenToTray);
            Assert.Equal(3, steps.Count);
            Assert.Equal("tray", steps[0]);
            Assert.Equal("hide", steps[1]);
            Assert.Equal("taskbar:false", steps[2]);
        });
    }

    private static void Cleanup(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}
