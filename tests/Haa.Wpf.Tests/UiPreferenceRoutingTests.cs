using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Tests;

internal static class UiPreferenceRoutingTests
{
    public static void Register(TestRunner runner, InterfaceDocument interfaceDoc)
    {
        runner.Add("UiPreferenceRouting.NonLogAndSliderChanges_SkipLogRebuildsAndTrayUpdates", () =>
        {
            using var vm = CreateMainVm(interfaceDoc, out var dir);
            try
            {
                var now = new DateTime(2026, 12, 23, 8, 30, 15);
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(now, LogLevel.Success, "HAA", "任务开始"));
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(now.AddSeconds(1), LogLevel.Success, "HAA", "战斗完成"));
                Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count);

                var firstItemBefore = vm.TaskQueue.VisibleLogs[0];
                var rebuildsBefore = vm.TaskQueue.VisibleLogRebuildCount;

                int visibleLogCollectionChanges = 0;
                int traySignals = 0;
                var mainProps = new List<string>();
                var queueProps = new List<string>();

                vm.TaskQueue.VisibleLogs.CollectionChanged += (_, _) => visibleLogCollectionChanges++;
                vm.TrayPreferencesChanged += () => traySignals++;
                vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) mainProps.Add(e.PropertyName); };
                vm.TaskQueue.PropertyChanged += (_, e) => { if (e.PropertyName is not null) queueProps.Add(e.PropertyName); };

                // Appearance / wallpaper / motion setters
                vm.Settings.BackgroundOpacityPercent = 65;
                vm.Settings.BackgroundBlurRadius = 14;
                vm.Settings.BackgroundStretch = "Uniform";
                vm.Settings.BackgroundImagePath = Path.Combine(dir, "nonexistent-bg.png");
                vm.Settings.TransitionSpeed = "Fast";

                // Sleep setter
                vm.Settings.PreventSleepWhileRunning = true;

                // TaskQueueUi setters (must NOT rebuild VisibleLogs)
                vm.Settings.UseCardLogStyle = false;
                vm.Settings.HideTaskHoverActions = true;
                vm.Settings.InvertTaskRightClick = true;
                vm.Settings.InverseInsteadOfClear = true;

                // Toast setters (must NOT rebuild VisibleLogs or raise TrayPreferencesChanged)
                vm.Settings.DisableToastAutoDismiss = true;
                vm.Settings.InfoToastDurationSeconds = 10;

                Assert.Equal(rebuildsBefore, vm.TaskQueue.VisibleLogRebuildCount,
                    "Non-log UI preference changes must not call RebuildVisibleLogs().");
                Assert.Equal(0, visibleLogCollectionChanges,
                    "Non-log UI preference changes must not mutate VisibleLogs.");
                Assert.True(ReferenceEquals(firstItemBefore, vm.TaskQueue.VisibleLogs[0]),
                    "Existing VisibleLogs instances must remain untouched.");
                Assert.Equal(0, traySignals,
                    "Non-tray UI preference changes must not raise TrayPreferencesChanged.");

                // Verify live UI property notifications still fired
                Assert.True(mainProps.Contains(nameof(MainViewModel.BackgroundOpacity)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.BackgroundBlurRadius)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.BackgroundStretchMode)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.DisableToastAutoDismiss)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.InfoToastDurationSeconds)));
                Assert.False(mainProps.Contains(nameof(MainViewModel.TitleText)));
                Assert.False(mainProps.Contains(nameof(MainViewModel.ShowTrayIcon)));
                Assert.False(mainProps.Contains(nameof(MainViewModel.MinimizeToTray)));
                Assert.False(mainProps.Contains(nameof(MainViewModel.CloseToTray)));

                Assert.True(queueProps.Contains(nameof(TaskQueueViewModel.UseCardLogStyle)));
                Assert.True(queueProps.Contains(nameof(TaskQueueViewModel.ShowTaskHoverActions)));
                Assert.True(queueProps.Contains(nameof(TaskQueueViewModel.InvertTaskRightClick)));
                Assert.True(queueProps.Contains(nameof(TaskQueueViewModel.ClearOrInverseButtonText)));
                Assert.False(queueProps.Contains(nameof(TaskQueueViewModel.CompactLogs)));
                Assert.False(queueProps.Contains(nameof(TaskQueueViewModel.ShowDetailedLogs)));
            }
            finally { Cleanup(dir); }
        });

        runner.Add("UiPreferenceRouting.LogDisplayChanges_RebuildVisibleLogsWithoutTrayUpdates", () =>
        {
            using var vm = CreateMainVm(interfaceDoc, out var dir);
            try
            {
                var t0 = new DateTime(2026, 12, 23, 9, 15, 30);
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(t0, LogLevel.Success, "HAA", "重复步骤"));
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(t0.AddSeconds(1), LogLevel.Success, "HAA", "重复步骤"));
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(t0.AddSeconds(2), LogLevel.Info, "Agent", "详细调试步骤"));

                // Default: CompactLogs=true, ShowDetailedLogs=false -> 1 compacted visible log
                Assert.Equal(1, vm.TaskQueue.VisibleLogs.Count);
                Assert.Equal(2, vm.TaskQueue.VisibleLogs[0].RepeatCount);

                int traySignals = 0;
                vm.TrayPreferencesChanged += () => traySignals++;

                var rebuilds = vm.TaskQueue.VisibleLogRebuildCount;

                // 1. CompactLogs = false -> rebuilds and expands repeated entries
                vm.Settings.CompactLogs = false;
                Assert.Equal(rebuilds + 1, vm.TaskQueue.VisibleLogRebuildCount);
                Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count);

                // 2. ShowDetailedLogs = true -> rebuilds and reveals Info entry
                vm.Settings.ShowDetailedLogs = true;
                Assert.Equal(rebuilds + 2, vm.TaskQueue.VisibleLogRebuildCount);
                Assert.Equal(3, vm.TaskQueue.VisibleLogs.Count);

                // 3. MaxLogThumbnails change -> rebuilds
                vm.Settings.MaxLogThumbnails = 25;
                Assert.Equal(rebuilds + 3, vm.TaskQueue.VisibleLogRebuildCount);

                // 4. LogDateFormat change -> rebuilds and reformats timestamps
                vm.Settings.LogDateFormat = "MM-dd HH:mm:ss";
                Assert.Equal(rebuilds + 4, vm.TaskQueue.VisibleLogRebuildCount);
                Assert.Contains("12-23 09:15:30", vm.TaskQueue.VisibleLogs[0].FormattedLine);

                Assert.Equal(0, traySignals,
                    "LogDisplay changes must not trigger TrayPreferencesChanged.");
            }
            finally { Cleanup(dir); }
        });

        runner.Add("UiPreferenceRouting.TrayAndTitleChanges_UpdateTrayWithoutRebuildingLogs", () =>
        {
            using var vm = CreateMainVm(interfaceDoc, out var dir);
            try
            {
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "启动完成"));
                var rebuildsBefore = vm.TaskQueue.VisibleLogRebuildCount;

                int traySignals = 0;
                int titleChanges = 0;
                int showTrayChanges = 0;
                int minimizeTrayChanges = 0;
                int closeTrayChanges = 0;

                vm.TrayPreferencesChanged += () => traySignals++;
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(MainViewModel.TitleText)) titleChanges++;
                    else if (e.PropertyName == nameof(MainViewModel.ShowTrayIcon)) showTrayChanges++;
                    else if (e.PropertyName == nameof(MainViewModel.MinimizeToTray)) minimizeTrayChanges++;
                    else if (e.PropertyName == nameof(MainViewModel.CloseToTray)) closeTrayChanges++;
                };

                // Tray toggles
                vm.Settings.ShowTrayIcon = true;
                vm.Settings.MinimizeToTray = true;
                vm.Settings.CloseToTray = true;
                Assert.Equal(3, traySignals);
                Assert.Equal(0, titleChanges);
                Assert.True(showTrayChanges >= 3);
                Assert.True(minimizeTrayChanges >= 3);
                Assert.True(closeTrayChanges >= 3);
                Assert.True(vm.CloseToTray);

                // All 4 title segment toggles must raise both TitleText and TrayPreferencesChanged
                vm.Settings.ShowTitleVersion = false;
                vm.Settings.ShowTitleResource = false;
                vm.Settings.ShowTitleAddress = false;
                vm.Settings.ShowTitleConnectionPreset = false;

                Assert.Equal(4, titleChanges);
                Assert.Equal(7, traySignals);
                Assert.Equal(rebuildsBefore, vm.TaskQueue.VisibleLogRebuildCount,
                    "Tray and title changes must not rebuild VisibleLogs.");
            }
            finally { Cleanup(dir); }
        });

        runner.Add("UiPreferenceRouting.FullRefreshDefaultAndNoneScope", () =>
        {
            using var vm = CreateMainVm(interfaceDoc, out var dir);
            try
            {
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "日志1"));

                int traySignals = 0;
                var mainProps = new List<string>();
                vm.TrayPreferencesChanged += () => traySignals++;
                vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) mainProps.Add(e.PropertyName); };

                var rebuildsBefore = vm.TaskQueue.VisibleLogRebuildCount;

                // None scope is a strict no-op
                vm.RefreshUiPreferences(UiPreferenceChangeScope.None);
                Assert.Equal(rebuildsBefore, vm.TaskQueue.VisibleLogRebuildCount);
                Assert.Equal(0, traySignals);
                Assert.Equal(0, mainProps.Count);

                // Default (UiPreferenceChangeScope.All) performs full refresh
                vm.RefreshUiPreferences();
                Assert.Equal(rebuildsBefore + 1, vm.TaskQueue.VisibleLogRebuildCount);
                Assert.Equal(1, traySignals);
                Assert.True(mainProps.Contains(nameof(MainViewModel.TitleText)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.BackgroundOpacity)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.ShowTrayIcon)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.DisableToastAutoDismiss)));
                Assert.True(mainProps.Contains(nameof(MainViewModel.InfoToastDurationSeconds)));
            }
            finally { Cleanup(dir); }
        });

        runner.Add("UiPreferenceRouting.TrayIconService_CachesTooltipAndSkipsRedundantModify", () =>
        {
            var calls = new List<(uint Message, string Tooltip)>();
            bool nextResult = true;
            using var tray = new TrayIconService(
                window: null,
                onRestore: () => { },
                isRunningProvider: () => false,
                onToggleRun: () => { },
                onExit: () => { },
                notifyIconHandler: (uint msg, ref TrayIconService.NOTIFYICONDATA data) =>
                {
                    calls.Add((msg, data.szTip ?? ""));
                    return nextResult;
                },
                taskbarCreatedMsg: 0xC100,
                hwndOverride: (nint)1,
                iconHandleProvider: () => (nint)1);

            // 1. First show -> NIM_ADD
            Assert.True(tray.SetVisible(true, "HAA (Default)"));
            Assert.True(tray.IsVisible);
            Assert.Equal(1, calls.Count);
            Assert.Equal(TrayIconService.NIM_ADD, calls[0].Message);
            Assert.Equal("HAA (Default)", calls[0].Tooltip);

            // 2. Repeated show with identical tooltip (or whitespace-equivalent) -> skipped (0 NIM_MODIFY)
            Assert.True(tray.SetVisible(true, "HAA (Default)"));
            Assert.True(tray.SetVisible(true, "  HAA (Default)  "));
            Assert.Equal(1, calls.Count);

            // 3. Tooltip changed -> NIM_MODIFY
            Assert.True(tray.SetVisible(true, "HAA (Default) - v2.2.0"));
            Assert.Equal(2, calls.Count);
            Assert.Equal(TrayIconService.NIM_MODIFY, calls[1].Message);
            Assert.Equal("HAA (Default) - v2.2.0", calls[1].Tooltip);

            // 4. Same new tooltip again -> skipped
            Assert.True(tray.SetVisible(true, "HAA (Default) - v2.2.0"));
            Assert.Equal(2, calls.Count);

            // 5. Failed NIM_MODIFY clears native/cached state so retry re-adds via NIM_ADD
            nextResult = false;
            Assert.False(tray.SetVisible(true, "HAA (Other)"));
            Assert.False(tray.IsVisible);
            Assert.Equal(3, calls.Count);
            Assert.Equal(TrayIconService.NIM_MODIFY, calls[2].Message);

            nextResult = true;
            Assert.True(tray.SetVisible(true, "HAA (Other)"));
            Assert.True(tray.IsVisible);
            Assert.Equal(4, calls.Count);
            Assert.Equal(TrayIconService.NIM_ADD, calls[3].Message);
            Assert.Equal("HAA (Other)", calls[3].Tooltip);

            // Subsequent identical call after recovery -> skipped
            Assert.True(tray.SetVisible(true, "HAA (Other)"));
            Assert.Equal(4, calls.Count);

            // 6. Hide -> NIM_DELETE, repeated hide -> skipped
            Assert.True(tray.SetVisible(false));
            Assert.False(tray.IsVisible);
            Assert.Equal(5, calls.Count);
            Assert.Equal(TrayIconService.NIM_DELETE, calls[4].Message);

            Assert.True(tray.SetVisible(false));
            Assert.Equal(5, calls.Count);

            // 7. Re-show with previous tooltip -> NIM_ADD (cache was cleared on delete)
            Assert.True(tray.SetVisible(true, "HAA (Other)"));
            Assert.True(tray.IsVisible);
            Assert.Equal(6, calls.Count);
            Assert.Equal(TrayIconService.NIM_ADD, calls[5].Message);
        });

        runner.Add("UiPreferenceRouting.WallpaperSliderBenchmark_2000Logs_100Ticks", () =>
        {
            using var vm = CreateMainVm(interfaceDoc, out var dir);
            try
            {
                vm.Settings.CompactLogs = false;
                vm.Settings.ShowDetailedLogs = true;

                var start = new DateTime(2026, 12, 23, 10, 0, 0);
                for (int i = 0; i < 2000; i++)
                {
                    vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
                        start.AddMilliseconds(i * 10),
                        LogLevel.Info,
                        "Bench",
                        $"运行日志条目 #{i}"));
                }
                Assert.Equal(2000, vm.TaskQueue.VisibleLogs.Count);

                // Warm up both paths once
                vm.Settings.BackgroundOpacityPercent = 10;
                vm.RefreshUiPreferences(UiPreferenceChangeScope.All);

                int traySignals = 0;
                int visibleLogChanges = 0;
                vm.TrayPreferencesChanged += () => traySignals++;
                vm.TaskQueue.VisibleLogs.CollectionChanged += (_, _) => visibleLogChanges++;

                // Scoped path: 100 wallpaper slider ticks (alternating opacity & blur)
                var rebuildsBeforeScoped = vm.TaskQueue.VisibleLogRebuildCount;
                var allocBeforeScoped = GC.GetAllocatedBytesForCurrentThread();
                var swScoped = Stopwatch.StartNew();
                for (int tick = 0; tick < 100; tick++)
                {
                    if ((tick & 1) == 0)
                        vm.Settings.BackgroundOpacityPercent = (tick % 99) + 1;
                    else
                        vm.Settings.BackgroundBlurRadius = (tick % 30) + 1;
                }
                swScoped.Stop();
                var scopedAllocated = GC.GetAllocatedBytesForCurrentThread() - allocBeforeScoped;
                var scopedRebuilds = vm.TaskQueue.VisibleLogRebuildCount - rebuildsBeforeScoped;

                Assert.Equal(0, scopedRebuilds, "100 wallpaper slider ticks must trigger 0 log rebuilds.");
                Assert.Equal(0, traySignals, "100 wallpaper slider ticks must trigger 0 tray updates.");
                Assert.Equal(0, visibleLogChanges, "100 wallpaper slider ticks must trigger 0 VisibleLogs mutations.");

                // Baseline comparison: 100 unscoped full RefreshUiPreferences(All) calls
                var rebuildsBeforeBaseline = vm.TaskQueue.VisibleLogRebuildCount;
                var allocBeforeBaseline = GC.GetAllocatedBytesForCurrentThread();
                var swBaseline = Stopwatch.StartNew();
                for (int tick = 0; tick < 100; tick++)
                {
                    vm.RefreshUiPreferences(UiPreferenceChangeScope.All);
                }
                swBaseline.Stop();
                var baselineAllocated = GC.GetAllocatedBytesForCurrentThread() - allocBeforeBaseline;
                var baselineRebuilds = vm.TaskQueue.VisibleLogRebuildCount - rebuildsBeforeBaseline;

                Console.WriteLine(
                    $"    [Bench 2000 logs x 100 ticks] Scoped: {swScoped.Elapsed.TotalMilliseconds:F2} ms ({scopedAllocated:N0} B, {scopedRebuilds} rebuilds) vs " +
                    $"Unscoped(All): {swBaseline.Elapsed.TotalMilliseconds:F2} ms ({baselineAllocated:N0} B, {baselineRebuilds} rebuilds)");

                Assert.Equal(100, baselineRebuilds);
                Assert.True(swScoped.Elapsed < swBaseline.Elapsed,
                    $"Expected scoped slider ticks ({swScoped.Elapsed.TotalMilliseconds:F2} ms) to be faster than unscoped baseline ({swBaseline.Elapsed.TotalMilliseconds:F2} ms).");
                Assert.True(scopedAllocated < baselineAllocated,
                    $"Expected scoped slider ticks ({scopedAllocated:N0} B) to allocate less than unscoped baseline ({baselineAllocated:N0} B).");
            }
            finally { Cleanup(dir); }
        });

        runner.Add("UiPreferenceRouting.BackgroundImage_ValidPngLoadsFrozenBitmapAndClearsCleanly", () =>
        {
            using var vm = CreateMainVm(interfaceDoc, out var dir);
            try
            {
                var bgPath = Path.Combine(dir, "assets", "bg.png");
                Directory.CreateDirectory(Path.GetDirectoryName(bgPath)!);
                var src = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(src));
                using (var fs = File.Create(bgPath))
                    encoder.Save(fs);

                Assert.False(vm.HasBackgroundImage);
                Assert.True(vm.BackgroundImage is null);

                // Quoted path and relative path should both resolve and freeze BitmapImage.
                vm.Settings.BackgroundImagePath = $"\"{bgPath}\"";
                Assert.True(vm.HasBackgroundImage);
                Assert.NotNull(vm.BackgroundImage);
                Assert.True(vm.BackgroundImage!.IsFrozen);
                Assert.Equal(2, vm.BackgroundImage.PixelWidth);

                vm.Settings.BackgroundImagePath = "";
                Assert.False(vm.HasBackgroundImage);
                Assert.True(vm.BackgroundImage is null);

                vm.Settings.BackgroundImagePath = Path.Combine("assets", "bg.png");
                Assert.True(vm.HasBackgroundImage);
                Assert.NotNull(vm.BackgroundImage);

                vm.Settings.BackgroundOpacityPercent = 80;
                Assert.True(Math.Abs(vm.BackgroundOpacity - 0.80) < 0.01);
                vm.Settings.BackgroundBlurRadius = 12;
                Assert.Equal(12.0, vm.BackgroundBlurRadius);
                vm.Settings.BackgroundStretch = "Fill";
                Assert.Equal(Stretch.Fill, vm.BackgroundStretchMode);
            }
            finally { Cleanup(dir); }
        });
    }

    private static MainViewModel CreateMainVm(InterfaceDocument interfaceDoc, out string tempDir)
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-pref-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        return new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs);
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
