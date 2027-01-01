using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Primitives;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tests;
using Haa.Wpf.ViewModels;
using Haa.Wpf.ViewModels.Tools;

var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
if (!Directory.Exists(Path.Combine(repoRoot, "assets")))
    repoRoot = Directory.GetCurrentDirectory();

var interfaceDoc = new InterfaceLoader().Load(Path.Combine(repoRoot, "assets"), "zh_cn");

MainViewModel CreateMainVm(
    out string tempDir,
    out FakeDialogService dialogs,
    out FakeEmulatorEnv env,
    out FakeSession session)
{
    tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    dialogs = new FakeDialogService();
    env = new FakeEmulatorEnv();
    session = new FakeSession();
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

void Cleanup(string dir)
{
    try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
}

var testRunner = new TestRunner();

// ---- Bug #1: In-place option diffing & sub-millisecond option changes ----
testRunner.Add("Defect1.OptionBranchSwitch_ReconcilesInPlaceAndPreservesParentInstance", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var combatTask = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combatTask);
        Assert.True(vm.TaskQueue.IsTaskOptionsPanelVisible);
        Assert.True(vm.TaskQueue.IsCombatTaskSelected);
        Assert.NotNull(vm.TaskQueue.CombatTeamField);
        Assert.Equal("select_team", vm.TaskQueue.CombatTeamField!.OptionName);
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "select_team"));

        var stageField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        var sw = Stopwatch.StartNew();
        stageField.SelectedCase = "活动关卡";
        sw.Stop();

        // Parent ComboBox field MUST stay the exact same instance (never cleared synchronously!)
        var stageFieldAfter = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        Assert.True(ReferenceEquals(stageField, stageFieldAfter), "Parent OptionFieldViewModel must be preserved in-place!");
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "custom_stage_Activity"));
        Assert.True(sw.ElapsedMilliseconds < 50, $"Option switch took too long: {sw.ElapsedMilliseconds} ms");

        // Switch to 进入当前作战 -> removes custom_stage_Activity, inserts use_formation, STILL preserves stageField!
        stageField.SelectedCase = "进入当前作战";
        Assert.True(ReferenceEquals(stageField, vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP")));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "custom_stage_Activity"));
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "use_formation"));

        // Combat & Dungeon remove select_support_fast, deduplicate json_load subtree, expose challenge_goal on AP combat, and hide advanced footer
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "select_support_fast"));
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "challenge_goal"));
        Assert.False(vm.TaskQueue.HasAdvancedOptions);
        vm.TaskQueue.ShowAdvancedOptions = true;
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "json_load"));
        Assert.True(ReferenceEquals(stageField, vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP")));

        // CheckWeeklyMissions still exposes force_open_support when ShowAdvancedOptions is toggled
        var weeklyTask = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "CheckWeeklyMissions.Entry");
        vm.TaskQueue.ShowAdvancedOptions = false;
        vm.TaskQueue.SelectTask(weeklyTask);
        Assert.True(vm.TaskQueue.HasAdvancedOptions);
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "force_open_support"));
        vm.TaskQueue.ShowAdvancedOptions = true;
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "force_open_support"));
    }
    finally { Cleanup(dir); }
});

// ---- Bug #2: Single global ConnectionViewModel, manual protection, non-ADB confirm ----
testRunner.AddAsync("Defect2.GlobalConnectionVm_SharedAcrossAllPanelsAndProtectsManualInput", async () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out var env, out _);
    try
    {
        // TaskQueue & Settings share the single ConnectionViewModel; Toolbox receives the read-only IDeviceConnectionReadModel projection
        Assert.True(ReferenceEquals(vm.Connection, vm.TaskQueue.Connection));
        Assert.True(ReferenceEquals(vm.Connection, vm.Settings.Connection));
        Assert.NotNull(vm.ConnectionReadModel);
        Assert.True(vm.Toolbox.SelectTool(LiveMonitorToolViewModel.BuiltInToolId));
        var liveMonitor = vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId);
        Assert.NotNull(liveMonitor);

        // Editing Address immediately syncs Window Title, IDeviceConnectionReadModel, and LiveMonitorToolViewModel
        vm.Settings.Connection.Address = "127.0.0.1:16384";
        Assert.Contains("127.0.0.1:16384", vm.TitleText);
        Assert.Equal("127.0.0.1:16384", vm.ConnectionReadModel.DisplayAddress);
        Assert.Contains("127.0.0.1:16384", liveMonitor!.CurrentTargetSummary);

        // DetectDevices must NOT overwrite non-empty manual Address
        var ldExe = Path.GetFullPath(@"C:\LD\dnplayer.exe");
        var ldAdb = Path.GetFullPath(@"C:\LD\adb.exe");
        env.Processes.Add(new RunningProcessInfo(100, "dnplayer", ldExe));
        env.Files.Add(ldExe);
        env.Files.Add(ldAdb);
        env.CommandHandler = (_, _) => new CommandResult(0, "List of devices attached\nemulator-5554 device model:LD9\n", "");

        await vm.Connection.DetectDevicesAsync();
        Assert.Equal("127.0.0.1:16384", vm.Connection.Address); // manual address protected!
        Assert.Equal(ldAdb, vm.Connection.AdbPath); // blank AdbPath auto-filled!

        // Selecting a detected device explicitly applies clean address (NOT display name!)
        vm.Connection.SelectedDetectedDevice = vm.Connection.DetectedDevices[0];
        Assert.Equal("emulator-5554", vm.Connection.Address);

        // Browse non-ADB executable triggers confirmation dialog
        dialogs.NextPickFile = @"C:\Tools\notepad.exe";
        dialogs.NextConfirmResult = false;
        vm.Connection.BrowseAdbCommand.Execute(null);
        Assert.Equal(1, dialogs.ConfirmCallCount);
        Assert.Equal(ldAdb, vm.Connection.AdbPath); // rejected by user

        dialogs.NextConfirmResult = true;
        vm.Connection.BrowseAdbCommand.Execute(null);
        Assert.Equal(@"C:\Tools\notepad.exe", vm.Connection.AdbPath); // accepted by user
    }
    finally { Cleanup(dir); }
});

// ---- Bug #4: Link Start preflight fails immediately without hanging ----
testRunner.AddAsync("Defect4.LinkStart_ZeroTasksOrMissingAdb_ReportsErrorAndStaysIdle", async () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        // Uncheck all tasks
        vm.TaskQueue.ClearSelectionCommand.Execute(null);
        Assert.Equal(false, vm.TaskQueue.SelectAllState);

        await vm.TaskQueue.LinkStartOrStopAsync();
        Assert.False(vm.TaskQueue.IsRunning);
        Assert.True(vm.TaskQueue.HasBanner);
        Assert.True(vm.TaskQueue.BannerIsError);
        Assert.True(vm.TaskQueue.VisibleLogs.Any(l => l.Level == LogLevel.Error));

        // Re-check tasks but leave ADB blank -> must also fail preflight cleanly
        vm.TaskQueue.SelectAllCommand.Execute(null);
        Assert.Equal(true, vm.TaskQueue.SelectAllState);
        await vm.TaskQueue.LinkStartOrStopAsync();
        Assert.False(vm.TaskQueue.IsRunning);
        Assert.True(vm.TaskQueue.BannerIsError);
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("Defect4.StopCommand_RemainsExecutableWhileRunningAndCancels", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), $"haa-stop-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var started = new TaskCompletionSource();
        var released = new TaskCompletionSource();
        session.RunTaskHandler = async (_, ct) =>
        {
            started.TrySetResult();
            using var reg = ct.Register(() => released.TrySetResult());
            await released.Task;
            return new MaaTaskRunResult(false, MaaStatus.Cancelled);
        };

        var configStore = new ConfigStore(dir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(dir, "2.0.0");

        using var vm = new MainViewModel(dir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);
        vm.Connection.AdbPath = @"C:\adb.exe";
        vm.Connection.Address = "emulator-5554";
        // Run only 地城作战 so default optional fields + start/stop are both covered
        vm.TaskQueue.ClearSelectionCommand.Execute(null);
        vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Dungeon.Entry").IsEnabled = true;

        var runTask = vm.TaskQueue.LinkStartOrStopAsync();
        var hitStart = await Task.WhenAny(started.Task, Task.Delay(5000));
        Assert.True(ReferenceEquals(hitStart, started.Task), "Task did not start within 5s: " + vm.TaskQueue.BannerMessage);

        Assert.True(vm.TaskQueue.IsRunning);
        Assert.False(vm.TaskQueue.ShowTaskHoverActions);
        Assert.True(vm.TaskQueue.LinkStartOrStopCommand.CanExecute(null), "Stop button MUST remain clickable while running!");

        vm.TaskQueue.LinkStartOrStopCommand.Execute(null);
        var finished = await Task.WhenAny(runTask, Task.Delay(5000));
        Assert.True(ReferenceEquals(finished, runTask), "Stop did not finish within 5s");

        Assert.False(vm.TaskQueue.IsRunning);
        Assert.True(vm.TaskQueue.ShowTaskHoverActions);
        Assert.Equal("Link Start!", vm.TaskQueue.StartButtonText);
    }
    finally { Cleanup(dir); }
});

// ---- Bug #5: Settings navigation, search filter, O(1) log compaction, PostAction, Profiles ----
testRunner.Add("Defect5.SettingsNavSearchAndProfiles_WorkSmoothly", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        string? scrolledTo = null;
        vm.Settings.ScrollToSectionRequested += key => scrolledTo = key;

        vm.Settings.SelectedCategory = vm.Settings.Categories.First(c => c.Key == "Update");
        Assert.Equal("Update", scrolledTo);

        // Live search filters & highlights
        vm.Settings.SearchQuery = "更新";
        Assert.True(vm.Settings.IsUpdateSectionVisible);
        Assert.False(vm.Settings.IsConnectionSectionVisible);
        Assert.True(vm.Settings.Categories.First(c => c.Key == "Update").IsHighlighted);

        // Clear search & reveal advanced sections
        vm.Settings.SearchQuery = "";
        Assert.False(vm.Settings.IsProfilesSectionVisible);
        vm.Settings.ShowAdvancedSettings = true;
        Assert.True(vm.Settings.IsProfilesSectionVisible);
        Assert.True(vm.Settings.IsPerformanceSectionVisible);

        // Create & switch profile
        dialogs.NextPromptText = "小号方案";
        vm.Settings.CreateProfileCommand.Execute(null);
        Assert.Equal(2, vm.Settings.Profiles.Count);
        Assert.Equal("小号方案", vm.Settings.ActiveProfile.Name);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Defect5.LogCompactionAndTaskQueueOperations_AreO1AndConsistent", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        // Default log level hides noisy Info lines and keeps Success/Warning/Error visible
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", "低优先级调试信息"));
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count);

        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别中"));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别中"));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别中"));

        Assert.Equal(1, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(3, vm.TaskQueue.VisibleLogs[0].RepeatCount);
        Assert.Contains("×3", vm.TaskQueue.VisibleLogs[0].FormattedLine);

        // Enabling ShowDetailedLogs immediately reveals hidden Info entries
        vm.Settings.ShowDetailedLogs = true;
        Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count);
        vm.Settings.ShowDetailedLogs = false;
        Assert.Equal(1, vm.TaskQueue.VisibleLogs.Count);

        // Expand all
        vm.TaskQueue.CompactLogs = false;
        Assert.Equal(3, vm.TaskQueue.VisibleLogs.Count);

        // Copy logs
        vm.TaskQueue.CopyLogsCommand.Execute(null);
        Assert.Contains("识别中", dialogs.LastClipboardText);

        // Duplicate, rename, move, delete task
        var origCount = vm.TaskQueue.Tasks.Count;
        var second = vm.TaskQueue.Tasks[1];
        vm.TaskQueue.DuplicateTaskCommand.Execute(second);
        Assert.Equal(origCount + 1, vm.TaskQueue.Tasks.Count);

        dialogs.NextPromptText = "自定义体力";
        vm.TaskQueue.RenameTaskCommand.Execute(vm.TaskQueue.Tasks[2]);
        Assert.Equal("自定义体力", vm.TaskQueue.Tasks[2].Name);

        vm.TaskQueue.DeleteTaskCommand.Execute(vm.TaskQueue.Tasks[2]);
        Assert.Equal(origCount, vm.TaskQueue.Tasks.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Toolbox.ZeroCopyWriteableBitmap_RendersBgr24Directly", () =>
{
    var pixels = new byte[4 * 2 * 3];
    for (int i = 0; i < pixels.Length; i++) pixels[i] = 128;
    var frame = new MaaImageFrame(4, 2, 3, pixels);

    var bmp = LiveMonitorToolViewModel.CreateWriteableBitmap(frame);
    Assert.Equal(4, bmp.PixelWidth);
    Assert.Equal(2, bmp.PixelHeight);
});

testRunner.Add("Copilot.CleanEmptyBuiltInPresetsAndDefaultDraft", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        var copilot = vm.Copilot;
        Assert.Equal(0, copilot.Presets.Count);
        Assert.True(copilot.SelectedPreset is null);
        Assert.Equal(3, copilot.FrontSlots.Count);
        Assert.Equal(2, copilot.SubSlots.Count);
        var builtDoc = copilot.BuildFormationDocumentFromUi();
        Assert.True(builtDoc.Slots.Any(s => s.IsSupport && s.Position == 4), "Backend formation serialization must keep SUPPORT.position.");
        copilot.CopyDiagnosticsCommand.Execute(null);
        Assert.Contains("预设：", dialogs.LastClipboardText);

        Assert.True(vm.Settings.ChannelOptions.Contains("canary"));
        Assert.Equal(3, vm.Settings.ChannelChoices.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Copilot.RenameOnSave_UpdatesFileNameDisplayNameAndTaskRefs", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var supportsDir = Path.Combine(dir, "data", "auto_combat", "supports");
        Directory.CreateDirectory(supportsDir);
        var oldPath = Path.Combine(supportsDir, "my_support.json");
        var initialDoc = Haa.Core.Formation.SupportStrategyDocument.CreateDefault("我的助战");
        File.WriteAllText(oldPath, initialDoc.ToJson(indented: true));

        var combatTask = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combatTask);
        vm.TaskQueue.RefreshCombatPresetChoices();
        vm.TaskQueue.SelectedSupportPresetFile = "supports/my_support.json";

        vm.Copilot.ActiveDomain = Haa.Core.Formation.PresetDomainKind.Support;
        vm.Copilot.Refresh();
        var loaded = vm.Copilot.Presets.First(p => p.RelativePath == "supports/my_support.json");
        vm.Copilot.SelectedPreset = loaded;

        vm.Copilot.SupportName = "杰克frost";
        vm.Copilot.SupportDescription = "无限池";
        vm.Copilot.SavePresetCommand.Execute(null);

        var newPath = Path.Combine(supportsDir, "杰克frost.json");
        Assert.False(File.Exists(oldPath), "Old file my_support.json should be removed after clean rename.");
        Assert.True(File.Exists(newPath), "New file 杰克frost.json should exist.");
        Assert.Equal("supports/杰克frost.json", vm.Copilot.SelectedPreset?.RelativePath);
        Assert.Equal("杰克frost - 无限池", vm.Copilot.SelectedPreset?.DisplayName);
        Assert.Equal("supports/杰克frost.json", combatTask.Model.Options[OptionCompiler.CombatSupportPresetOptionKey].Value);

        var supportChoice = vm.TaskQueue.SupportPresetChoices.FirstOrDefault(c => c.Key == "supports/杰克frost.json");
        Assert.NotNull(supportChoice);
        Assert.Equal("杰克frost - 无限池", supportChoice!.Label);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Dungeon.PlayTimesInlineAutoRanpoilSwitch_BindsToSingleRow", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var dungeon = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Dungeon.Entry");
        vm.TaskQueue.SelectTask(dungeon);
        var playTimes = vm.TaskQueue.ActiveOptionFields.FirstOrDefault(f => f.OptionName == "play_times");
        var dpSwitch = vm.TaskQueue.ActiveOptionFields.FirstOrDefault(f => f.OptionName == "use_DP_potion");
        Assert.NotNull(playTimes);
        Assert.NotNull(dpSwitch);
        Assert.True(playTimes!.HasInlineSwitch);
        Assert.True(ReferenceEquals(playTimes.InlineSwitchField, dpSwitch));
        Assert.False(dpSwitch!.IsVisibleInForm);
        Assert.Equal("自动使用灯油", dpSwitch.Label);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CardLog.UnpinnedDetailedLogsDeferTopTrimmingUntilRepinned", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Settings.ShowDetailedLogs = true;
        vm.Settings.CompactLogs = false;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.TaskQueue.IsLogViewPinnedToBottom = false;

        for (int i = 0; i < 2105; i++)
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", $"详细日志 #{i}"));

        // While user is scrolled up reading logs, RemoveAt(0) is deferred so the viewport stays stationary
        Assert.Equal(2105, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal("详细日志 #0", vm.TaskQueue.VisibleLogs[0].Message);

        // Once user scrolls back to bottom, excess history trims back to 2000 cleanly
        vm.TaskQueue.IsLogViewPinnedToBottom = true;
        Assert.Equal(2000, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal("详细日志 #105", vm.TaskQueue.VisibleLogs[0].Message);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("PostAction.CombinableAndMutuallyExclusiveContract", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var pa = vm.TaskQueue.PostAction;
        Assert.True(pa.IsDoNothing);
        pa.CloseController = true;
        pa.RunProgram = true;
        pa.ExitMode = PostActionExitMode.CloseSoftware;
        Assert.False(pa.IsDoNothing);
        Assert.Contains("关闭模拟器", pa.SummaryText);
        Assert.Contains("关闭软件", pa.SummaryText);

        pa.IsDoNothing = true;
        Assert.False(pa.CloseController);
        Assert.False(pa.RunProgram);
        Assert.Equal(PostActionExitMode.None, pa.ExitMode);
        Assert.Equal("无动作", pa.SummaryText);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CardLog.ThumbnailsAndCapAreTrimmed", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Settings.MaxLogThumbnails = 2;
        var frame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3]);
        for (int i = 0; i < 5; i++)
        {
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", $"步骤 {i}", Thumbnail: frame));
        }
        Assert.Equal(5, vm.TaskQueue.VisibleLogs.Count);
        var activeThumbs = vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail);
        Assert.Equal(2, activeThumbs);
        Assert.False(vm.TaskQueue.VisibleLogs[0].HasThumbnail);
        Assert.True(vm.TaskQueue.VisibleLogs[4].HasThumbnail);
        Assert.NotNull(vm.TaskQueue.VisibleLogs[4].GetFullPreviewBitmap());

        // High-res cached frame preserves native 1280x720 preview while card thumbnail stays lightweight 320px
        var hdFrame = new MaaImageFrame(1280, 720, 3, new byte[1280 * 720 * 3]);
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "高清预览步骤", Thumbnail: hdFrame));
        var hdLog = vm.TaskQueue.VisibleLogs[^1];
        Assert.Equal(320, hdLog.Thumbnail!.PixelWidth);
        var fullPreview = hdLog.GetFullPreviewBitmap();
        Assert.NotNull(fullPreview);
        Assert.Equal(1280, fullPreview!.PixelWidth);
        Assert.Equal(720, fullPreview.PixelHeight);

        // Toggling CompactLogs & UseCardLogStyle + ClearLogsCommand must remain consistent & empty cleanly
        vm.TaskQueue.UseCardLogStyle = false;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.UseCardLogStyle = true;
        vm.TaskQueue.CompactLogs = true;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("Toolbox.LiveMonitor_ClampsFpsAndStreamsFramesCleanly", async () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out var session);
    session.NextFrame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3]);
    try
    {
        vm.SelectedTabIndex = 2;
        Assert.True(vm.Toolbox.SelectTool(LiveMonitorToolViewModel.BuiltInToolId));
        var monitor = vm.Toolbox.TryGetTool<LiveMonitorToolViewModel>(LiveMonitorToolViewModel.BuiltInToolId);
        Assert.NotNull(monitor);

        monitor!.MonitorFpsText = "0";
        monitor.CommitMonitorFpsText();
        Assert.Equal(1, monitor.MonitorFps);

        monitor.MonitorFpsText = "120";
        monitor.CommitMonitorFpsText();
        Assert.Equal(30, monitor.MonitorFps);

        monitor.MonitorFps = 20;
        Assert.Equal(20, monitor.MonitorFps);
        Assert.Equal("20", monitor.MonitorFpsText);

        vm.Connection.AdbPath = @"C:\adb.exe";
        vm.Connection.Address = "127.0.0.1:5555";
        monitor.StartMonitoring();
        Assert.True(monitor.IsMonitoring);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (monitor.CapturedImage is null && sw.ElapsedMilliseconds < 2000)
            await Task.Delay(25);
        Assert.NotNull(monitor.CapturedImage, monitor.CaptureStatus);

        monitor.StopMonitoring();
        Assert.False(monitor.IsMonitoring);
        Assert.Equal("开始监测", monitor.MonitorButtonText);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("OptionField.SelectiveHelpBadgesAndNoDuplicateLabels", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var combat = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combat);
        var chooseStage = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        Assert.Equal("", chooseStage.HelpBadgeText);

        // Selecting 进入当前作战 opens single-checkbox use_formation without duplicate group header
        chooseStage.SelectedCase = "进入当前作战";
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (vm.TaskQueue.ActiveOptionFields.All(f => f.OptionName != "use_formation") && DateTime.UtcNow < deadline)
            System.Threading.Thread.Sleep(10);

        var useFormation = vm.TaskQueue.ActiveOptionFields.FirstOrDefault(f => f.OptionName == "use_formation");
        Assert.NotNull(useFormation);
        Assert.False(useFormation!.ShowCheckboxHeader);

        // challenge_goal option has concise stamina-potion priority help badge and nested numeric input collapses duplicate sub-label
        var challengeGoal = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal");
        Assert.Contains("微-半-全", challengeGoal.HelpBadgeText);

        var goalApValue = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_ap_value");
        Assert.False(goalApValue.InputItems[0].ShowLabel);
        Assert.False(string.IsNullOrWhiteSpace(goalApValue.HelpBadgeText));
    }
    finally { Cleanup(dir); }
});

testRunner.Add("HelpBadge.BuildsTooltipContentDirectly", () =>
{
    Exception? staEx = null;
    var t = new Thread(() =>
    {
        try
        {
            if (System.Windows.Application.Current is null)
                _ = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            var appRes = System.Windows.Application.Current!.Resources;
            if (!appRes.Contains("HaaFontCaption"))
                appRes["HaaFontCaption"] = 12.0;

            var badge = new Haa.Wpf.Views.Controls.HelpBadge { HelpText = "测试问号提示文本" };
            Assert.True(badge.HasHelpText);
            Assert.True(badge.TriggerButton.Focusable);
            Assert.True(badge.TriggerButton.MinWidth >= 24.0);
            Assert.True(badge.TriggerButton.MinHeight >= 24.0);
            Assert.Equal("测试问号提示文本", badge.PopupText);

            badge.IsPopupOpen = true;
            Assert.True(badge.IsPopupOpen);
            badge.DismissPopup();
            Assert.False(badge.IsPopupOpen);
        }
        catch (Exception ex) { staEx = ex; }
    });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    t.Join();
    if (staEx is not null)
        throw new Exception("STA check failed", staEx);
});

testRunner.Add("Formation.VisualBuilderSaveAndCombatPresetSync", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        // Configure numeric search level (1..12) + simple AND rows + custom regex filter mode
        vm.Copilot.SearchLevelCount = 12;
        vm.Copilot.UseCustomFilterExpression = false;
        vm.Copilot.RuleRows.Clear();

        vm.Copilot.AddRuleRow();
        var r0 = vm.Copilot.RuleRows[0];
        r0.Field = "HP";
        r0.Op = "gte";
        r0.Value = "8000";

        vm.Copilot.AddRuleRow();
        var r1 = vm.Copilot.RuleRows[1];
        r1.Field = "ATK";
        r1.Op = "gte";
        r1.Value = "7000";

        vm.Copilot.TieBreakerMode = "expression";
        vm.Copilot.SortExpression = "0.4 * HP + 0.6 * ATK + 50 * ARLV";
        vm.Copilot.NoMatchFallbackMode = "best_score";

        Assert.Equal(12, vm.Copilot.SearchLevelCount);
        Assert.Equal("expression", vm.Copilot.TieBreakerMode);
        Assert.Equal("best_score", vm.Copilot.NoMatchFallbackMode);
        Assert.True(vm.Copilot.IsFormulaValid);
        Assert.Contains("信息1", vm.Copilot.InfoViewHint);
        Assert.Contains("信息2", vm.Copilot.InfoViewHint);

        // Custom regex filter mode validation (including Python underscore aliases)
        vm.Copilot.UseCustomFilterExpression = true;
        vm.Copilot.FilterExpression = "CHAR ~= \"[bad";
        Assert.False(vm.Copilot.IsFilterExpressionValid);
        vm.Copilot.FilterExpression = "S.A.Lv >= 20";
        Assert.False(vm.Copilot.IsFilterExpressionValid);
        vm.Copilot.FilterExpression = "AR_Lv >= 50 && SA_Lv >= 20 && S_A_Lv >= 20 && is_friend == 1";
        Assert.True(vm.Copilot.IsFilterExpressionValid);
        vm.Copilot.FilterExpression = "(ATK >= 8000 && !(HP < 7000)) || LV >= 60";
        Assert.True(vm.Copilot.IsFilterExpressionValid);
        vm.Copilot.UseCustomFilterExpression = false;

        // Unified formula semantics (Module 3.2): underscore alias AR_Lv is valid; dotted/unknown/1-arg min are invalid
        vm.Copilot.SortExpression = "ATK + AR_Lv * 10";
        Assert.True(vm.Copilot.IsFormulaValid);
        vm.Copilot.SortExpression = "S.A.Lv + 10";
        Assert.False(vm.Copilot.IsFormulaValid);
        vm.Copilot.SortExpression = "ATK + Unknown_Var * 10";
        Assert.False(vm.Copilot.IsFormulaValid);
        vm.Copilot.SortExpression = "min(ATK)";
        Assert.False(vm.Copilot.IsFormulaValid);
        vm.Copilot.SortExpression = "0.4 * HP + 0.6 * ATK";
        Assert.True(vm.Copilot.IsFormulaValid);

        // Add AR_Lv row -> InfoViewHint switches to Info1 / Info2
        vm.Copilot.AddRuleRow();
        var r3 = vm.Copilot.RuleRows[^1];
        r3.Field = "AR_Lv";
        r3.Op = "gte";
        r3.Value = "20";
        Assert.Contains("信息1", vm.Copilot.InfoViewHint);
        Assert.Contains("信息2", vm.Copilot.InfoViewHint);

        // Fight script strict validation rejects malformed code and accepts template
        vm.Copilot.FightScriptText = "{ invalid json";
        Assert.False(vm.Copilot.IsFightScriptValid);
        vm.Copilot.FillFightTemplateCommand.Execute(null);
        Assert.True(vm.Copilot.IsFightScriptValid);

        // Save all 3 independent domains into formations/ supports/ combats/ and verify TaskQueue lists & compiles them independently
        vm.Copilot.ActiveDomain = Haa.Core.Formation.PresetDomainKind.Formation;
        dialogs.NextPromptText = "masakado_farm";
        vm.Copilot.SaveAsPresetCommand.Execute(null);
        Assert.True(File.Exists(Path.Combine(dir, "data", "auto_combat", "formations", "masakado_farm.json")));
        Assert.True(vm.TaskQueue.FormationPresetChoices.Any(c => c.Key == "formations/masakado_farm.json"));

        vm.Copilot.ActiveDomain = Haa.Core.Formation.PresetDomainKind.Support;
        dialogs.NextPromptText = "masakado_support";
        vm.Copilot.SaveAsPresetCommand.Execute(null);
        Assert.True(File.Exists(Path.Combine(dir, "data", "auto_combat", "supports", "masakado_support.json")));
        Assert.True(vm.TaskQueue.SupportPresetChoices.Any(c => c.Key == "supports/masakado_support.json"));

        vm.Copilot.ActiveDomain = Haa.Core.Formation.PresetDomainKind.Combat;
        dialogs.NextPromptText = "masakado_combat";
        vm.Copilot.SaveAsPresetCommand.Execute(null);
        Assert.True(File.Exists(Path.Combine(dir, "data", "auto_combat", "combats", "masakado_combat.json")));
        Assert.True(vm.TaskQueue.CombatScriptChoices.Any(c => c.Key == "combats/masakado_combat.json"));

        // Strict import validation rejects cross-domain payload without mutating current config
        var prevSupportName = vm.Copilot.SupportName;
        var invalidImported = vm.Copilot.TryImportFromText(
            Haa.Core.Formation.PresetDomainKind.Support,
            File.ReadAllText(Path.Combine(dir, "data", "auto_combat", "formations", "masakado_farm.json")),
            out var importErr);
        Assert.False(invalidImported);
        Assert.Contains("类型不匹配", importErr);
        Assert.Equal(prevSupportName, vm.Copilot.SupportName);

        var combat = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combat);
        Assert.True(vm.TaskQueue.IsCombatTaskSelected);
        Assert.False(vm.TaskQueue.IsCustomFormationEnabled);
        Assert.False(vm.TaskQueue.IsCustomSupportEnabled);
        Assert.False(vm.TaskQueue.IsCustomCombatScriptEnabled);

        vm.TaskQueue.IsCustomFormationEnabled = true;
        vm.TaskQueue.SelectedFormationPresetFile = "formations/masakado_farm.json";
        vm.TaskQueue.IsCustomSupportEnabled = true;
        vm.TaskQueue.SelectedSupportPresetFile = "supports/masakado_support.json";
        vm.TaskQueue.IsCustomCombatScriptEnabled = true;
        vm.TaskQueue.SelectedCombatScript = "combats/masakado_combat.json";

        var compiledAll3 = OptionCompiler.CompileTaskOverride(interfaceDoc, "Combat.Entry", combat.Model.Options);
        Assert.Equal("formations/masakado_farm.json", compiledAll3.PipelineOverride["Global.AutoCombat.Formation"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
        Assert.Equal("supports/masakado_support.json", compiledAll3.PipelineOverride["Global.AutoCombat.SelectSupport"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
        Assert.Equal("combats/masakado_combat.json", compiledAll3.PipelineOverride["Global.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());

        // Unchecking custom formation hides/disables Formation override while keeping Support & Combat intact
        vm.TaskQueue.IsCustomFormationEnabled = false;
        var compiledNoFormation = OptionCompiler.CompileTaskOverride(interfaceDoc, "Combat.Entry", combat.Model.Options);
        Assert.True(compiledNoFormation.PipelineOverride["Global.AutoCombat.Formation"] is null);
        Assert.Equal("supports/masakado_support.json", compiledNoFormation.PipelineOverride["Global.AutoCombat.SelectSupport"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
        Assert.Equal("combats/masakado_combat.json", compiledNoFormation.PipelineOverride["Global.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());

        // Unchecking support & combat script disables overrides (reverting to highest ATK / official auto combat) while preserving saved selection
        vm.TaskQueue.IsCustomSupportEnabled = false;
        vm.TaskQueue.IsCustomCombatScriptEnabled = false;
        var compiledAllDisabled = OptionCompiler.CompileTaskOverride(interfaceDoc, "Combat.Entry", combat.Model.Options);
        Assert.True(compiledAllDisabled.PipelineOverride["Global.AutoCombat.Formation"] is null);
        Assert.True(compiledAllDisabled.PipelineOverride["Global.AutoCombat.SelectSupport"] is null);
        Assert.True(compiledAllDisabled.PipelineOverride["Global.AutoCombat"] is null);
        Assert.Equal("supports/masakado_support.json", vm.TaskQueue.SelectedSupportPresetFile);
        Assert.Equal("combats/masakado_combat.json", vm.TaskQueue.SelectedCombatScript);

        // SwipesPerTab (0..10) maps cleanly to MaxPagesPerTab (1..11)
        vm.Copilot.SwipesPerTab = 0;
        Assert.Equal(1, vm.Copilot.MaxPagesPerTab);
        vm.Copilot.SwipesPerTab = 4;
        Assert.Equal(5, vm.Copilot.MaxPagesPerTab);

        // Clearing support & combat removes dedicated keys and emits zero preset/script overrides
        vm.TaskQueue.SelectedFormationPresetFile = "";
        vm.TaskQueue.SelectedSupportPresetFile = "";
        vm.TaskQueue.SelectedCombatScript = "";
        Assert.False(combat.Model.Options.ContainsKey(OptionCompiler.CombatFormationPresetOptionKey));
        Assert.False(combat.Model.Options.ContainsKey(OptionCompiler.CombatSupportPresetOptionKey));
        Assert.False(combat.Model.Options.ContainsKey(OptionCompiler.CombatScriptOptionKey));
        Assert.False(combat.Model.Options.ContainsKey("json_load"));
        var compiledCleared = OptionCompiler.CompileTaskOverride(interfaceDoc, "Combat.Entry", combat.Model.Options);
        Assert.True(compiledCleared.PipelineOverride["Global.AutoCombat.SelectSupport"] is null);
        Assert.True(compiledCleared.PipelineOverride["Global.AutoCombat.Formation"] is null);
        Assert.True(compiledCleared.PipelineOverride["Global.AutoCombat"] is null);
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("CompletionNotification.SendsToastInsteadOfSuccessBanner", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), $"haa-toast-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(dir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(dir, "2.0.0");

        using var vm = new MainViewModel(dir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);
        vm.Connection.Address = "emulator-5554";
        var adbFile = Path.Combine(dir, "adb.exe");
        File.WriteAllText(adbFile, "stub");
        vm.Connection.AdbPath = adbFile;
        foreach (var t in vm.TaskQueue.Tasks)
            t.IsEnabled = t.Model.Entry == "Startup.Entry";

        await vm.TaskQueue.LinkStartOrStopAsync();

        Assert.False(vm.TaskQueue.HasBanner);
        Assert.True(dialogs.Toasts.Count >= 1);
        Assert.False(dialogs.Toasts[^1].IsError);
        Assert.Equal(0.0, dialogs.Toasts[^1].DurationSeconds ?? -1.0);
        Assert.Contains("完成", dialogs.Toasts[^1].Message);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CardPicker.RowVirtualizedFilterIsSubMillisecond", () =>
{
    var catalog = Haa.Core.Formation.FormationCatalog.Load(repoRoot);
    var items = catalog.Characters
        .Where(c => !string.IsNullOrEmpty(c.IconPath))
        .Select(c => new Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem(_ => { })
        {
            Title = c.DisplayTitle,
            Subtitle = c.Subtitle,
            SearchBlob = c.SearchBlob,
            IconPath = c.IconPath,
            Rarity = c.Rarity,
            IsLowStar = c.IsLowStar,
            CategoryKey = c.Element,
            Payload = c,
        })
        .ToList();

    Assert.True(items.Count >= 900, $"Expected >=900 character tiles, got {items.Count}");

    // Warm up JIT
    _ = Haa.Wpf.Views.Controls.CardPickerDialog.FilterAndChunk(items, true, "all_items", false, -1, ["m"], out _);

    var sw = Stopwatch.StartNew();
    for (int i = 0; i < 20; i++)
    {
        var rows = Haa.Wpf.Views.Controls.CardPickerDialog.FilterAndChunk(items, true, "all_items", false, -1, ["masakado"], out var cnt);
        Assert.True(cnt >= 2 && rows.Count >= 1);
    }
    sw.Stop();
    var avgMs = sw.Elapsed.TotalMilliseconds / 20.0;
    Assert.True(avgMs < 5.0, $"Expected < 5ms per filter pass on {items.Count} cards, got {avgMs:F2} ms");
});

testRunner.Add("Stage13.CopilotCollapsibleDefaultsAndSettingsScheduleAndEmulators", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        // New preset defaults: SearchLevel="preferred" (count=2), SwipesPerTab=4 (MaxPagesPerTab=5), Team expanded, Support/Advanced collapsed
        vm.Copilot.NewPresetCommand.Execute(null);
        Assert.Equal("preferred", vm.Copilot.SearchLevel);
        Assert.Equal(2, vm.Copilot.SearchLevelCount);
        Assert.Equal(4, vm.Copilot.SwipesPerTab);
        Assert.Equal(5, vm.Copilot.MaxPagesPerTab);
        Assert.True(vm.Copilot.IsTeamSectionExpanded);
        Assert.False(vm.Copilot.IsSupportRuleExpanded);
        Assert.False(vm.Copilot.IsAdvancedSectionExpanded);

        // Round-trip preservation of custom search_level, search_elements, friend_mode, sort.weights, and sort.descending
        var weightedCustomJson = """
        {
          "meta": { "name": "加权世界队", "schema_version": 2 },
          "team": {
            "SUPPORT": {
              "position": 4,
              "rule": {
                "search_level": "custom",
                "search_elements": ["dark", "world"],
                "max_pages_per_tab": 5,
                "friend_mode": "only_friend",
                "filters": [{ "indent": 0, "or": false, "not": false, "field": "character", "op": "eq", "value": "masakado", "variant_id": 2 }],
                "sort": { "mode": "weighted", "weights": { "AR_Lv": 100, "ATK": 0.5 }, "descending": false },
                "fallback": "fail"
              }
            }
          }
        }
        """;
        vm.Copilot.LoadDocument(Haa.Core.Formation.TeamPresetDocument.FromJson(weightedCustomJson), "weighted_world.json");
        vm.Copilot.PresetName = "加权世界队_已编辑";
        var rebuilt = vm.Copilot.BuildDocumentFromUi();
        Assert.Equal("custom", rebuilt.SupportRule.SearchLevel);
        Assert.False(rebuilt.SupportRule.IsNumericSearchLevel);
        Assert.True(rebuilt.SupportRule.SearchElements.SequenceEqual(["dark", "world"]));
        Assert.Equal("only_friend", rebuilt.SupportRule.FriendMode);
        Assert.Equal("weighted", rebuilt.SupportRule.SortMode);
        Assert.False(rebuilt.SupportRule.SortDescending);
        Assert.Equal(100.0, rebuilt.SupportRule.SortWeights["AR_Lv"]);
        Assert.Equal(0.5, rebuilt.SupportRule.SortWeights["ATK"]);
        Assert.Contains("信息1", vm.Copilot.InfoViewHint);
        Assert.Contains("信息2", vm.Copilot.InfoViewHint);

        // Settings schedule has 8 slots + expanded emulator presets + touch modes + inference backends
        Assert.Equal(8, vm.Settings.ScheduleSlots.Count);
        Assert.True(vm.Connection.PresetOptions.Count >= 8);
        Assert.True(vm.Connection.TouchModeOptions.Count >= 5);
        Assert.True(vm.Settings.InferenceBackendChoices.Count >= 4);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Stage14.CustomAccentTraySignalAndAnnouncementDismissal", () =>
{
    var appliedAccents = new List<string>();
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
    File.WriteAllText(Path.Combine(tempDir, "assets", "announcement.md"), "### v2.0.0 更新 (NEW)\n- 测试公告内容\n");
    try
    {
        var dialogs = new FakeDialogService { NextAnnouncementDoNotShowAgain = true };
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs, applyAccentColor: a => appliedAccents.Add(a));

        // 1. Custom accent color normalizes hex and notifies theme handler
        vm.Settings.SelectAccentPresetCommand.Execute("#2563EB");
        Assert.Equal("#2563EB", vm.Settings.AccentColor);
        Assert.True(appliedAccents.Contains("#2563EB"));

        // 2. Tray preference change raises TrayPreferencesChanged immediately
        int traySignals = 0;
        vm.TrayPreferencesChanged += () => traySignals++;
        vm.Settings.ShowTrayIcon = true;
        vm.Settings.MinimizeToTray = true;
        Assert.True(vm.ShowTrayIcon && vm.MinimizeToTray && traySignals >= 2);

        // 3. Announcement shows once when new, then stays dismissed until announcement/version updates
        vm.ShowAnnouncementIfNeeded();
        Assert.Equal(1, dialogs.AnnouncementShowCount);
        vm.ShowAnnouncementIfNeeded();
        Assert.Equal(1, dialogs.AnnouncementShowCount);

        // Updating announcement.md triggers showing again
        File.WriteAllText(Path.Combine(tempDir, "assets", "announcement.md"), "### v2.0.1 更新 (NEW)\n- 新内容\n");
        vm.ShowAnnouncementIfNeeded();
        Assert.Equal(2, dialogs.AnnouncementShowCount);
    }
    finally { Cleanup(tempDir); }
});

static MaaImageFrame CreateModule12PatternFrame(int width, int height, byte rSeed, byte gSeed, byte bSeed)
{
    var raw = new byte[width * height * 3];
    var denomW = Math.Max(1, width);
    var denomH = Math.Max(1, height);
    var denomSum = Math.Max(1, width + height);
    for (int y = 0; y < height; y++)
    {
        var row = y * width * 3;
        var gy = (byte)((gSeed + (y * 128 / denomH)) & 0xFF);
        for (int x = 0; x < width; x++)
        {
            var idx = row + x * 3;
            raw[idx] = (byte)((bSeed + (x * 128 / denomW)) & 0xFF);
            raw[idx + 1] = gy;
            raw[idx + 2] = (byte)((rSeed + ((x + y) * 64 / denomSum)) & 0xFF);
        }
    }
    return new MaaImageFrame(width, height, 3, raw);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static (WeakReference<MaaImageFrame> SuccessRef, WeakReference<MaaImageFrame> InfoRef, WeakReference<MaaImageFrame> DebugRef, int DebugCacheDelta)
    AppendTransientFramesForGcTest(TaskQueueViewModel queue)
{
    var successFrame = CreateModule12PatternFrame(1920, 1080, 40, 120, 200);
    var infoFrame = CreateModule12PatternFrame(1920, 1080, 90, 60, 180);
    var debugFrame = CreateModule12PatternFrame(1920, 1080, 15, 220, 75);

    queue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "GC验证-成功步骤", Thumbnail: successFrame));
    queue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", "GC验证-详细步骤", Thumbnail: infoFrame));

    var cacheBeforeDebug = queue.PreviewCacheCount;
    queue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Debug, "HAA", "GC验证-隐藏Debug步骤", Thumbnail: debugFrame));
    var debugCacheDelta = queue.PreviewCacheCount - cacheBeforeDebug;

    return (
        new WeakReference<MaaImageFrame>(successFrame),
        new WeakReference<MaaImageFrame>(infoFrame),
        new WeakReference<MaaImageFrame>(debugFrame),
        debugCacheDelta);
}

testRunner.Add("Module12.RawLogsHoldZeroMaaImageFrameReferences_ProvenByTypeAndWeakRefGC", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Settings.MaxLogThumbnails = 10;
        vm.TaskQueue.ClearLogsCommand.Execute(null);

        var (successRef, infoRef, debugRef, debugCacheDelta) = AppendTransientFramesForGcTest(vm.TaskQueue);

        // 1. Hidden LogLevel.Debug must add 0 entries to preview cache and 0 entries to _rawLogs / VisibleLogs
        Assert.Equal(0, debugCacheDelta, $"Hidden Debug entry must not enter preview cache, delta={debugCacheDelta}");
        Assert.Equal(2, vm.TaskQueue.PreviewCacheCount);

        // 2. Reflection type inspection on _rawLogs: element type MUST NOT hold MaaImageFrame / byte[] / BitmapSource, MUST hold PreviewId
        var rawLogsField = typeof(TaskQueueViewModel).GetField("_rawLogs", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(rawLogsField);
        var rawLogsObj = rawLogsField!.GetValue(vm.TaskQueue);
        Assert.NotNull(rawLogsObj);
        var listType = rawLogsObj!.GetType();
        Assert.True(listType.IsGenericType && listType.GetGenericTypeDefinition() == typeof(List<>));

        var elemType = listType.GetGenericArguments()[0];
        Assert.True(elemType != typeof(HaaLogEntry), "_rawLogs must not store HaaLogEntry directly.");
        var elemFields = elemType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var elemProps = elemType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var forbiddenRawFields = elemFields.Count(f =>
            f.FieldType == typeof(MaaImageFrame) ||
            f.FieldType == typeof(byte[]) ||
            typeof(System.Windows.Media.Imaging.BitmapSource).IsAssignableFrom(f.FieldType));
        var forbiddenRawProps = elemProps.Count(p =>
            p.PropertyType == typeof(MaaImageFrame) ||
            p.PropertyType == typeof(byte[]) ||
            typeof(System.Windows.Media.Imaging.BitmapSource).IsAssignableFrom(p.PropertyType));
        Assert.Equal(0, forbiddenRawFields, $"_rawLogs element type must have 0 image/byte[] fields, found {forbiddenRawFields}");
        Assert.Equal(0, forbiddenRawProps, $"_rawLogs element type must have 0 image/byte[] properties, found {forbiddenRawProps}");
        var previewIdProp = elemType.GetProperty("PreviewId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(previewIdProp);
        Assert.Equal(typeof(long?), previewIdProp!.PropertyType);

        // Runtime scan of all _rawLogs items: 2 entries (Success + Info), 0 Debug, 0 MaaImageFrame
        var rawEnumerable = (System.Collections.IEnumerable)rawLogsObj;
        int rawCount = 0;
        int rawDebugCount = 0;
        foreach (var item in rawEnumerable)
        {
            rawCount++;
            Assert.False(item is MaaImageFrame);
            var lvl = (LogLevel)elemType.GetProperty("Level")!.GetValue(item)!;
            if (lvl == LogLevel.Debug) rawDebugCount++;
        }
        Assert.Equal(2, rawCount);
        Assert.Equal(0, rawDebugCount);

        // LogItemViewModel also holds 0 MaaImageFrame and 0 byte[] fields (reads JPEG from cache by PreviewId)
        var logItemFields = typeof(LogItemViewModel).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.Equal(0, logItemFields.Count(f => f.FieldType == typeof(MaaImageFrame) || f.FieldType == typeof(byte[])));

        // 3. WeakReference GC proof: all 3 original MaaImageFrame objects are completely unreferenced and collected
        for (int gcPass = 0; gcPass < 3; gcPass++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        int aliveCount =
            (successRef.TryGetTarget(out _) ? 1 : 0) +
            (infoRef.TryGetTarget(out _) ? 1 : 0) +
            (debugRef.TryGetTarget(out _) ? 1 : 0);
        Assert.Equal(0, aliveCount, $"Expected 0 live MaaImageFrame references after GC, found {aliveCount}");

        Console.WriteLine($"    [Metric 1.2/WPF-GC] rawElement={elemType.Name} rawCount={rawCount} forbiddenFields={forbiddenRawFields} weakRefsAlive={aliveCount}/3 debugCacheDelta={debugCacheDelta}");
    }
    finally { Cleanup(dir); }
});

static string HashModule12BitmapPixels(System.Windows.Media.Imaging.BitmapSource bmp)
{
    var stride = (bmp.PixelWidth * bmp.Format.BitsPerPixel + 7) / 8;
    var buf = new byte[stride * bmp.PixelHeight];
    bmp.CopyPixels(buf, stride, 0);
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buf));
}

static void AssertValidJpegSoiEoi(byte[] jpeg, string label)
{
    Assert.True(
        jpeg.Length > 4 && jpeg[0] == 0xFF && jpeg[1] == 0xD8 && jpeg[^2] == 0xFF && jpeg[^1] == 0xD9,
        $"Expected valid JPEG SOI (FF D8) and EOI (FF D9) for {label}, len={jpeg.Length}");
}

testRunner.Add("Module12.PreviewCacheCapAndTogglePreservesThumbnailAnd1280pxJpeg", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        // Part A1: Default MaxLogThumbnails = 40 cap + ClearLogs clears cache completely
        Assert.Equal(40, vm.Settings.MaxLogThumbnails);
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        for (int i = 0; i < 45; i++)
        {
            var smallFrame = CreateModule12PatternFrame(64, 36, (byte)(i * 5), (byte)(i * 7), (byte)(200 - i * 3));
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", $"默认上限步骤 #{i}", Thumbnail: smallFrame));
        }
        Assert.Equal(40, vm.TaskQueue.PreviewCacheCount, $"Default cap (40) exceeded: {vm.TaskQueue.PreviewCacheCount}");
        Assert.Equal(40, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);

        // Part A2: Strict MaxLogThumbnails = 3 -> 2 -> 0 eviction
        vm.Settings.MaxLogThumbnails = 3;
        for (int i = 0; i < 7; i++)
        {
            var f = CreateModule12PatternFrame(1920, 1080, (byte)(i * 30), (byte)(i * 20), (byte)(255 - i * 25));
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", $"缓存上限步骤 #{i}", Thumbnail: f));
        }

        Assert.Equal(7, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(3, vm.TaskQueue.PreviewCacheCount, $"Cache count must stay <= MaxLogThumbnails (3), got {vm.TaskQueue.PreviewCacheCount}");
        Assert.Equal(3, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        for (int i = 0; i < 4; i++)
        {
            Assert.False(vm.TaskQueue.VisibleLogs[i].HasThumbnail);
            Assert.True(vm.TaskQueue.VisibleLogs[i].PreviewId is null);
            Assert.True(vm.TaskQueue.VisibleLogs[i].GetCompressedPreviewJpeg() is null);
            Assert.True(vm.TaskQueue.VisibleLogs[i].GetFullPreviewBitmap() is null);
        }
        for (int i = 4; i < 7; i++)
        {
            Assert.True(vm.TaskQueue.VisibleLogs[i].HasThumbnail);
            Assert.NotNull(vm.TaskQueue.VisibleLogs[i].PreviewId);
            AssertValidJpegSoiEoi(vm.TaskQueue.VisibleLogs[i].GetCompressedPreviewJpeg()!, $"cap-item-{i}");
        }

        // Lowering MaxLogThumbnails trims cache immediately
        vm.Settings.MaxLogThumbnails = 2;
        Assert.Equal(2, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));

        // MaxLogThumbnails = 0 keeps cache strictly at 0
        vm.Settings.MaxLogThumbnails = 0;
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "零上限步骤", Thumbnail: CreateModule12PatternFrame(640, 360, 1, 2, 3)));
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));

        // Part B: Toggling merged (CompactLogs) and detailed (ShowDetailedLogs) preserves exact thumbnail & 1280px compressed JPEG
        vm.Settings.MaxLogThumbnails = 10;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        vm.TaskQueue.CompactLogs = true;
        vm.TaskQueue.ShowDetailedLogs = false;

        var raw1080pBytes = 1920 * 1080 * 3;
        var raw720pBytes = 1280 * 720 * 3;
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "战斗步骤 1080p", Thumbnail: CreateModule12PatternFrame(1920, 1080, 10, 80, 160)));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "战斗步骤 720p", Thumbnail: CreateModule12PatternFrame(1280, 720, 35, 110, 210)));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "重复识别", Thumbnail: CreateModule12PatternFrame(1920, 1080, 50, 140, 90)));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "重复识别", Thumbnail: CreateModule12PatternFrame(2560, 1440, 190, 60, 40)));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", "详细竖屏步骤", Thumbnail: CreateModule12PatternFrame(1080, 1920, 70, 200, 130)));

        Assert.Equal(5, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(3, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(2, vm.TaskQueue.VisibleLogs[2].RepeatCount);

        var before1080 = vm.TaskQueue.VisibleLogs[0];
        var before720 = vm.TaskQueue.VisibleLogs[1];
        var beforeRep = vm.TaskQueue.VisibleLogs[2];

        var before1080Pid = before1080.PreviewId;
        var before1080Thumb = before1080.Thumbnail!;
        var before1080ThumbHash = HashModule12BitmapPixels(before1080Thumb);
        var before1080Jpeg = before1080.GetCompressedPreviewJpeg()!;
        var before1080Full = before1080.GetFullPreviewBitmap()!;
        var before1080FullHash = HashModule12BitmapPixels(before1080Full);

        var before720Pid = before720.PreviewId;
        var before720Thumb = before720.Thumbnail!;
        var before720ThumbHash = HashModule12BitmapPixels(before720Thumb);
        var before720Jpeg = before720.GetCompressedPreviewJpeg()!;
        var before720Full = before720.GetFullPreviewBitmap()!;
        var before720FullHash = HashModule12BitmapPixels(before720Full);

        var beforeRepPid = beforeRep.PreviewId;
        var beforeRepThumb = beforeRep.Thumbnail!;
        var beforeRepThumbHash = HashModule12BitmapPixels(beforeRepThumb);
        var beforeRepJpeg = beforeRep.GetCompressedPreviewJpeg()!;
        var beforeRepFull = beforeRep.GetFullPreviewBitmap()!;
        var beforeRepFullHash = HashModule12BitmapPixels(beforeRepFull);

        // Verify frozen thumbnails (<= 320px), valid JPEG SOI/EOI (FF D8 ... FF D9), compressed size << raw BGR, decoded WxH <= 1280px
        Assert.True(before1080Thumb.IsFrozen && before1080Full.IsFrozen);
        AssertValidJpegSoiEoi(before1080Jpeg, "1080p");
        Assert.True(before1080Jpeg.Length < raw1080pBytes / 10, $"Compressed 1080p JPEG ({before1080Jpeg.Length}B) should be << raw BGR ({raw1080pBytes}B)");
        Assert.Equal(320, before1080Thumb.PixelWidth);
        Assert.Equal(180, before1080Thumb.PixelHeight);
        Assert.Equal(1280, before1080Full.PixelWidth);
        Assert.Equal(720, before1080Full.PixelHeight);

        Assert.True(before720Thumb.IsFrozen && before720Full.IsFrozen);
        AssertValidJpegSoiEoi(before720Jpeg, "720p");
        Assert.True(before720Jpeg.Length < raw720pBytes / 5, $"Compressed 720p JPEG ({before720Jpeg.Length}B) should be << raw BGR ({raw720pBytes}B)");
        Assert.Equal(320, before720Thumb.PixelWidth);
        Assert.Equal(180, before720Thumb.PixelHeight);
        Assert.Equal(1280, before720Full.PixelWidth);
        Assert.Equal(720, before720Full.PixelHeight);

        Assert.True(beforeRepThumb.IsFrozen && beforeRepFull.IsFrozen);
        AssertValidJpegSoiEoi(beforeRepJpeg, "merged-1440p");
        Assert.Equal(320, beforeRepThumb.PixelWidth);
        Assert.Equal(180, beforeRepThumb.PixelHeight);
        Assert.Equal(1280, beforeRepFull.PixelWidth);
        Assert.Equal(720, beforeRepFull.PixelHeight);

        // Preview command opens from cache cleanly
        vm.TaskQueue.PreviewLogScreenshotCommand.Execute(before1080);

        // Toggle ShowDetailedLogs = true -> reveals portrait Info log with cached thumbnail & <= 1280px JPEG
        vm.TaskQueue.ShowDetailedLogs = true;
        Assert.Equal(4, vm.TaskQueue.VisibleLogs.Count);
        var portraitItem = vm.TaskQueue.VisibleLogs[3];
        Assert.True(portraitItem.HasThumbnail);
        var portraitJpeg = portraitItem.GetCompressedPreviewJpeg()!;
        AssertValidJpegSoiEoi(portraitJpeg, "portrait-info");
        var portraitFull = portraitItem.GetFullPreviewBitmap()!;
        Assert.True(portraitFull.PixelWidth <= 1280 && portraitFull.PixelHeight <= 1280, $"Portrait preview exceeds 1280px: {portraitFull.PixelWidth}x{portraitFull.PixelHeight}");
        Assert.Equal(720, portraitFull.PixelWidth);
        Assert.Equal(1280, portraitFull.PixelHeight);

        // Toggle CompactLogs = false -> expands both repeated rows, all 5 keep cached thumbnails & valid JPEGs
        vm.TaskQueue.CompactLogs = false;
        Assert.Equal(5, vm.TaskQueue.VisibleLogs.Count);
        for (int i = 0; i < 5; i++)
        {
            Assert.True(vm.TaskQueue.VisibleLogs[i].HasThumbnail);
            AssertValidJpegSoiEoi(vm.TaskQueue.VisibleLogs[i].GetCompressedPreviewJpeg()!, $"expanded-{i}");
        }

        // Toggle back to CompactLogs = true & ShowDetailedLogs = false -> exact preservation of WxH + pixel hash & 1280px JPEG
        vm.TaskQueue.CompactLogs = true;
        vm.TaskQueue.ShowDetailedLogs = false;
        Assert.Equal(3, vm.TaskQueue.VisibleLogs.Count);

        var after1080 = vm.TaskQueue.VisibleLogs[0];
        var after720 = vm.TaskQueue.VisibleLogs[1];
        var afterRep = vm.TaskQueue.VisibleLogs[2];

        Assert.Equal(before1080Pid, after1080.PreviewId);
        Assert.True(ReferenceEquals(before1080Thumb, after1080.Thumbnail), "RebuildVisibleLogs must reuse cached BitmapSource thumbnail by PreviewId");
        Assert.Equal(before1080Thumb.PixelWidth, after1080.Thumbnail!.PixelWidth);
        Assert.Equal(before1080Thumb.PixelHeight, after1080.Thumbnail.PixelHeight);
        Assert.Equal(before1080ThumbHash, HashModule12BitmapPixels(after1080.Thumbnail));
        var after1080Jpeg = after1080.GetCompressedPreviewJpeg()!;
        Assert.Equal(before1080Jpeg.Length, after1080Jpeg.Length);
        Assert.True(before1080Jpeg.SequenceEqual(after1080Jpeg), "Compressed 1280px JPEG bytes must match identically after toggle");
        var after1080Full = after1080.GetFullPreviewBitmap()!;
        Assert.Equal(before1080Full.PixelWidth, after1080Full.PixelWidth);
        Assert.Equal(before1080Full.PixelHeight, after1080Full.PixelHeight);
        Assert.Equal(before1080FullHash, HashModule12BitmapPixels(after1080Full));

        Assert.Equal(before720Pid, after720.PreviewId);
        Assert.True(ReferenceEquals(before720Thumb, after720.Thumbnail));
        Assert.Equal(before720ThumbHash, HashModule12BitmapPixels(after720.Thumbnail!));
        Assert.True(before720Jpeg.SequenceEqual(after720.GetCompressedPreviewJpeg()!));
        Assert.Equal(before720FullHash, HashModule12BitmapPixels(after720.GetFullPreviewBitmap()!));

        Assert.Equal(beforeRepPid, afterRep.PreviewId);
        Assert.True(ReferenceEquals(beforeRepThumb, afterRep.Thumbnail));
        Assert.Equal(beforeRepThumbHash, HashModule12BitmapPixels(afterRep.Thumbnail!));
        Assert.True(beforeRepJpeg.SequenceEqual(afterRep.GetCompressedPreviewJpeg()!));
        Assert.Equal(beforeRepFullHash, HashModule12BitmapPixels(afterRep.GetFullPreviewBitmap()!));

        Console.WriteLine($"    [Metric 1.2/WPF-Cache] defaultCap=40 cacheCount={vm.TaskQueue.PreviewCacheCount}/10 thumb={after1080.Thumbnail.PixelWidth}x{after1080.Thumbnail.PixelHeight} preview1080={after1080Full.PixelWidth}x{after1080Full.PixelHeight} jpeg1080={after1080Jpeg.Length}B (raw={raw1080pBytes}B) jpeg720={before720Jpeg.Length}B portrait={portraitFull.PixelWidth}x{portraitFull.PixelHeight} pixelHashExactMatch=true");
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Module13.TaskQueue_RenameDuplicateDisableReorderModifyOptions_SaveAndReloadPreserved", () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m13-roundtrip-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        List<string> expectedIds;
        string copy1Id;
        string copy2Id;

        {
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession();
            var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(tempDir, "2.0.0");

            using var vm = new MainViewModel(tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);

            // 1. Rename copy 1 and configure distinct options
            var copy1 = vm.TaskQueue.Tasks.First(t => t.TaskTypeId == "Combat.Entry");
            copy1Id = copy1.InstanceId;
            Assert.False(string.IsNullOrWhiteSpace(copy1Id));

            dialogs.NextPromptText = "日常体力-主线";
            vm.TaskQueue.RenameTaskCommand.Execute(copy1);
            Assert.Equal("日常体力-主线", copy1.DisplayName);

            vm.TaskQueue.SelectTask(copy1);
            vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP").SelectedCase = "进入当前作战";
            vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal").SelectedCase = "challenge_count";
            vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_count_value").InputItems[0].Text = "4";

            // 2. Duplicate same-Entry copy, verify distinct InstanceId, rename, disable, and set distinct options
            var countBefore = vm.TaskQueue.Tasks.Count;
            vm.TaskQueue.DuplicateTaskCommand.Execute(copy1);
            Assert.Equal(countBefore + 1, vm.TaskQueue.Tasks.Count);

            var copy2 = vm.TaskQueue.SelectedTask!;
            copy2Id = copy2.InstanceId;
            Assert.False(string.Equals(copy1Id, copy2Id, StringComparison.Ordinal), "Duplicate must receive a fresh InstanceId.");
            Assert.Equal("Combat.Entry", copy2.TaskTypeId);

            dialogs.NextPromptText = "日常体力-活动";
            vm.TaskQueue.RenameTaskCommand.Execute(copy2);
            Assert.Equal("日常体力-活动", copy2.DisplayName);

            vm.TaskQueue.SelectTask(copy2);
            vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP").SelectedCase = "活动关卡";
            vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal").SelectedCase = "challenge_count";
            vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_count_value").InputItems[0].Text = "9";
            copy2.IsEnabled = false;

            // Verify sibling copy 1 options remained completely isolated
            Assert.Equal("进入当前作战", copy1.Model.Options["choose_stage_AP"].Value);
            Assert.Equal("4", copy1.Model.Options["challenge_goal_count_value"].Inputs!["challenge_goal_value"]);
            Assert.True(copy1.IsEnabled);

            // 3. Reorder: move copy2 up above copy1
            var idx1Before = vm.TaskQueue.Tasks.IndexOf(copy1);
            var idx2Before = vm.TaskQueue.Tasks.IndexOf(copy2);
            Assert.Equal(idx1Before + 1, idx2Before);
            vm.TaskQueue.MoveTaskUpCommand.Execute(copy2);
            Assert.Equal(idx1Before, vm.TaskQueue.Tasks.IndexOf(copy2));
            Assert.Equal(idx1Before + 1, vm.TaskQueue.Tasks.IndexOf(copy1));

            expectedIds = vm.TaskQueue.Tasks.Select(t => t.InstanceId).ToList();
            configStore.SaveImmediate();
        }

        // 4. Fresh reload from disk in a brand-new ConfigStore + MainViewModel
        {
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession();
            var reloadedStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(tempDir, "2.0.0");

            using var vmReloaded = new MainViewModel(tempDir, reloadedStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);

            Assert.Equal(expectedIds.Count, vmReloaded.TaskQueue.Tasks.Count);
            for (int i = 0; i < expectedIds.Count; i++)
                Assert.Equal(expectedIds[i], vmReloaded.TaskQueue.Tasks[i].InstanceId);

            var rCopy2 = vmReloaded.TaskQueue.Tasks.First(t => t.InstanceId == copy2Id);
            var rCopy1 = vmReloaded.TaskQueue.Tasks.First(t => t.InstanceId == copy1Id);
            Assert.True(vmReloaded.TaskQueue.Tasks.IndexOf(rCopy2) < vmReloaded.TaskQueue.Tasks.IndexOf(rCopy1), "Reordered position must be preserved after reload.");

            Assert.Equal("Combat.Entry", rCopy2.TaskTypeId);
            Assert.Equal("日常体力-活动", rCopy2.DisplayName);
            Assert.False(rCopy2.IsEnabled);
            Assert.Equal("活动关卡", rCopy2.Model.Options["choose_stage_AP"].Value);
            Assert.Equal("9", rCopy2.Model.Options["challenge_goal_count_value"].Inputs!["challenge_goal_value"]);

            Assert.Equal("Combat.Entry", rCopy1.TaskTypeId);
            Assert.Equal("日常体力-主线", rCopy1.DisplayName);
            Assert.True(rCopy1.IsEnabled);
            Assert.Equal("进入当前作战", rCopy1.Model.Options["choose_stage_AP"].Value);
            Assert.Equal("4", rCopy1.Model.Options["challenge_goal_count_value"].Inputs!["challenge_goal_value"]);

            Console.WriteLine($"    [Metric 1.3/WPF-RoundTrip] tasks={vmReloaded.TaskQueue.Tasks.Count} copy1={copy1Id[..8]} copy2={copy2Id[..8]} orderPreserved=true optionsIsolated=true");
        }
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Module13.TaskQueue_RuntimeStatusWritebackAndSubsetRun_KeyedByInstanceId", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m13-runtime-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);
        vm.Connection.AdbPath = @"C:\adb.exe";
        vm.Connection.Address = "emulator-5554";

        // Create two sibling copies of Combat.Entry with IDENTICAL DisplayName to prove zero Name/Entry collision
        var copy1 = vm.TaskQueue.Tasks.First(t => t.TaskTypeId == "Combat.Entry");
        vm.TaskQueue.SelectTask(copy1);
        vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP").SelectedCase = "进入当前作战";
        vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal").SelectedCase = "challenge_count";
        vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_count_value").InputItems[0].Text = "2";
        copy1.DisplayName = "同名称体力副本";

        vm.TaskQueue.DuplicateTaskCommand.Execute(copy1);
        var copy2 = vm.TaskQueue.SelectedTask!;
        copy2.DisplayName = "同名称体力副本";
        vm.TaskQueue.SelectTask(copy2);
        vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal").SelectedCase = "challenge_count";
        vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_count_value").InputItems[0].Text = "6";

        Assert.Equal(copy1.TaskTypeId, copy2.TaskTypeId);
        Assert.Equal(copy1.DisplayName, copy2.DisplayName);
        Assert.False(string.Equals(copy1.InstanceId, copy2.InstanceId, StringComparison.Ordinal));

        // Enable ONLY copy1 and copy2
        foreach (var t in vm.TaskQueue.Tasks)
            t.IsEnabled = t.InstanceId == copy1.InstanceId || t.InstanceId == copy2.InstanceId;

        var stateEvents = new List<(string InstanceId, TaskRunState State)>();
        runner.TaskStateChanged += (id, st) => stateEvents.Add((id, st));

        // Run #1: copy1 FAILS, copy2 SUCCEEDS -> each sibling gets its exact status without clobbering
        int callIndex = 0;
        session.RunTaskHandler = (entry, _) =>
        {
            Assert.Equal("Combat.Entry", entry);
            callIndex++;
            return Task.FromResult(callIndex == 1
                ? new MaaTaskRunResult(false, MaaStatus.Failed)
                : new MaaTaskRunResult(true, MaaStatus.Succeeded));
        };

        await vm.TaskQueue.LinkStartOrStopAsync();

        Assert.Equal(2, callIndex);
        Assert.Equal(TaskRunState.Failed, copy1.RunState);
        Assert.Equal(TaskRunState.Succeeded, copy2.RunState);
        Assert.Equal(4, stateEvents.Count);
        Assert.Equal((copy1.InstanceId, TaskRunState.Running), stateEvents[0]);
        Assert.Equal((copy1.InstanceId, TaskRunState.Failed), stateEvents[1]);
        Assert.Equal((copy2.InstanceId, TaskRunState.Running), stateEvents[2]);
        Assert.Equal((copy2.InstanceId, TaskRunState.Succeeded), stateEvents[3]);
        Assert.True(stateEvents.All(e => e.InstanceId != copy1.DisplayName && e.InstanceId != "Combat.Entry"));

        // Run #2: Single-task subset run targeting ONLY copy2 -> copy2 becomes Succeeded while copy1 stays Skipped
        stateEvents.Clear();
        callIndex = 0;
        session.RunTaskHandler = (entry, _) =>
        {
            Assert.Equal("Combat.Entry", entry);
            callIndex++;
            return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
        };

        await vm.TaskQueue.RunSubsetAsync(copy2, fromHere: false);

        Assert.Equal(1, callIndex);
        Assert.Equal(TaskRunState.Skipped, copy1.RunState);
        Assert.Equal(TaskRunState.Succeeded, copy2.RunState);
        Assert.Equal(2, stateEvents.Count);
        Assert.Equal((copy2.InstanceId, TaskRunState.Running), stateEvents[0]);
        Assert.Equal((copy2.InstanceId, TaskRunState.Succeeded), stateEvents[1]);

        Console.WriteLine($"    [Metric 1.3/WPF-Runtime] sameEntryCopies=2 copy1State={TaskRunState.Failed} copy2State={TaskRunState.Succeeded} subsetTargetOnly=true siblingClobbered=false");
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("Module21.StartupRecovery_CorruptedOrMissingInterfaceJson_DoesNotBlockPendingUpdateHandoff", () =>
{
    var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-m21-startup-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(tempRoot, "assets"));
    Directory.CreateDirectory(Path.Combine(tempRoot, "updater"));
    Directory.CreateDirectory(Path.Combine(tempRoot, "update", "packages"));
    try
    {
        File.WriteAllText(Path.Combine(tempRoot, "updater", "HAA.Updater.exe"), "stub-updater-exe");
        var pkgPath = Path.Combine(tempRoot, "update", "packages", "HAA-2.1.0-win-x64.zip");
        File.WriteAllText(pkgPath, "zip-placeholder");

        // Case A: Corrupted/malformed assets/interface.json MUST NOT block pending update handoff
        var ifacePath = Path.Combine(tempRoot, "assets", "interface.json");
        File.WriteAllText(ifacePath, "{ malformed json !!! not parseable");

        // Confirm InterfaceLoader genuinely throws on this corrupted file
        bool loaderThrewOnCorrupt = false;
        try { new InterfaceLoader().Load(Path.Combine(tempRoot, "assets"), "zh_cn", bypassCache: true); }
        catch { loaderThrewOnCorrupt = true; }
        Assert.True(loaderThrewOnCorrupt, "Expected InterfaceLoader.Load to fail on corrupted interface.json");

        var updateSvc = new UpdateService(
            tempRoot,
            "2.0.0",
            updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));
        updateSvc.PendingStore.Register("2.1.0", pkgPath, "full");

        var handedOff = Haa.Wpf.App.ExecutePendingUpdateOrLoadInterface(
            tempRoot,
            smokeUiMode: false,
            updateSvc,
            out var loadedDoc,
            dryRunNoStart: true);

        Assert.True(handedOff, "Startup pending update recovery must run BEFORE InterfaceLoader.Load() even when interface.json is corrupted");
        Assert.True(loadedDoc is null);
        var runners = Directory.GetDirectories(Path.Combine(tempRoot, "update"), "runner-*");
        Assert.Equal(1, runners.Length);
        Assert.True(File.Exists(Path.Combine(runners[0], "HAA.Updater.exe")));

        // Case B: Missing assets/interface.json STILL resolves appRoot and executes pending resource recovery
        File.Delete(ifacePath);
        Assert.Equal(Path.GetFullPath(tempRoot), Path.GetFullPath(Haa.Wpf.App.ResolveAppRoot(tempRoot)));

        updateSvc.PendingStore.Clear();
        var resPkgPath = Path.Combine(tempRoot, "update", "packages", "HAA-resource-v1.0.9.zip");
        File.WriteAllText(resPkgPath, "res-zip-placeholder");
        updateSvc.PendingStore.Register("v1.0.9", resPkgPath, "resource");

        var handedOffMissing = Haa.Wpf.App.ExecutePendingUpdateOrLoadInterface(
            tempRoot,
            smokeUiMode: false,
            updateSvc,
            out var loadedDocMissing,
            dryRunNoStart: true);

        Assert.True(handedOffMissing, "Startup pending resource recovery must run even when assets/interface.json is missing");
        Assert.True(loadedDocMissing is null);
        Assert.True(Directory.GetDirectories(Path.Combine(tempRoot, "update"), "runner-*").Length >= 2);

        // Case C: Without pending update, corrupted interface.json falls through to InterfaceLoader.Load() and fails
        File.WriteAllText(ifacePath, "{ still malformed");
        updateSvc.PendingStore.Clear();
        bool fellThroughAndThrew = false;
        try
        {
            Haa.Wpf.App.ExecutePendingUpdateOrLoadInterface(
                tempRoot,
                smokeUiMode: false,
                updateSvc,
                out _,
                dryRunNoStart: true);
        }
        catch { fellThroughAndThrew = true; }
        Assert.True(fellThroughAndThrew, "Without pending update, startup must proceed to InterfaceLoader.Load()");
    }
    finally { Cleanup(tempRoot); }
});

testRunner.AddAsync("Module21.SettingsViewModel_StagedResourceUpdate_InformsRestartRequired", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m21-settings-{Guid.NewGuid():N}");
    var feedDir = Path.Combine(tempDir, "feed");
    Directory.CreateDirectory(feedDir);
    Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
    Directory.CreateDirectory(Path.Combine(tempDir, "updater"));
    File.WriteAllText(Path.Combine(tempDir, "assets", "interface.json"), "{\"version\":\"v1.0.0\"}");
    File.WriteAllText(Path.Combine(tempDir, "updater", "HAA.Updater.exe"), "capable-stub");

    try
    {
        var resZipPath = Path.Combine(feedDir, "HAA-resource-v9.9.9.zip");
        using (var z = System.IO.Compression.ZipFile.Open(resZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("assets/interface.json").Open()))
                sw.Write("""{"interface_version":2,"name":"HAA","version":"v9.9.9","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""");
            using (var sw = new StreamWriter(z.CreateEntry("assets/resource/base/pipeline.json").Open()))
                sw.Write("""{"Startup.Entry":{"next":[]}}""");
        }
        var resSha = UpdateService.ComputeSha256Hex(resZipPath);
        var sumsPath = Path.Combine(feedDir, "SHA256SUMS.txt");
        File.WriteAllText(sumsPath, $"{resSha}  HAA-resource-v9.9.9.zip\n");

        var releasesPath = Path.Combine(feedDir, "releases.json");
        var payload = $$"""
        [
          {
            "tag_name": "v2.0.0",
            "draft": false,
            "prerelease": false,
            "body": "Resource update test",
            "assets": [
              { "name": "HAA-resource-v9.9.9.zip", "browser_download_url": "{{new Uri(resZipPath).AbsoluteUri}}", "size": {{new FileInfo(resZipPath).Length}} },
              { "name": "SHA256SUMS.txt", "browser_download_url": "{{new Uri(sumsPath).AbsoluteUri}}", "size": {{new FileInfo(sumsPath).Length}} }
            ]
          }
        ]
        """;
        File.WriteAllText(releasesPath, payload);

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(
            tempDir,
            "2.0.0",
            updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs);

        vm.Settings.UpdateFeedUrl = releasesPath;
        vm.Settings.ResourceUpdateFeedUrl = releasesPath;

        await vm.Settings.CheckUpdateAsync(silentIfLatest: false);
        Assert.True(vm.Settings.DownloadResourceUpdateCommand.CanExecute(null));

        var loadedResVerBefore = vm.Settings.ResourceVersion;
        await vm.Settings.DownloadResourceUpdateAsync();

        Assert.Contains("重启生效", vm.Settings.UpdateStatus);
        Assert.Contains("重启生效", vm.UpdateBannerText);
        Assert.True(dialogs.Toasts.Count > 0 && dialogs.Toasts[^1].Message.Contains("重启生效", StringComparison.Ordinal));
        Assert.True(vm.Settings.HasPendingUpdate);
        Assert.True(vm.Settings.InstallPendingUpdateCommand.CanExecute(null));
        Assert.NotNull(updateSvc.Pending);
        Assert.Equal("resource", updateSvc.Pending!.PackageType);
        Assert.Equal("v9.9.9", updateSvc.Pending.TargetVersion);
        Assert.Equal(loadedResVerBefore, vm.Settings.ResourceVersion);
        Assert.Contains("v1.0.0", File.ReadAllText(Path.Combine(tempDir, "assets", "interface.json")));
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Module22.SettingsViewModel_SameSourceDedup_FullCoversResourceSkipAndStrictChecksum", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m22-wpf-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
    Directory.CreateDirectory(Path.Combine(tempDir, "updater"));
    File.WriteAllText(Path.Combine(tempDir, "assets", "interface.json"), "{\"version\":\"v1.0.0\"}");
    File.WriteAllText(Path.Combine(tempDir, "updater", "HAA.Updater.exe"), "capable-stub");

    try
    {
        // Build valid full software ZIP and resource ZIP
        var fullZipPath = Path.Combine(tempDir, "HAA-2.1.0-win-x64.zip");
        using (var z = System.IO.Compression.ZipFile.Open(fullZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("HAA/HAA.exe").Open())) sw.Write("fake-haa-exe");
            using (var sw = new StreamWriter(z.CreateEntry("HAA/filelist.txt").Open())) sw.Write("HAA.exe\nassets/interface.json\n");
            using (var sw = new StreamWriter(z.CreateEntry("HAA/assets/interface.json").Open())) sw.Write("{\"version\":\"v9.9.9\"}");
        }
        var fullBytes = File.ReadAllBytes(fullZipPath);
        var fullSha = UpdateService.ComputeSha256Hex(fullZipPath);

        var resZipPath = Path.Combine(tempDir, "HAA-resource-v9.9.9.zip");
        using (var z = System.IO.Compression.ZipFile.Open(resZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("assets/interface.json").Open()))
                sw.Write("""{"interface_version":2,"name":"HAA","version":"v9.9.9","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""");
            using (var sw = new StreamWriter(z.CreateEntry("assets/resource/base/pipeline.json").Open()))
                sw.Write("""{"Startup.Entry":{"next":[]}}""");
            using (var sw = new StreamWriter(z.CreateEntry("assets/payload.bin").Open())) sw.Write(new string('R', 8192));
        }
        var resBytes = File.ReadAllBytes(resZipPath);
        var resSha = UpdateService.ComputeSha256Hex(resZipPath);

        const string feedUrl = UpdatePreferences.DefaultGitHubFeedUrl;
        const string sumsUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/SHA256SUMS.txt";
        const string fullUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/HAA-2.1.0-win-x64.zip";
        const string resUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.1.0/HAA-resource-v9.9.9.zip";

        var sumsText = $"{fullSha}  HAA-2.1.0-win-x64.zip\n{resSha}  HAA-resource-v9.9.9.zip\n";
        var releasesJson = $$"""
        [
          {
            "tag_name": "v2.1.0",
            "draft": false,
            "prerelease": false,
            "body": "Full release covering resource v9.9.9",
            "assets": [
              { "name": "HAA-2.1.0-win-x64.zip", "browser_download_url": "{{fullUrl}}", "size": {{fullBytes.Length}} },
              { "name": "HAA-resource-v9.9.9.zip", "browser_download_url": "{{resUrl}}", "size": {{resBytes.Length}} },
              { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsUrl}}", "size": {{sumsText.Length}} }
            ]
          }
        ]
        """;

        var hits = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long totalZipBytesDownloaded = 0;
        var routes = new Dictionary<string, (HttpStatusCode Status, byte[] Body, string MediaType)>(StringComparer.OrdinalIgnoreCase)
        {
            [feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(releasesJson), "application/json"),
            [sumsUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsText), "text/plain"),
            [fullUrl] = (HttpStatusCode.OK, fullBytes, "application/zip"),
            [resUrl] = (HttpStatusCode.OK, resBytes, "application/zip"),
        };

        using var http = new HttpClient(new InlineRouteHttpHandler(url =>
        {
            hits.AddOrUpdate(url, 1, (_, prev) => prev + 1);
            if (routes.TryGetValue(url, out var r))
            {
                if (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Add(ref totalZipBytesDownloaded, r.Body.Length);
                return r;
            }
            return (HttpStatusCode.NotFound, [], "text/plain");
        }));

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(
            tempDir,
            "2.0.0",
            http,
            updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs);

        vm.Settings.UpdateFeedUrl = feedUrl;
        vm.Settings.ResourceUpdateFeedUrl = "";
        vm.Settings.AutoDownloadUpdates = true;

        await vm.Settings.CheckUpdateAsync(silentIfLatest: false);

        // 1. Check dedup: exactly 1 manifest fetch and 1 SHA256SUMS fetch
        Assert.Equal(1, hits.GetValueOrDefault(feedUrl));
        Assert.Equal(1, hits.GetValueOrDefault(sumsUrl));

        // 2. Full covers resource: 1 full software download, 0 resource downloads, exact traffic saved
        Assert.Equal(1, hits.GetValueOrDefault(fullUrl));
        Assert.Equal(0, hits.GetValueOrDefault(resUrl));
        Assert.True(vm.Settings.LastResourceCoveredBySoftwareFullPackage);
        Assert.Equal(resBytes.Length, vm.Settings.LastSavedResourceBytes);
        Assert.Equal(fullBytes.Length, totalZipBytesDownloaded);
        Assert.NotNull(updateSvc.Pending);
        Assert.Equal("full", updateSvc.Pending!.PackageType);
        Assert.Equal("2.1.0", updateSvc.Pending.TargetVersion);

        Console.WriteLine($"    [Metric 2.2/WPF-AutoUpdate] manifestFetches={hits.GetValueOrDefault(feedUrl)} checksumFetches={hits.GetValueOrDefault(sumsUrl)} softwareDownloads={hits.GetValueOrDefault(fullUrl)} resourceDownloads={hits.GetValueOrDefault(resUrl)} savedResourceBytes={vm.Settings.LastSavedResourceBytes}");

        // 3. Strict checksum rejection in SettingsViewModel when SHA256SUMS is missing
        updateSvc.PendingStore.Clear();
        hits.Clear();
        var noSumsJson = $$"""
        [
          {
            "tag_name": "v2.2.0",
            "draft": false,
            "prerelease": false,
            "body": "Missing checksums",
            "assets": [
              { "name": "HAA-2.2.0-win-x64.zip", "browser_download_url": "{{fullUrl}}", "size": {{fullBytes.Length}} }
            ]
          }
        ]
        """;
        routes[feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(noSumsJson), "application/json");
        await vm.Settings.CheckUpdateAsync(silentIfLatest: false);

        Assert.Equal(0, hits.GetValueOrDefault(fullUrl));
        Assert.True(updateSvc.Pending is null, "Missing SHA256SUMS must leave 0 staged pending updates");
        Assert.Contains("校验", vm.Settings.UpdateStatus);
        Assert.True(dialogs.Toasts.Any(t => t.IsError), "Expected error toast on missing SHA256SUMS");
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Module23.SettingsViewModel_DisableWakeToggle_ExecutesDeleteBranchForAllSlots", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m23-sched-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var recordedLock = new object();
        var recorded = new List<(IReadOnlyList<string> Args, string? Xml)>();
        var nextExitCode = 0;
        var nextStderr = "";
        var fakeCmd = new InlineScheduledTaskRunner((file, args) =>
        {
            Assert.Equal("schtasks.exe", file);
            string? xml = null;
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (args[i] == "/XML" && File.Exists(args[i + 1]))
                    xml = File.ReadAllText(args[i + 1]);
            }
            lock (recordedLock)
                recorded.Add((args.ToArray(), xml));
            return new ScheduledTaskCommandResult(nextExitCode, nextExitCode == 0 ? "SUCCESS" : "", nextStderr);
        });

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs,
            scheduledTaskCommandRunner: fakeCmd,
            exePathProvider: () => @"C:\HAA\HAA.exe");

        // Enable slot 0 while Wake is OFF -> should NOT shell out needlessly
        vm.Settings.ScheduleSlots[0].Enabled = true;
        vm.Settings.ScheduleSlots[0].HourText = "04";
        vm.Settings.ScheduleSlots[0].MinuteText = "05";
        Assert.Equal(0, recorded.Count);

        // Toggle Wake ON -> creates 1 XML task with <WakeToRun>true</WakeToRun>, deletes 7 disabled slots
        vm.Settings.ScheduleWakeComputerAndLaunch = true;
        Assert.NotNull(vm.Settings.LastScheduleSyncTask);
        var onRes = await vm.Settings.LastScheduleSyncTask!;
        Assert.True(onRes.Ok, onRes.Message);
        Assert.Equal(1, onRes.CreatedTasks.Count);
        Assert.Equal(7, onRes.DeletedTasks.Count);
        var createdXmlCall = recorded.First(r => r.Args.Contains("/Create"));
        Assert.NotNull(createdXmlCall.Xml);
        var parsedXml = System.Xml.Linq.XDocument.Parse(createdXmlCall.Xml!);
        Assert.Equal(
            "true",
            parsedXml.Root?.Element(ScheduledTaskService.TaskSchedulerNamespace + "Settings")
                ?.Element(ScheduledTaskService.TaskSchedulerNamespace + "WakeToRun")?.Value);

        // Toggle Wake OFF -> with prior sync baseline, deletes only the 1 previously active task
        lock (recordedLock) recorded.Clear();
        vm.Settings.ScheduleWakeComputerAndLaunch = false;
        Assert.NotNull(vm.Settings.LastScheduleSyncTask);
        var offRes = await vm.Settings.LastScheduleSyncTask!;
        Assert.True(offRes.Ok, offRes.Message);
        Assert.Equal(0, offRes.CreatedTasks.Count);
        Assert.Equal(1, offRes.DeletedTasks.Count);
        Assert.Equal("HAA_Schedule_1", offRes.DeletedTasks[0]);
        Assert.Equal(0, recorded.Count(r => r.Args.Contains("/Create")));
        Assert.Equal(1, recorded.Count(r => r.Args.Contains("/Delete")));

        // Verify strict error surfacing on non-zero exit code
        lock (recordedLock) recorded.Clear();
        nextExitCode = 5;
        nextStderr = "ERROR: Access is denied.";
        vm.Settings.ScheduleWakeComputerAndLaunch = true;
        var errRes = await vm.Settings.LastScheduleSyncTask!;
        Assert.False(errRes.Ok);
        Assert.True(dialogs.Toasts.Any(t => t.IsError && t.Message.Contains("Access is denied")));

        Console.WriteLine($"    [Metric 2.3/WPF-ToggleDelete] onCreates={onRes.CreatedTasks.Count} onDeletes={onRes.DeletedTasks.Count} offCreates={offRes.CreatedTasks.Count} offDeletes={offRes.DeletedTasks.Count} errorToastShown=true");
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Module23.SettingsViewModel_CoalescesRapidEdits_SkipsProfileIdSync_AndBenchmarksBurst", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m23-coalesce-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var calls = new ConcurrentQueue<(IReadOnlyList<string> Args, string? Xml)>();
        var currentExePath = @"C:\HAA\HAA.exe";
        var simulatedPerCallMs = 20;
        var nextExitCode = 0;
        var nextStderr = "";
        int syncGateEnterCount = 0;
        TaskCompletionSource<bool>? blockFirstCall = null;
        TaskCompletionSource<bool>? firstCallEntered = null;

        var fakeCmd = new InlineScheduledTaskRunner(async (file, args, ct) =>
        {
            Assert.Equal("schtasks.exe", file);
            var entered = firstCallEntered;
            var blocker = blockFirstCall;
            if (entered is not null && blocker is not null && Interlocked.Exchange(ref syncGateEnterCount, 1) == 0)
            {
                entered.TrySetResult(true);
                await blocker.Task.WaitAsync(ct);
            }

            if (simulatedPerCallMs > 0)
                await Task.Delay(simulatedPerCallMs, ct);

            string? xml = null;
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (args[i] == "/XML" && File.Exists(args[i + 1]))
                    xml = File.ReadAllText(args[i + 1]);
            }
            calls.Enqueue((args.ToArray(), xml));
            return new ScheduledTaskCommandResult(nextExitCode, nextExitCode == 0 ? "SUCCESS" : "", nextStderr);
        });

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs,
            scheduledTaskCommandRunner: fakeCmd,
            exePathProvider: () => currentExePath);

        vm.Settings.ScheduleSyncDebounceDelay = TimeSpan.FromMilliseconds(80);
        vm.Settings.ScheduleSyncMaxConcurrency = 4;

        // Baseline simulation: 5-edit burst with serial 8-slot syncs = 40 calls * 20ms (~800ms)
        const int baselineBurstCalls = 5 * 8;
        var baselineSimulatedWallMs = baselineBurstCalls * simulatedPerCallMs;

        // Cold-start 5-edit burst: enable wake-launch, edit 2 slots, change ProfileId
        var coldSw = Stopwatch.StartNew();
        vm.Settings.ScheduleWakeComputerAndLaunch = true;       // Edit 1
        vm.Settings.ScheduleSlots[0].Enabled = true;            // Edit 2
        vm.Settings.ScheduleSlots[0].HourText = "05";           // Edit 3
        vm.Settings.ScheduleSlots[1].Enabled = true;            // Edit 4
        vm.Settings.ScheduleSlots[0].ProfileId = "alt-profile"; // Edit 5 (config-only)

        var coldTask = vm.Settings.LastScheduleSyncTask;
        Assert.NotNull(coldTask);
        var coldRes = await coldTask!;
        coldSw.Stop();

        Assert.True(coldRes.Ok, coldRes.Message);
        Assert.Equal(2, coldRes.CreatedTasks.Count);
        Assert.Equal(6, coldRes.DeletedTasks.Count);
        var coldCallCount = calls.Count;
        Assert.True(coldCallCount <= 10, $"Cold-start 5-edit burst should invoke <= 10 calls (got {coldCallCount}).");
        Assert.Equal(8, coldCallCount);

        // ProfileId-only change must trigger 0 schtasks.exe calls while persisting config
        while (calls.TryDequeue(out _)) { }
        var taskBeforeProfileEdit = vm.Settings.LastScheduleSyncTask;
        vm.Settings.ScheduleSlots[1].ProfileId = "profile-two";
        await Task.Delay(150);
        Assert.Equal(0, calls.Count);
        Assert.True(ReferenceEquals(taskBeforeProfileEdit, vm.Settings.LastScheduleSyncTask));
        Assert.Equal("profile-two", configStore.Current.Schedule.Slots[1].ProfileId);

        // Warm 5-edit burst on 2 slots + ProfileId: drops from 40 serial calls to 2 bounded-parallel calls
        var warmSw = Stopwatch.StartNew();
        vm.Settings.ScheduleSlots[0].HourText = "06";           // Edit 1
        vm.Settings.ScheduleSlots[0].MinuteText = "15";         // Edit 2
        vm.Settings.ScheduleSlots[1].HourText = "19";           // Edit 3
        vm.Settings.ScheduleSlots[1].MinuteText = "45";         // Edit 4
        vm.Settings.ScheduleSlots[1].ProfileId = "profile-3";   // Edit 5 (config-only)

        var warmTask = vm.Settings.LastScheduleSyncTask;
        Assert.NotNull(warmTask);
        var warmRes = await warmTask!;
        warmSw.Stop();

        Assert.True(warmRes.Ok, warmRes.Message);
        var warmCallCount = calls.Count;
        Assert.Equal(2, warmCallCount);
        Assert.True(warmRes.CreatedTasks.SequenceEqual(["HAA_Schedule_1", "HAA_Schedule_2"]));

        // Edits arriving while a sync is in flight trigger at most 1 trailing sync and LastScheduleSyncTask returns final result
        while (calls.TryDequeue(out _)) { }
        simulatedPerCallMs = 5;
        syncGateEnterCount = 0;
        firstCallEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        blockFirstCall = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        vm.Settings.ScheduleSlots[0].HourText = "07";
        var inFlightTask = vm.Settings.LastScheduleSyncTask!;
        await firstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Rapid edits while first sync is still running
        vm.Settings.ScheduleSlots[0].HourText = "08";
        vm.Settings.ScheduleSlots[0].MinuteText = "20";
        blockFirstCall.TrySetResult(true);

        var finalRes = await inFlightTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(finalRes.Ok, finalRes.Message);
        Assert.Equal(2, calls.Count); // 1 for in-flight 07:15 + 1 trailing for 08:20
        var lastXml = calls.Last().Xml;
        Assert.NotNull(lastXml);
        Assert.Contains("T08:20:00", lastXml!);

        // exePath change invalidates baseline and forces full 8-slot reconciliation
        firstCallEntered = null;
        blockFirstCall = null;
        while (calls.TryDequeue(out _)) { }
        currentExePath = @"C:\HAA_v2\HAA.exe";
        vm.Settings.ScheduleSlots[0].MinuteText = "25";
        var exeChangedRes = await vm.Settings.LastScheduleSyncTask!;
        Assert.True(exeChangedRes.Ok, exeChangedRes.Message);
        Assert.Equal(8, calls.Count);

        // Failed sync invalidates baseline so retry performs full 8-slot reconciliation
        while (calls.TryDequeue(out _)) { }
        nextExitCode = 5;
        nextStderr = "ERROR: Access is denied.";
        vm.Settings.ScheduleSlots[0].MinuteText = "30";
        var failRes = await vm.Settings.LastScheduleSyncTask!;
        Assert.False(failRes.Ok);

        while (calls.TryDequeue(out _)) { }
        nextExitCode = 0;
        nextStderr = "";
        vm.Settings.ScheduleSlots[0].MinuteText = "35";
        var retryRes = await vm.Settings.LastScheduleSyncTask!;
        Assert.True(retryRes.Ok, retryRes.Message);
        Assert.Equal(8, calls.Count);

        Console.WriteLine(
            $"    [Benchmark/ScheduleSyncBurst] baselineSerialCalls={baselineBurstCalls} baselineWallMs~={baselineSimulatedWallMs} " +
            $"coldBurstCalls={coldCallCount} coldWallMs={coldSw.ElapsedMilliseconds} " +
            $"warmBurstCalls={warmCallCount} warmWallMs={warmSw.ElapsedMilliseconds}");
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Module23.SettingsViewModel_DisposeCancelsPendingDebounce_WithoutCallingRunner", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m23-dispose-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        int callCount = 0;
        var fakeCmd = new InlineScheduledTaskRunner((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            return new ScheduledTaskCommandResult(0, "SUCCESS", "");
        });

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        var vm = new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs,
            scheduledTaskCommandRunner: fakeCmd,
            exePathProvider: () => @"C:\HAA\HAA.exe");

        vm.Settings.ScheduleSyncDebounceDelay = TimeSpan.FromMilliseconds(200);
        vm.Settings.ScheduleWakeComputerAndLaunch = true;
        var pendingTask = vm.Settings.LastScheduleSyncTask;
        Assert.NotNull(pendingTask);

        // Dispose while debounce timer is pending
        vm.Dispose();

        // Wait past the debounce window to confirm timer was cancelled cleanly
        await Task.Delay(320);
        Assert.Equal(0, Volatile.Read(ref callCount));
        Assert.True(pendingTask!.IsCanceled, "Pending LastScheduleSyncTask should be canceled on Dispose().");
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Module23.MainViewModel_AutoRunCliFlag_StartsQueueOnceAndNormalStartupDoesNot", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-m23-autorun-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var adbFile = Path.Combine(tempDir, "adb.exe");
        File.WriteAllText(adbFile, "stub");

        // 1. Normal startup (no --autorun, AutoStartTasksOnLaunch=false) must NOT auto-run tasks
        int normalRuns = 0;
        {
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession
            {
                RunTaskHandler = (_, _) =>
                {
                    Interlocked.Increment(ref normalRuns);
                    return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                }
            };
            var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            configStore.Current.Update.AutoCheck = false;
            configStore.Current.Ui.AutoStartTasksOnLaunch = false;
            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(
                repoRoot,
                runtimeFactory,
                discovery,
                agentLauncher: new FakeAgentLauncher(),
                postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(tempDir, "2.0.0");

            using var vmNormal = new MainViewModel(
                tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
                new ImmediateDispatcher(), dialogs, launchOptions: AppLaunchOptions.Parse([]));
            vmNormal.Connection.AdbPath = adbFile;
            vmNormal.Connection.Address = "emulator-5554";

            await vmNormal.RunPostStartupTasksAsync();
            await Task.Delay(120);
            Assert.Equal(0, Volatile.Read(ref normalRuns));
        }

        // 2. --autorun --schedule-slot 1 switches custom slot profile and runs queue cleanly once
        int autoRuns = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        {
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession
            {
                RunTaskHandler = (_, _) =>
                {
                    Interlocked.Increment(ref autoRuns);
                    completed.TrySetResult();
                    return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                }
            };
            var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            configStore.Current.Update.AutoCheck = false;
            configStore.Current.Ui.AutoStartTasksOnLaunch = false;

            var schedProfile = HaaProfile.CreateDefault("p_sched", "定时方案");
            LegacyConfigMigrator.EnsureProfileTasksMatchInterface(schedProfile, interfaceDoc);
            schedProfile.Connection.AdbPath = adbFile;
            schedProfile.Connection.Address = "emulator-5554";
            foreach (var t in schedProfile.Tasks)
                t.Enabled = t.Entry == "Startup.Entry";
            configStore.Current.Profiles.Add(schedProfile);

            var now = DateTime.Now;
            configStore.Current.Schedule.EnsureSlotCount();
            configStore.Current.Schedule.UseCustomProfilePerSlot = true;
            configStore.Current.Schedule.Slots[0].Enabled = true;
            configStore.Current.Schedule.Slots[0].Hour = now.Hour;
            configStore.Current.Schedule.Slots[0].Minute = now.Minute;
            configStore.Current.Schedule.Slots[0].ProfileId = "p_sched";

            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(
                repoRoot,
                runtimeFactory,
                discovery,
                agentLauncher: new FakeAgentLauncher(),
                postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(tempDir, "2.0.0");

            var launchOpts = AppLaunchOptions.Parse(["--autorun", "--schedule-slot", "1"]);
            using var vmAuto = new MainViewModel(
                tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
                new ImmediateDispatcher(), dialogs, launchOptions: launchOpts);

            Assert.True(vmAuto.LaunchOptions.AutoRun);
            Assert.Equal(0, vmAuto.LaunchOptions.ScheduleSlotIndex);

            await vmAuto.RunPostStartupTasksAsync();
            var hit = await Task.WhenAny(completed.Task, Task.Delay(5000));
            Assert.True(ReferenceEquals(hit, completed.Task), "--autorun did not start task queue within 5s.");

            // Wait briefly to confirm scheduler dedup & single-trigger guard prevent any duplicate execution
            await Task.Delay(200);
            await vmAuto.RunPostStartupTasksAsync();
            await Task.Delay(120);

            Assert.Equal("p_sched", vmAuto.Settings.ActiveProfile.Id);
            Assert.Equal(1, Volatile.Read(ref autoRuns));

            Console.WriteLine($"    [Metric 2.3/WPF-AutoRun] normalStartupRuns={normalRuns} autoRunRuns={autoRuns} profileSwitched=true");
        }
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("Module33.TaskCapabilities_ExampleEntryDrivesTaskQueueViewModelWithoutCSharpChanges", () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-cap33-{Guid.NewGuid():N}");
    var tempAssets = Path.Combine(tempDir, "assets");
    Directory.CreateDirectory(Path.Combine(tempAssets, "data"));
    Directory.CreateDirectory(Path.Combine(tempDir, "data", "auto_combat"));
    try
    {
        File.WriteAllText(Path.Combine(tempAssets, "interface.json"), """
        {
          "interface_version": 2,
          "name": "HAA-Cap33",
          "version": "1.0.0",
          "task": [
            {
              "name": "启动游戏",
              "label": "启动游戏",
              "entry": "Startup.Entry",
              "default_check": true,
              "option": []
            },
            {
              "name": "示例作战任务",
              "label": "示例作战任务",
              "entry": "Example.Entry",
              "default_check": true,
              "option": [
                "select_team",
                "stage_choice",
                "json_load",
                "legacy_hidden_opt",
                "example_adv_opt"
              ]
            },
            {
              "name": "普通任务",
              "label": "普通任务",
              "entry": "Plain.Entry",
              "default_check": true,
              "option": ["stage_choice"]
            }
          ],
          "option": {
            "select_team": {
              "type": "input",
              "label": "选择队伍",
              "inputs": [
                { "name": "输入队伍ID", "label": "队伍编号", "default": "", "pipeline_type": "string" }
              ]
            },
            "stage_choice": {
              "type": "select",
              "label": "关卡选择",
              "default_case": "StageA",
              "cases": [
                { "name": "StageA", "label": "关卡A" },
                { "name": "StageB", "label": "关卡B" }
              ]
            },
            "json_load": {
              "type": "select",
              "label": "配队方式",
              "default_case": "自定义选择组合",
              "cases": [
                { "name": "自定义选择组合", "label": "自定义" },
                { "name": "统一从选择的json文件中自动获取", "label": "JSON", "option": ["select_json"] }
              ]
            },
            "select_json": {
              "type": "input",
              "label": "配队文件",
              "inputs": [
                { "name": "全部文件名", "label": "文件名", "default": "", "pipeline_type": "string" }
              ]
            },
            "legacy_hidden_opt": {
              "type": "switch",
              "label": "旧版隐藏选项",
              "default_case": "No",
              "cases": [
                { "name": "Yes", "label": "是" },
                { "name": "No", "label": "否" }
              ]
            },
            "example_adv_opt": {
              "type": "switch",
              "label": "示例高级选项",
              "default_case": "No",
              "cases": [
                { "name": "Yes", "label": "是" },
                { "name": "No", "label": "否" }
              ]
            }
          }
        }
        """);

        File.WriteAllText(Path.Combine(tempAssets, "data", "task_capabilities.json"), """
        {
          "schemaVersion": 1,
          "tasks": {
            "Startup.Entry": {
              "isStartupPanel": true
            },
            "Example.Entry": {
              "supportsFormation": true,
              "formationTargetNode": "Example.Formation",
              "supportTargetNode": "Example.SelectSupport",
              "supportsCombatScript": true,
              "combatScriptTargetNode": "Example.AutoCombat",
              "teamOption": "select_team",
              "replacedHiddenOptions": [
                "json_load",
                "select_json",
                "legacy_hidden_opt"
              ],
              "advancedOptions": [
                "example_adv_opt"
              ]
            },
            "Plain.Entry": {
              "supportsFormation": false,
              "supportsCombatScript": false
            }
          }
        }
        """);

        File.WriteAllText(
            Path.Combine(tempDir, "data", "auto_combat", "example_team.json"),
            """{"team":{"LEADER":{"name":"moritaka","id":4}},"fight":{"actions":[{"turn":1,"actions":[]}]}}""");

        var customDoc = new InterfaceLoader().Load(tempAssets, "zh_cn", bypassCache: true);
        Assert.Equal(0, customDoc.CapabilityDiagnostics.Count,
            $"Expected 0 capability diagnostics, got: {string.Join("; ", customDoc.CapabilityDiagnostics.Select(d => d.Message))}");

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, customDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(
            tempDir,
            configStore,
            customDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs);

        var startupTask = vm.TaskQueue.Tasks.First(t => t.TaskTypeId == "Startup.Entry");
        var exampleTask = vm.TaskQueue.Tasks.First(t => t.TaskTypeId == "Example.Entry");
        var plainTask = vm.TaskQueue.Tasks.First(t => t.TaskTypeId == "Plain.Entry");

        Assert.True(startupTask.IsStartupTask);
        Assert.False(exampleTask.IsStartupTask);

        // Selecting Example.Entry activates combat UI, team field, replaced hidden options, and advanced option gating dynamically
        vm.TaskQueue.SelectTask(exampleTask);
        Assert.True(vm.TaskQueue.IsTaskOptionsPanelVisible);
        Assert.True(vm.TaskQueue.IsCombatTaskSelected);
        Assert.True(vm.TaskQueue.SupportsFormationSelected);
        Assert.True(vm.TaskQueue.SupportsCombatScriptSelected);
        Assert.NotNull(vm.TaskQueue.CombatTeamField);
        Assert.Equal("select_team", vm.TaskQueue.CombatTeamField!.OptionName);

        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "stage_choice"));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "select_team"));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "json_load"));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "select_json"));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "legacy_hidden_opt"));
        Assert.True(vm.TaskQueue.HasAdvancedOptions);
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "example_adv_opt"));

        vm.TaskQueue.ShowAdvancedOptions = true;
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "example_adv_opt"));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "legacy_hidden_opt"));

        // Selecting preset & combat script on Example.Entry writes decoupled keys and compiles to Example.* target nodes
        vm.TaskQueue.SelectedCombatPresetFile = "example_team.json";
        Assert.Equal("example_team.json", exampleTask.Model.Options[OptionCompiler.CombatPresetOptionKey].Value);
        Assert.False(exampleTask.Model.Options.ContainsKey("json_load"));
        Assert.False(exampleTask.Model.Options.ContainsKey("select_json"));

        vm.TaskQueue.SelectedCombatScript = "example_team.json";
        Assert.Equal("example_team.json", exampleTask.Model.Options[OptionCompiler.CombatScriptOptionKey].Value);

        var compiled = OptionCompiler.CompileTaskOverride(customDoc, "Example.Entry", exampleTask.Model.Options);
        Assert.Equal("example_team.json",
            compiled.PipelineOverride["Example.SelectSupport"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
        Assert.Equal("example_team.json",
            compiled.PipelineOverride["Example.Formation"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
        Assert.Equal("example_team.json",
            compiled.PipelineOverride["Example.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());

        // Selecting Plain.Entry disables combat UI and ignores combat preset/script writes
        vm.TaskQueue.SelectTask(plainTask);
        Assert.True(vm.TaskQueue.IsTaskOptionsPanelVisible);
        Assert.False(vm.TaskQueue.IsCombatTaskSelected);
        Assert.False(vm.TaskQueue.SupportsFormationSelected);
        Assert.False(vm.TaskQueue.SupportsCombatScriptSelected);
        Assert.True(vm.TaskQueue.CombatTeamField is null);

        vm.TaskQueue.SelectedCombatScript = "example_team.json";
        Assert.False(plainTask.Model.Options.ContainsKey("haa_combat_script"));

        // Selecting Startup.Entry opens startup panel via capability metadata
        vm.TaskQueue.SelectTask(startupTask);
        Assert.True(vm.TaskQueue.IsStartupPanelVisible);
        Assert.False(vm.TaskQueue.IsCombatTaskSelected);

        Console.WriteLine("    [Metric 3.3/WPF-Capabilities] exampleEntryCombatUi=true targetNode=Example.AutoCombat hiddenReplaced=3 plainEntryCombatUi=false");
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("Module31.StartupDecouplingAndLazyCopilotCatalog", () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-cat31-{Guid.NewGuid():N}");
    var tempIndexDir = Path.Combine(tempDir, "assets", "index");
    var tempPresetDir = Path.Combine(tempDir, "data", "auto_combat");
    Directory.CreateDirectory(tempIndexDir);
    Directory.CreateDirectory(tempPresetDir);
    try
    {
        // Stage full real index JSONs (including catalog_icons.json) so lazy catalog load exercises the full 1,069+ char / 294+ AR index
        var repoIndexDir = Path.Combine(repoRoot, "assets", "index");
        foreach (var jsonFile in Directory.EnumerateFiles(repoIndexDir, "*.json"))
            File.Copy(jsonFile, Path.Combine(tempIndexDir, Path.GetFileName(jsonFile)), overwrite: true);

        // Seed a user preset containing a character slot + character support filter to verify startup & Copilot ctor do NOT trigger catalog scans
        File.WriteAllText(
            Path.Combine(tempPresetDir, "startup_preset.json"),
            """
            {
              "meta": { "name": "启动轻量测试配队" },
              "team": {
                "LEADER": { "name": "masakado", "id": 2, "AR": "ar_andvari_alberich" },
                "SUPPORT": { "name": "masakado", "id": 2 },
                "community": "summoners"
              },
              "support_rule": {
                "filters": [
                  { "field": "character", "op": "eq", "value": "masakado", "variant_id": 2 }
                ]
              },
              "fight": {
                "pos": { "1": [1, 2] },
                "action": { "0": { "char": 1, "action": ["S"] } }
              }
            }
            """);

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        var loadsBefore = Haa.Core.Formation.FormationCatalog.TotalLoadCount;
        var scansBefore = Haa.Core.Formation.FormationCatalog.TotalCardPathScanCount;

        // 1. Homepage startup (MainViewModel construction): MUST load lightweight preset dropdowns with ZERO catalog loads & ZERO card path scans!
        using var vm = new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs);

        var startupLoads = Haa.Core.Formation.FormationCatalog.TotalLoadCount - loadsBefore;
        var startupScans = Haa.Core.Formation.FormationCatalog.TotalCardPathScanCount - scansBefore;

        Assert.Equal(0, vm.SelectedTabIndex);
        Assert.False(vm.IsCopilotInitialized, "MainViewModel startup must not eagerly construct CopilotViewModel");
        Assert.Equal(0L, startupLoads);
        Assert.Equal(0L, startupScans);
        Assert.True(vm.TaskQueue.CombatPresetChoices.Any(c => c.Key == "startup_preset.json"),
            "Homepage TaskQueue dropdown must still load lightweight preset summaries at startup");
        Assert.True(vm.TaskQueue.CombatScriptChoices.Any(c => c.Key == "startup_preset.json"),
            "Homepage TaskQueue combat script dropdown must still load lightweight preset summaries at startup");

        // 2. Accessing vm.Copilot lazily creates CopilotViewModel, while keeping FormationCatalog lazy until tab/catalog activation
        var copilot = vm.Copilot;
        Assert.True(vm.IsCopilotInitialized);
        var ctorCatalogLoaded = copilot.IsCatalogLoaded;
        Assert.False(ctorCatalogLoaded, "CopilotViewModel construction must keep FormationCatalog lazy even when presets exist");
        Assert.Equal(0L, Haa.Core.Formation.FormationCatalog.TotalLoadCount - loadsBefore);
        Assert.Equal(0L, Haa.Core.Formation.FormationCatalog.TotalCardPathScanCount - scansBefore);
        Assert.Equal(1, copilot.Presets.Count);

        // 3. Switching to Copilot tab (SelectedTabIndex = 1) triggers lazy index-backed catalog initialization with ZERO disk scans
        vm.SelectedTabIndex = 1;
        var tabSwitchLoads = Haa.Core.Formation.FormationCatalog.TotalLoadCount - loadsBefore;
        var tabSwitchScans = Haa.Core.Formation.FormationCatalog.TotalCardPathScanCount - scansBefore;

        Assert.True(copilot.IsCatalogLoaded);
        Assert.Equal(1L, tabSwitchLoads);
        Assert.Equal(0L, tabSwitchScans);
        Assert.True(copilot.Catalog.LoadStats.UsedIconIndex);
        Assert.Equal(0, copilot.Catalog.LoadStats.FallbackScans);
        Assert.True(copilot.Catalog.Characters.Count >= 1000);
        Assert.True(copilot.Catalog.ArCards.Count >= 250);
        Assert.True(copilot.CommunityOptions.Count >= 19);

        // Support preview and leader slot resolve full localized metadata once catalog is loaded
        var leaderSlot = copilot.FrontSlots[0];
        Assert.Equal("masakado", leaderSlot.CharacterKey);
        Assert.False(string.IsNullOrWhiteSpace(leaderSlot.CharacterTitle));
        Assert.False(string.IsNullOrWhiteSpace(leaderSlot.ArTitle));

        Console.WriteLine(
            $"    [Metric 3.1/StartupLazy] startupLoads={startupLoads} startupCardScans={startupScans} " +
            $"ctorCopilotCatalogLoaded={ctorCatalogLoaded} tabSwitchLoads={tabSwitchLoads} " +
            $"tabSwitchCardScans={tabSwitchScans} presetChoices={vm.TaskQueue.CombatPresetChoices.Count} " +
            $"communityOptions={copilot.CommunityOptions.Count}");
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("P0_1.FirstBootConfirmation_SuccessCleansUpRollbackBackupAndMarker", () =>
{
    var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-p01-confirm-{Guid.NewGuid():N}");
    var backupDir = Path.Combine(tempRoot, "update", "resource-rollback-20261219-000001");
    Directory.CreateDirectory(Path.Combine(tempRoot, "assets", "resource", "base"));
    Directory.CreateDirectory(Path.Combine(backupDir, "assets"));
    try
    {
        File.WriteAllText(
            Path.Combine(tempRoot, "assets", "interface.json"),
            """{"interface_version":2,"name":"HAA","version":"v1.0.6","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""");
        File.WriteAllText(Path.Combine(tempRoot, "assets", "resource", "base", "pipeline.json"), """{"Startup.Entry":{}}""");
        File.WriteAllText(
            Path.Combine(backupDir, "assets", "interface.json"),
            """{"interface_version":2,"name":"HAA","version":"v1.0.5","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""");
        File.WriteAllText(Path.Combine(backupDir, "filelist.txt"), "HAA.exe\nassets/interface.json\n");

        var updateSvc = new UpdateService(tempRoot, "2.0.0");
        updateSvc.RollbackStore.WriteUnconfirmed(new UnconfirmedResourceUpdateRecord
        {
            BackupDir = backupDir,
            TargetVersion = "v1.0.6",
            PreviousVersion = "v1.0.5",
            HadFilelist = true,
            AppliedAtUtc = DateTimeOffset.UtcNow,
        });
        Assert.True(updateSvc.RollbackStore.HasUnconfirmedUpdate);
        Assert.True(Directory.Exists(backupDir));

        var handedOff = Haa.Wpf.App.ExecutePendingUpdateOrLoadInterface(
            tempRoot,
            smokeUiMode: false,
            updateSvc,
            out var loadedDoc,
            dryRunNoStart: true);

        Assert.False(handedOff);
        Assert.NotNull(loadedDoc);
        Assert.Equal("v1.0.6", loadedDoc!.Version);
        Assert.False(updateSvc.RollbackStore.HasUnconfirmedUpdate, "First-boot success must clear unconfirmed marker");
        Assert.False(Directory.Exists(backupDir), "First-boot success must delete preserved rollback backup directory");
    }
    finally { Cleanup(tempRoot); }
});

testRunner.Add("P0_1.FirstBootRollback_BrokenInterfaceJsonAutoRestoresPreviousWorkingResources", () =>
{
    var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-p01-rollback-{Guid.NewGuid():N}");
    var backupDir = Path.Combine(tempRoot, "update", "resource-rollback-20261219-000002");
    Directory.CreateDirectory(Path.Combine(tempRoot, "assets", "new_dir"));
    Directory.CreateDirectory(Path.Combine(tempRoot, "assets", "resource", "base"));
    Directory.CreateDirectory(Path.Combine(backupDir, "assets", "resource", "base"));
    try
    {
        // Post-apply broken state on disk (interface.json crashes InterfaceLoader.Load())
        File.WriteAllText(Path.Combine(tempRoot, "assets", "interface.json"), "{");
        File.WriteAllText(Path.Combine(tempRoot, "assets", "01_asset.txt"), "broken-v1.0.6");
        File.WriteAllText(Path.Combine(tempRoot, "assets", "new_dir", "added.txt"), "added-in-bad-update");
        File.WriteAllText(Path.Combine(tempRoot, "filelist.txt"), "HAA.exe\nassets/interface.json\nassets/01_asset.txt\nassets/new_dir/added.txt\n");

        // Preserved last-known-good rollback backup
        var goodInterfaceJson = """{"interface_version":2,"name":"HAA","version":"v1.0.5","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""";
        var origFilelist = "HAA.exe\nassets/interface.json\nassets/01_asset.txt\nassets/retired.txt\n";
        File.WriteAllText(Path.Combine(backupDir, "assets", "interface.json"), goodInterfaceJson);
        File.WriteAllText(Path.Combine(backupDir, "assets", "resource", "base", "pipeline.json"), "{}");
        File.WriteAllText(Path.Combine(backupDir, "assets", "01_asset.txt"), "good-v1.0.5");
        File.WriteAllText(Path.Combine(backupDir, "assets", "retired.txt"), "retired-v1.0.5");
        File.WriteAllText(Path.Combine(backupDir, "filelist.txt"), origFilelist);

        var updateSvc = new UpdateService(tempRoot, "2.0.0");
        Directory.CreateDirectory(Path.GetDirectoryName(updateSvc.PendingStore.SuccessMarkerPath)!);
        File.WriteAllText(updateSvc.PendingStore.SuccessMarkerPath, "已安装 RESOURCE 更新包");
        updateSvc.RollbackStore.WriteUnconfirmed(new UnconfirmedResourceUpdateRecord
        {
            BackupDir = backupDir,
            TargetVersion = "v1.0.6",
            PreviousVersion = "v1.0.5",
            CreatedPaths = ["assets/new_dir/added.txt"],
            CreatedDirs = ["assets/new_dir"],
            ReplacedPaths = ["assets/interface.json", "assets/01_asset.txt"],
            DeletedPaths = ["assets/retired.txt"],
            HadFilelist = true,
            AppliedAtUtc = DateTimeOffset.UtcNow,
        });

        var handedOff = Haa.Wpf.App.ExecutePendingUpdateOrLoadInterface(
            tempRoot,
            smokeUiMode: false,
            updateSvc,
            out var loadedDoc,
            dryRunNoStart: true);

        Assert.False(handedOff);
        Assert.NotNull(loadedDoc);
        Assert.Equal("v1.0.5", loadedDoc!.Version);
        Assert.Equal("good-v1.0.5", File.ReadAllText(Path.Combine(tempRoot, "assets", "01_asset.txt")));
        Assert.Equal("retired-v1.0.5", File.ReadAllText(Path.Combine(tempRoot, "assets", "retired.txt")));
        Assert.False(File.Exists(Path.Combine(tempRoot, "assets", "new_dir", "added.txt")));
        Assert.False(Directory.Exists(Path.Combine(tempRoot, "assets", "new_dir")));
        Assert.Equal(origFilelist, File.ReadAllText(Path.Combine(tempRoot, "filelist.txt")));
        Assert.False(updateSvc.RollbackStore.HasUnconfirmedUpdate);
        Assert.False(Directory.Exists(backupDir));

        var resultNotice = updateSvc.PendingStore.ConsumeResult();
        Assert.Contains("自动回滚", resultNotice);
        Assert.Equal("", updateSvc.PendingStore.ConsumeResult());
    }
    finally { Cleanup(tempRoot); }
});

testRunner.AddAsync("P0_1.SettingsViewModel_UnavailableUpdater_FailsClosedWithUpgradePromptAndZeroMutation", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p01-settings-{Guid.NewGuid():N}");
    var feedDir = Path.Combine(tempDir, "feed");
    Directory.CreateDirectory(feedDir);
    Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
    var ifacePath = Path.Combine(tempDir, "assets", "interface.json");
    var bPath = Path.Combine(tempDir, "assets", "B.txt");
    File.WriteAllText(ifacePath, """{"version":"v1.0.5"}""");
    File.WriteAllText(bPath, "old");

    try
    {
        var resZipPath = Path.Combine(feedDir, "HAA-resource-v9.9.9.zip");
        using (var z = System.IO.Compression.ZipFile.Open(resZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("assets/interface.json").Open()))
                sw.Write("""{"interface_version":2,"name":"HAA","version":"v9.9.9","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""");
            using (var sw = new StreamWriter(z.CreateEntry("assets/resource/base/pipeline.json").Open()))
                sw.Write("""{"Startup.Entry":{"next":[]}}""");
            using (var sw = new StreamWriter(z.CreateEntry("assets/B.txt").Open()))
                sw.Write("new");
        }
        var resSha = UpdateService.ComputeSha256Hex(resZipPath);
        var sumsPath = Path.Combine(feedDir, "SHA256SUMS.txt");
        File.WriteAllText(sumsPath, $"{resSha}  HAA-resource-v9.9.9.zip\n");

        var releasesPath = Path.Combine(feedDir, "releases.json");
        var payload = $$"""
        [
          {
            "tag_name": "v2.0.0",
            "draft": false,
            "prerelease": false,
            "body": "Resource update test",
            "assets": [
              { "name": "HAA-resource-v9.9.9.zip", "browser_download_url": "{{new Uri(resZipPath).AbsoluteUri}}", "size": {{new FileInfo(resZipPath).Length}} },
              { "name": "SHA256SUMS.txt", "browser_download_url": "{{new Uri(sumsPath).AbsoluteUri}}", "size": {{new FileInfo(sumsPath).Length}} }
            ]
          }
        ]
        """;
        File.WriteAllText(releasesPath, payload);

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(
            tempDir,
            "2.0.0",
            updaterCapabilityProbe: _ => UpdaterCapabilities.Unavailable);

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs);

        vm.Settings.UpdateFeedUrl = releasesPath;
        vm.Settings.ResourceUpdateFeedUrl = releasesPath;

        await vm.Settings.CheckUpdateAsync(silentIfLatest: false);
        Assert.True(vm.Settings.DownloadResourceUpdateCommand.CanExecute(null));

        var loadedResVerBefore = vm.Settings.ResourceVersion;
        await vm.Settings.DownloadResourceUpdateAsync();

        Assert.Contains("请先升级软件版本或稍后重试", vm.Settings.UpdateStatus);
        Assert.True(dialogs.Toasts.Any(t => t.IsError && t.Message.Contains("请先升级软件版本或稍后重试", StringComparison.Ordinal)));
        Assert.False(vm.Settings.HasPendingUpdate);
        Assert.True(updateSvc.Pending is null);
        Assert.Equal(loadedResVerBefore, vm.Settings.ResourceVersion);
        Assert.Equal("""{"version":"v1.0.5"}""", File.ReadAllText(ifacePath));
        Assert.Equal("old", File.ReadAllText(bPath));
        Assert.Equal(0, Directory.GetFiles(tempDir, "*.tmp", SearchOption.AllDirectories).Length);
    }
    finally { Cleanup(tempDir); }
});

[MethodImpl(MethodImplOptions.NoInlining)]
static List<WeakReference<System.Windows.Media.Imaging.BitmapSource>> AppendDistinct320x180FramesForP11(
    TaskQueueViewModel queue,
    int count,
    List<string> row0ChangedProps)
{
    var refs = new List<WeakReference<System.Windows.Media.Imaging.BitmapSource>>(count);
    for (int i = 0; i < count; i++)
    {
        var frame = CreateModule12PatternFrame(
            320,
            180,
            (byte)((i * 19 + 11) & 0xFF),
            (byte)((i * 37 + 43) & 0xFF),
            (byte)((240 - i * 9) & 0xFF));
        queue.AppendLogOnUiThread(new HaaLogEntry(
            DateTime.Now,
            LogLevel.Success,
            "HAA",
            $"未吸底缩略图步骤 #{i}",
            Thumbnail: frame));

        var added = queue.VisibleLogs[^1];
        if (i == 0)
            added.PropertyChanged += (_, e) => { if (e.PropertyName is not null) row0ChangedProps.Add(e.PropertyName); };
        if (added.Thumbnail is not null)
            refs.Add(new WeakReference<System.Windows.Media.Imaging.BitmapSource>(added.Thumbnail));
    }
    return refs;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static List<WeakReference<MaaImageFrame>> EnqueueImageBurstForP11(TaskQueueViewModel queue, int count, string prefix)
{
    var refs = new List<WeakReference<MaaImageFrame>>(count);
    for (int i = 0; i < count; i++)
    {
        var frame = CreateModule12PatternFrame(
            320,
            180,
            (byte)((i * 13 + 7) & 0xFF),
            (byte)((i * 29 + 31) & 0xFF),
            (byte)((250 - i * 2) & 0xFF));
        refs.Add(new WeakReference<MaaImageFrame>(frame));
        queue.OnRunnerLogEmitted(new HaaLogEntry(
            DateTime.Now,
            LogLevel.Success,
            "HAA",
            $"{prefix} #{i}",
            Thumbnail: frame));
    }
    return refs;
}

testRunner.Add("P1_1.UnpinnedLogView_EvictsVisibleRowThumbnailsSynchronouslyAndPreservesHadThumbnail", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Settings.MaxLogThumbnails = 2;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.TaskQueue.IsLogViewPinnedToBottom = false;

        var row0ChangedProps = new List<string>();
        var thumbRefs = AppendDistinct320x180FramesForP11(vm.TaskQueue, 20, row0ChangedProps);

        // BEFORE returning to bottom: cache AND VisibleLogs live BitmapSource references must both stay <= 2
        Assert.False(vm.TaskQueue.IsLogViewPinnedToBottom);
        Assert.Equal(20, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(2, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(2, vm.TaskQueue.IndexedVisiblePreviewCount);

        var distinctLiveBitmaps = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var row in vm.TaskQueue.VisibleLogs)
        {
            if (row.Thumbnail is not null)
                distinctLiveBitmaps.Add(row.Thumbnail);
        }
        Assert.True(distinctLiveBitmaps.Count <= 2, $"Expected <= 2 distinct live BitmapSource before returning to bottom, got {distinctLiveBitmaps.Count}");
        Assert.Equal(2, distinctLiveBitmaps.Count);
        Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));

        for (int i = 0; i < 18; i++)
        {
            var row = vm.TaskQueue.VisibleLogs[i];
            Assert.True(row.Thumbnail is null, $"Evicted row #{i} must have null Thumbnail while unpinned");
            Assert.False(row.HasThumbnail);
            Assert.True(row.HadThumbnail, $"Evicted row #{i} must keep HadThumbnail=true for scroll anchor stability");
            Assert.True(row.HasEvictedThumbnail);
            Assert.True(row.PreviewId is null);
            Assert.True(row.GetCompressedPreviewJpeg() is null);
            Assert.True(row.GetFullPreviewBitmap() is null);
        }
        for (int i = 18; i < 20; i++)
        {
            var row = vm.TaskQueue.VisibleLogs[i];
            Assert.NotNull(row.Thumbnail);
            Assert.True(row.HasThumbnail);
            Assert.True(row.HadThumbnail);
            Assert.False(row.HasEvictedThumbnail);
            Assert.NotNull(row.PreviewId);
            Assert.NotNull(row.GetFullPreviewBitmap());
        }

        Assert.True(row0ChangedProps.Contains(nameof(LogItemViewModel.Thumbnail)));
        Assert.True(row0ChangedProps.Contains(nameof(LogItemViewModel.HasThumbnail)));
        Assert.True(row0ChangedProps.Contains(nameof(LogItemViewModel.HasEvictedThumbnail)));

        // Evicted BitmapSources must be unreferenced and GC-collectible BEFORE returning to bottom
        Assert.Equal(20, thumbRefs.Count);
        for (int gcPass = 0; gcPass < 3; gcPass++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        int evictedAlive = 0;
        for (int i = 0; i < 18; i++)
        {
            if (thumbRefs[i].TryGetTarget(out _))
                evictedAlive++;
        }
        Assert.Equal(0, evictedAlive, $"Expected 0 live evicted BitmapSource refs before returning to bottom, found {evictedAlive}");
        Assert.True(thumbRefs[18].TryGetTarget(out _));
        Assert.True(thumbRefs[19].TryGetTarget(out _));

        // After returning to bottom: stays <= 2 and retains HadThumbnail on evicted rows
        vm.TaskQueue.IsLogViewPinnedToBottom = true;
        Assert.Equal(2, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(2, vm.TaskQueue.IndexedVisiblePreviewCount);
        var distinctAfterRepin = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var row in vm.TaskQueue.VisibleLogs)
        {
            if (row.Thumbnail is not null)
                distinctAfterRepin.Add(row.Thumbnail);
        }
        Assert.True(distinctAfterRepin.Count <= 2);
        Assert.Equal(2, distinctAfterRepin.Count);
        Assert.True(vm.TaskQueue.VisibleLogs[0].HadThumbnail && vm.TaskQueue.VisibleLogs[0].Thumbnail is null);

        // Cap shrink while unpinned & ClearLogs synchronously clear remaining bitmaps and index
        vm.TaskQueue.IsLogViewPinnedToBottom = false;
        vm.Settings.MaxLogThumbnails = 1;
        Assert.Equal(1, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(1, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.Equal(1, vm.TaskQueue.VisibleLogs.Count(l => l.Thumbnail is not null));
        Assert.True(vm.TaskQueue.VisibleLogs[18].Thumbnail is null && vm.TaskQueue.VisibleLogs[18].HadThumbnail);
        Assert.NotNull(vm.TaskQueue.VisibleLogs[19].Thumbnail);

        var lastSurvivor = vm.TaskQueue.VisibleLogs[19];
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(0, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.True(lastSurvivor.Thumbnail is null);

        Console.WriteLine($"    [Metric P1-1/UnpinnedEvict] cacheCountBeforeRepin=2 distinctBitmapsBeforeRepin={distinctLiveBitmaps.Count} evictedAliveAfterGc={evictedAlive}/18 distinctAfterRepin={distinctAfterRepin.Count}");
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("P1_1.PendingDispatchQueue_BackpressureDropsExcessImagesWhilePreservingAllText", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p11-backpressure-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");
        var dispatcher = new ManualQueueDispatcher();

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, dispatcher, dialogs);

        vm.Settings.MaxLogThumbnails = 40;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.ShowDetailedLogs = true;
        vm.TaskQueue.ClearLogsCommand.Execute(null);

        // Case A: 100-frame burst while UI dispatcher is paused -> congested budget drops excess frames first, 0 lost text
        dispatcher.IsPaused = true;
        var burstRefs = EnqueueImageBurstForP11(vm.TaskQueue, 100, "背压文本");

        Assert.Equal(100, vm.TaskQueue.PendingLogCount);
        Assert.True(
            vm.TaskQueue.PendingImageFrameCount <= TaskQueueViewModel.CongestedPendingImageFrames,
            $"Pending image frames ({vm.TaskQueue.PendingImageFrameCount}) exceeded congested budget ({TaskQueueViewModel.CongestedPendingImageFrames})");
        Assert.Equal(TaskQueueViewModel.CongestedPendingImageFrames, vm.TaskQueue.PendingImageFrameCount);
        Assert.Equal(100L - TaskQueueViewModel.CongestedPendingImageFrames, vm.TaskQueue.DroppedPendingImageCount);

        // Dropped raw MaaImageFrame buffers must be GC-collectible BEFORE UI flush even runs
        for (int gcPass = 0; gcPass < 3; gcPass++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        int droppedFramesAlive = 0;
        for (int i = 0; i < 100 - TaskQueueViewModel.CongestedPendingImageFrames; i++)
        {
            if (burstRefs[i].TryGetTarget(out _))
                droppedFramesAlive++;
        }
        Assert.Equal(0, droppedFramesAlive, $"Expected 0 live dropped MaaImageFrame refs while paused, found {droppedFramesAlive}");

        // Flush on UI thread: 100% of text records preserved (0 lost), only budgeted newest frames encoded off-UI-thread
        dispatcher.FlushAll();
        Assert.Equal(0, vm.TaskQueue.PendingLogCount);
        Assert.Equal(0, vm.TaskQueue.PendingImageFrameCount);
        Assert.Equal(100, vm.TaskQueue.VisibleLogs.Count);
        for (int i = 0; i < 100; i++)
            Assert.Equal($"背压文本 #{i}", vm.TaskQueue.VisibleLogs[i].Message);

        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        dispatcher.FlushAll();

        Assert.Equal(TaskQueueViewModel.CongestedPendingImageFrames, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(TaskQueueViewModel.CongestedPendingImageFrames, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        for (int i = 0; i < 100 - TaskQueueViewModel.CongestedPendingImageFrames; i++)
        {
            Assert.True(vm.TaskQueue.VisibleLogs[i].Thumbnail is null);
            Assert.False(vm.TaskQueue.VisibleLogs[i].HadThumbnail);
        }
        for (int i = 100 - TaskQueueViewModel.CongestedPendingImageFrames; i < 100; i++)
        {
            Assert.NotNull(vm.TaskQueue.VisibleLogs[i].Thumbnail);
            Assert.True(vm.TaskQueue.VisibleLogs[i].HadThumbnail);
            AssertValidJpegSoiEoi(vm.TaskQueue.VisibleLogs[i].GetCompressedPreviewJpeg()!, $"bp-survivor-{i}");
        }

        // Case B: Small cap (MaxLogThumbnails = 2) caps pending frames at 2 even below congestion threshold
        dispatcher.IsPaused = false;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.Settings.MaxLogThumbnails = 2;
        dispatcher.IsPaused = true;
        _ = EnqueueImageBurstForP11(vm.TaskQueue, 20, "小上限背压");

        Assert.Equal(20, vm.TaskQueue.PendingLogCount);
        Assert.Equal(2, vm.TaskQueue.PendingImageFrameCount);
        dispatcher.FlushAll();
        Assert.Equal(20, vm.TaskQueue.VisibleLogs.Count);
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        dispatcher.FlushAll();
        Assert.Equal(2, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        for (int i = 0; i < 20; i++)
            Assert.Equal($"小上限背压 #{i}", vm.TaskQueue.VisibleLogs[i].Message);

        // Case C: MaxLogThumbnails = 0 strips 100% of pending images while keeping 100% of text
        dispatcher.IsPaused = false;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.Settings.MaxLogThumbnails = 0;
        dispatcher.IsPaused = true;
        _ = EnqueueImageBurstForP11(vm.TaskQueue, 10, "零上限背压");

        Assert.Equal(10, vm.TaskQueue.PendingLogCount);
        Assert.Equal(0, vm.TaskQueue.PendingImageFrameCount);
        dispatcher.FlushAll();
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        dispatcher.FlushAll();
        Assert.Equal(10, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));

        Console.WriteLine($"    [Metric P1-1/Backpressure] burstTextPreserved=100/100 pendingImagesCapped={TaskQueueViewModel.CongestedPendingImageFrames} droppedFramesAliveWhilePaused={droppedFramesAlive} smallCapPending=2 zeroCapPending=0");
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("P1_1.FlushPendingLogs_OffloadsDownscaleAndJpegEncodingOffUiThread_With8x1080pBenchmark", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p11-offload-bench-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");
        var dispatcher = new ManualQueueDispatcher();

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, dispatcher, dialogs);

        vm.Settings.MaxLogThumbnails = 40;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.ShowDetailedLogs = true;

        var frames1080p = new MaaImageFrame[TaskQueueViewModel.MaxPendingImageFrames];
        for (int i = 0; i < frames1080p.Length; i++)
        {
            frames1080p[i] = CreateModule12PatternFrame(
                1920,
                1080,
                (byte)((i * 23 + 17) & 0xFF),
                (byte)((i * 41 + 59) & 0xFF),
                (byte)((230 - i * 19) & 0xFF));
        }

        // Baseline: synchronous UI-thread encoding of 8 full 1080p frames
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        var baselineSw = Stopwatch.StartNew();
        for (int i = 0; i < frames1080p.Length; i++)
        {
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
                DateTime.Now,
                LogLevel.Success,
                "HAA",
                $"基线同步1080p #{i}",
                Thumbnail: frames1080p[i]));
        }
        baselineSw.Stop();
        Assert.Equal(frames1080p.Length, vm.TaskQueue.PreviewCacheCount);

        // Post-fix: FlushPendingLogs offloads downscaling and JPEG encoding off the UI dispatcher thread
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        var uiThreadId = Environment.CurrentManagedThreadId;
        var encodeThreadIds = new ConcurrentBag<int>();
        vm.TaskQueue.PreviewEncodeThreadObserver = threadId => encodeThreadIds.Add(threadId);

        dispatcher.IsPaused = true;
        for (int i = 0; i < frames1080p.Length; i++)
        {
            vm.TaskQueue.OnRunnerLogEmitted(new HaaLogEntry(
                DateTime.Now,
                LogLevel.Success,
                "HAA",
                $"异步卸载1080p #{i}",
                Thumbnail: frames1080p[i]));
        }
        Assert.Equal(frames1080p.Length, vm.TaskQueue.PendingImageFrameCount);

        var postFixFlushSw = Stopwatch.StartNew();
        dispatcher.FlushAll();
        postFixFlushSw.Stop();

        // Text records are appended immediately on the UI thread; encoding MUST NOT run on the UI thread
        Assert.Equal(frames1080p.Length, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(0, encodeThreadIds.Count(tid => tid == uiThreadId));

        // Preview command before encoding finishes must safely no-op without throwing
        vm.TaskQueue.PreviewLogScreenshotCommand.Execute(vm.TaskQueue.VisibleLogs[0]);

        // Drain background worker and apply completed previews on the UI dispatcher
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        dispatcher.FlushAll();

        Assert.Equal(frames1080p.Length, encodeThreadIds.Count);
        Assert.Equal(0, encodeThreadIds.Count(tid => tid == uiThreadId));
        Assert.Equal(frames1080p.Length, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(frames1080p.Length, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        for (int i = 0; i < frames1080p.Length; i++)
        {
            var row = vm.TaskQueue.VisibleLogs[i];
            Assert.NotNull(row.Thumbnail);
            Assert.True(row.Thumbnail!.IsFrozen);
            Assert.Equal(320, row.Thumbnail.PixelWidth);
            Assert.Equal(180, row.Thumbnail.PixelHeight);
            AssertValidJpegSoiEoi(row.GetCompressedPreviewJpeg()!, $"offload-1080p-{i}");
        }

        Console.WriteLine(
            $"    [Metric P1-1/OffloadPreview] baselineSync8x1080pMs={baselineSw.Elapsed.TotalMilliseconds:F2} " +
            $"postFixUiFlush8x1080pMs={postFixFlushSw.Elapsed.TotalMilliseconds:F2} " +
            $"encodedOffUi={encodeThreadIds.Count}/{frames1080p.Length}");
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("P1_1.BackgroundPreviewWorker_DiscardsStaleResultsOnClearAndCapShrink", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p11-offload-edges-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");
        var dispatcher = new ManualQueueDispatcher();

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, dispatcher, dialogs);

        vm.Settings.MaxLogThumbnails = 10;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.ShowDetailedLogs = true;

        // 1. ClearLogs before background callbacks apply must discard stale results
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        dispatcher.IsPaused = true;
        _ = EnqueueImageBurstForP11(vm.TaskQueue, 4, "清空丢弃");
        dispatcher.FlushAll();
        Assert.Equal(4, vm.TaskQueue.VisibleLogs.Count);

        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        dispatcher.FlushAll();

        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(0, vm.TaskQueue.IndexedVisiblePreviewCount);

        // 2. MaxLogThumbnails dropping to 0 while previews are queued drops all incoming previews cleanly
        _ = EnqueueImageBurstForP11(vm.TaskQueue, 4, "归零丢弃");
        dispatcher.FlushAll();
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        vm.Settings.MaxLogThumbnails = 0;
        dispatcher.FlushAll();

        Assert.Equal(4, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(0, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));

        // 3. MaxLogThumbnails shrinking to 2 while previews are queued evicts older previews cleanly
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.Settings.MaxLogThumbnails = 10;
        _ = EnqueueImageBurstForP11(vm.TaskQueue, 6, "缩容驱逐");
        dispatcher.FlushAll();
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        vm.Settings.MaxLogThumbnails = 2;
        dispatcher.FlushAll();

        Assert.Equal(6, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(2, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(2, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        for (int i = 0; i < 4; i++)
            Assert.True(vm.TaskQueue.VisibleLogs[i].Thumbnail is null);
        for (int i = 4; i < 6; i++)
            Assert.NotNull(vm.TaskQueue.VisibleLogs[i].Thumbnail);
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("P1_1.PinnedLogAppend_AvoidsPerAppendThumbnailScansAndPreservesEviction", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        const int thumbCap = 20;
        const int totalLogs = 2000;
        const int thumbInterval = 20; // 100 thumbnail logs + 1,900 plain-text logs
        vm.Settings.MaxLogThumbnails = thumbCap;
        vm.TaskQueue.ShowDetailedLogs = false;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.True(vm.TaskQueue.IsLogViewPinnedToBottom);

        var thumbFrame = CreateModule12PatternFrame(16, 9, 40, 120, 200);
        var mixedSw = Stopwatch.StartNew();
        for (int i = 0; i < totalLogs; i++)
        {
            bool withThumb = (i % thumbInterval) == 0;
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
                DateTime.Now,
                LogLevel.Success,
                "HAA",
                $"固定底部日志 #{i}",
                Thumbnail: withThumb ? thumbFrame : null));

            Assert.True(
                vm.TaskQueue.PreviewCacheCount <= thumbCap,
                $"PreviewCacheCount exceeded cap ({thumbCap}) at #{i}: {vm.TaskQueue.PreviewCacheCount}");
            Assert.True(
                vm.TaskQueue.IndexedVisiblePreviewCount <= thumbCap,
                $"IndexedVisiblePreviewCount exceeded cap ({thumbCap}) at #{i}: {vm.TaskQueue.IndexedVisiblePreviewCount}");
        }
        mixedSw.Stop();

        Assert.Equal(totalLogs, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(thumbCap, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(thumbCap, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.Equal(thumbCap, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));

        int evictedCount = 0;
        int activeCount = 0;
        for (int i = 0; i < totalLogs; i++)
        {
            var row = vm.TaskQueue.VisibleLogs[i];
            bool hadThumb = (i % thumbInterval) == 0;
            if (!hadThumb)
            {
                Assert.False(row.HasThumbnail);
                Assert.False(row.HadThumbnail);
                Assert.False(row.HasEvictedThumbnail);
                Assert.True(row.PreviewId is null);
            }
            else if (i < totalLogs - thumbCap * thumbInterval)
            {
                evictedCount++;
                Assert.False(row.HasThumbnail, $"Expected evicted row #{i} to have HasThumbnail=false");
                Assert.True(row.HadThumbnail, $"Expected evicted row #{i} to preserve HadThumbnail=true");
                Assert.True(row.HasEvictedThumbnail, $"Expected evicted row #{i} to report HasEvictedThumbnail=true");
                Assert.True(row.PreviewId is null, $"Expected evicted row #{i} to clear PreviewId");
            }
            else
            {
                activeCount++;
                Assert.True(row.HasThumbnail, $"Expected surviving row #{i} to keep HasThumbnail=true");
                Assert.True(row.HadThumbnail);
                Assert.False(row.HasEvictedThumbnail);
                Assert.NotNull(row.PreviewId);
            }
        }
        Assert.Equal((totalLogs / thumbInterval) - thumbCap, evictedCount);
        Assert.Equal(thumbCap, activeCount);

        // Edge case 1: Filtered-out Info entry with thumbnail (ShowDetailedLogs == false) still evicts oldest visible thumbnail in O(1)
        var oldestSurviving = vm.TaskQueue.VisibleLogs[totalLogs - thumbCap * thumbInterval];
        Assert.True(oldestSurviving.HasThumbnail);
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
            DateTime.Now,
            LogLevel.Info,
            "Agent",
            "隐藏详细截图日志",
            Thumbnail: thumbFrame));
        Assert.Equal(totalLogs, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(thumbCap, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(thumbCap - 1, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.Equal(thumbCap - 1, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        Assert.False(oldestSurviving.HasThumbnail);
        Assert.True(oldestSurviving.HasEvictedThumbnail);
        Assert.True(oldestSurviving.PreviewId is null);

        // Edge case 2: Compacted row replacing an older PreviewId with a newer thumbnail keeps _visibleLogByPreviewId synchronized
        vm.TaskQueue.CompactLogs = true;
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "合并缩略图步骤", Thumbnail: thumbFrame));
        var compactedRow = vm.TaskQueue.VisibleLogs[^1];
        var firstPreviewId = compactedRow.PreviewId;
        Assert.NotNull(firstPreviewId);
        Assert.True(compactedRow.HasThumbnail);

        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "合并缩略图步骤", Thumbnail: thumbFrame));
        Assert.Equal(2, compactedRow.RepeatCount);
        Assert.NotNull(compactedRow.PreviewId);
        Assert.True(compactedRow.PreviewId != firstPreviewId, "Compacted row should update PreviewId to the newer thumbnail");
        var visibleThumbCount = vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail);
        Assert.True(visibleThumbCount <= thumbCap);
        Assert.Equal(visibleThumbCount, vm.TaskQueue.IndexedVisiblePreviewCount);

        // Performance regression check: at full 2,000-row cap with active thumbnails, pinned plain-text appends
        // must not perform per-append O(N) VisibleLogs scans or List<int> allocations.
        const int benchCount = 950;
        var plainRepeatEntry = new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "合并缩略图步骤");
        vm.TaskQueue.IsLogViewPinnedToBottom = false;
        vm.TaskQueue.AppendLogOnUiThread(plainRepeatEntry);
        vm.TaskQueue.IsLogViewPinnedToBottom = true;
        vm.TaskQueue.AppendLogOnUiThread(plainRepeatEntry);

        vm.TaskQueue.IsLogViewPinnedToBottom = false;
        long unpinnedAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var unpinnedSw = Stopwatch.StartNew();
        for (int i = 0; i < benchCount; i++)
            vm.TaskQueue.AppendLogOnUiThread(plainRepeatEntry);
        unpinnedSw.Stop();
        long unpinnedAlloc = GC.GetAllocatedBytesForCurrentThread() - unpinnedAllocBefore;

        vm.TaskQueue.IsLogViewPinnedToBottom = true;
        long pinnedAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var pinnedSw = Stopwatch.StartNew();
        for (int i = 0; i < benchCount; i++)
            vm.TaskQueue.AppendLogOnUiThread(plainRepeatEntry);
        pinnedSw.Stop();
        long pinnedAlloc = GC.GetAllocatedBytesForCurrentThread() - pinnedAllocBefore;

        long pinnedExtraAlloc = pinnedAlloc - unpinnedAlloc;
        Assert.True(
            pinnedExtraAlloc < 64 * 1024,
            $"Pinned plain-text appends allocated {pinnedExtraAlloc} more bytes than unpinned (pinned={pinnedAlloc}, unpinned={unpinnedAlloc}); suspected per-append TrimOldThumbnails scan.");
        Assert.True(
            pinnedSw.ElapsedMilliseconds < 250,
            $"Pinned plain-text appends ({benchCount}) took {pinnedSw.ElapsedMilliseconds} ms (unpinned={unpinnedSw.ElapsedMilliseconds} ms); suspected per-append O(N) scan.");

        // Edge case 3: MaxLogThumbnails == 0 clears all cached and visible thumbnails and keeps them at 0
        vm.Settings.MaxLogThumbnails = 0;
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "零上限固定日志", Thumbnail: thumbFrame));
        Assert.Equal(0, vm.TaskQueue.PreviewCacheCount);
        Assert.Equal(0, vm.TaskQueue.IndexedVisiblePreviewCount);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail));
        var zeroCapCompactedRow = vm.TaskQueue.VisibleLogs.Last(l => l.Message == "合并缩略图步骤");
        Assert.True(zeroCapCompactedRow.HasEvictedThumbnail);

        Console.WriteLine($"    [Metric P1-1/PinnedAppend] mixed2000Ms={mixedSw.ElapsedMilliseconds}ms pinned{benchCount}Ms={pinnedSw.ElapsedMilliseconds}ms unpinned{benchCount}Ms={unpinnedSw.ElapsedMilliseconds}ms pinnedAlloc={pinnedAlloc}B unpinnedAlloc={unpinnedAlloc}B");
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("Regression.MaxLogThumbnails200_80LogsAndTaskCompletion_RetainsAll80ThumbnailsWithoutEviction", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-thumb200-reg-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");
        var dispatcher = new ManualQueueDispatcher();

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, dispatcher, dialogs);

        vm.Settings.MaxLogThumbnails = 200;
        vm.TaskQueue.ShowDetailedLogs = false;
        vm.TaskQueue.CompactLogs = true;
        vm.TaskQueue.ClearLogsCommand.Execute(null);

        // Part 1: 80 visible thumbnail logs + 220 hidden Info runner logs + task completion -> 100% of 80 retained
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：体力作战", IsSectionDivider: true));
        for (int i = 0; i < 80; i++)
        {
            var stepFrame = CreateModule12PatternFrame(320, 180, (byte)(i * 3), (byte)(255 - i * 2), 120);
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
                DateTime.Now,
                LogLevel.Success,
                "Agent",
                $"同步截图步骤 #{i + 1}",
                Thumbnail: stepFrame));

            // Hidden Info runner logs emitted during combat must not steal MaxLogThumbnails slots when ShowDetailedLogs=false
            for (int j = 0; j < 3; j++)
            {
                vm.TaskQueue.OnRunnerLogEmitted(new HaaLogEntry(
                    DateTime.Now,
                    LogLevel.Info,
                    "Agent",
                    $"详细过程 #{i}-{j}",
                    Thumbnail: stepFrame));
            }
        }
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(
            DateTime.Now,
            LogLevel.Success,
            "HAA",
            "完成任务：体力作战",
            DurationText: "用时 0h 1m 20s",
            Thumbnail: CreateModule12PatternFrame(320, 180, 200, 100, 50)));
        dispatcher.FlushAll();
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        dispatcher.FlushAll();

        var stepRows = vm.TaskQueue.VisibleLogs.Where(l => l.Message.StartsWith("同步截图步骤 #", StringComparison.Ordinal)).ToList();
        Assert.Equal(80, stepRows.Count);
        for (int i = 0; i < 80; i++)
        {
            Assert.True(stepRows[i].HasThumbnail, $"Row #{i + 1} lost thumbnail prematurely");
            Assert.False(stepRows[i].HasEvictedThumbnail, $"Row #{i + 1} was falsely marked evicted");
            Assert.NotNull(stepRows[i].Thumbnail);
            AssertValidJpegSoiEoi(stepRows[i].GetCompressedPreviewJpeg()!, $"thumb200-sync-{i + 1}");
        }

        // Part 2: 80 async runner logs emitted in realistic batches (10 x 8) with background encoding -> 100% retained
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.TaskQueue.OnRunnerLogEmitted(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：经验本", IsSectionDivider: true));
        for (int batch = 0; batch < 10; batch++)
        {
            for (int k = 0; k < 8; k++)
            {
                var idx = batch * 8 + k;
                var frame = CreateModule12PatternFrame(320, 180, (byte)(idx * 3), 90, (byte)(240 - idx));
                vm.TaskQueue.OnRunnerLogEmitted(new HaaLogEntry(
                    DateTime.Now,
                    LogLevel.Success,
                    "Agent",
                    $"异步截图步骤 #{idx + 1}",
                    Thumbnail: frame));
            }
            dispatcher.FlushAll();
        }
        vm.TaskQueue.OnRunnerLogEmitted(new HaaLogEntry(
            DateTime.Now,
            LogLevel.Success,
            "HAA",
            "完成任务：经验本",
            DurationText: "用时 0h 2m 0s",
            Thumbnail: CreateModule12PatternFrame(320, 180, 10, 200, 30)));
        dispatcher.FlushAll();
        await vm.TaskQueue.WaitForPendingPreviewEncodesAsync();
        dispatcher.FlushAll();

        var asyncRows = vm.TaskQueue.VisibleLogs.Where(l => l.Message.StartsWith("异步截图步骤 #", StringComparison.Ordinal)).ToList();
        Assert.Equal(80, asyncRows.Count);
        for (int i = 0; i < 80; i++)
        {
            Assert.True(asyncRows[i].HasThumbnail, $"Async row #{i + 1} lost thumbnail prematurely");
            Assert.False(asyncRows[i].HasEvictedThumbnail, $"Async row #{i + 1} was falsely marked evicted");
            Assert.NotNull(asyncRows[i].Thumbnail);
            AssertValidJpegSoiEoi(asyncRows[i].GetCompressedPreviewJpeg()!, $"thumb200-async-{i + 1}");
        }
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("P1_4.MainViewModel_SaveFailedShowsUnsavedWarning_AndRetrySaveConfigCommandRecovers", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p14-configsnap-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var options = new ConfigStoreOptions
        {
            DebounceDelay = TimeSpan.FromMilliseconds(20),
            InitialRetryDelay = TimeSpan.FromMilliseconds(30),
            MaxRetryDelay = TimeSpan.FromMilliseconds(60),
            MaxRetryAttempts = 2,
            ErrorNotificationInterval = TimeSpan.FromSeconds(5),
            DisposeFlushTimeout = TimeSpan.FromSeconds(3)
        };

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, options);
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using (var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs))
        {
            var profile = configStore.Current.GetActiveProfile();
            profile.Connection.Address = "127.0.0.1:p14-init";
            configStore.SaveImmediate();

            Assert.False(vm.HasUnsavedConfigChanges);
            Assert.Equal("", vm.ConfigSaveErrorMessage);

            var changedProps = new List<string>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changedProps.Add(e.PropertyName); };

            using (var locker = new FileStream(configStore.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                profile.Connection.Address = "127.0.0.1:p14-retried";
                configStore.ScheduleSave();

                var flushedWhileLocked = await configStore.WaitForFlushAsync(TimeSpan.FromSeconds(5));
                Assert.False(flushedWhileLocked, "Write must fail while haa.json is locked.");
                Assert.True(configStore.HasUnsavedChanges);
                Assert.True(vm.HasUnsavedConfigChanges, "MainViewModel must expose HasUnsavedConfigChanges=true on SaveFailed.");
                Assert.False(string.IsNullOrWhiteSpace(vm.ConfigSaveErrorMessage), "ConfigSaveErrorMessage must be populated on SaveFailed.");
                Assert.True(changedProps.Contains(nameof(MainViewModel.HasUnsavedConfigChanges)));
                Assert.True(changedProps.Contains(nameof(MainViewModel.ConfigSaveErrorMessage)));

                // Clicking Retry while still locked must NOT throw and must retain the warning state.
                vm.RetrySaveConfigCommand.Execute(null);
                Assert.True(vm.HasUnsavedConfigChanges);
                Assert.False(string.IsNullOrWhiteSpace(vm.ConfigSaveErrorMessage));
            }

            // Lock released -> one-click RetrySaveConfigCommand persists latest value and clears warning.
            vm.RetrySaveConfigCommand.Execute(null);
            Assert.False(vm.HasUnsavedConfigChanges, "HasUnsavedConfigChanges must clear after RetrySaveConfigCommand succeeds.");
            Assert.Equal("", vm.ConfigSaveErrorMessage);
            Assert.False(configStore.HasUnsavedChanges);
            Assert.Equal(configStore.LatestRevision, configStore.FlushedRevision);
        }

        using var reloaded = new ConfigStore(tempDir, interfaceDoc);
        Assert.False(reloaded.LoadedFromBackup);
        Assert.Equal("127.0.0.1:p14-retried", reloaded.Current.GetActiveProfile().Connection.Address);
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("P1_3.SettingsViewModel_DefersUncoveredResourceHotfixDuringFullPending_SurfacesWithAutoCheckFalseAndAutoClears", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p13-wpf-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(tempDir, "assets", "resource", "base"));
    Directory.CreateDirectory(Path.Combine(tempDir, "updater"));
    File.WriteAllText(Path.Combine(tempDir, "updater", "HAA.Updater.exe"), "capable-stub");
    try
    {
        static string MakeInterfaceJson(string ver) =>
            $$"""{"interface_version":2,"name":"HAA","version":"{{ver}}","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry","default_check":true}]}""";

        File.WriteAllText(Path.Combine(tempDir, "assets", "interface.json"), MakeInterfaceJson("v1.0.5"));
        File.WriteAllText(Path.Combine(tempDir, "assets", "resource", "base", "pipeline.json"), """{"Startup.Entry":{"next":[]}}""");

        // Build full software v2.2.0 (covering resource v1.0.6) and uncovered resource hotfix v1.0.7
        var fullZipPath = Path.Combine(tempDir, "HAA-2.2.0-win-x64.zip");
        using (var z = System.IO.Compression.ZipFile.Open(fullZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("HAA/HAA.exe").Open())) sw.Write("fake-haa-exe-220");
            using (var sw = new StreamWriter(z.CreateEntry("HAA/filelist.txt").Open())) sw.Write("HAA.exe\nassets/interface.json\n");
            using (var sw = new StreamWriter(z.CreateEntry("HAA/assets/interface.json").Open())) sw.Write(MakeInterfaceJson("v1.0.6"));
        }
        var fullBytes = File.ReadAllBytes(fullZipPath);
        var fullSha = UpdateService.ComputeSha256Hex(fullZipPath);

        var resZipPath = Path.Combine(tempDir, "HAA-resource-v1.0.7.zip");
        using (var z = System.IO.Compression.ZipFile.Open(resZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("assets/interface.json").Open())) sw.Write(MakeInterfaceJson("v1.0.7"));
            using (var sw = new StreamWriter(z.CreateEntry("assets/resource/base/pipeline.json").Open())) sw.Write("""{"Startup.Entry":{"next":["Hotfix"]}}""");
        }
        var resBytes = File.ReadAllBytes(resZipPath);
        var resSha = UpdateService.ComputeSha256Hex(resZipPath);

        const string feedUrl = UpdatePreferences.DefaultGitHubFeedUrl;
        const string sumsHotfixUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.2.1/SHA256SUMS.txt";
        const string sumsFullUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.2.0/SHA256SUMS.txt";
        const string fullUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.2.0/HAA-2.2.0-win-x64.zip";
        const string resHotfixUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.2.1/HAA-resource-v1.0.7.zip";
        const string resBundledUrl = "https://github.com/SokkouSato/HAA/releases/download/v2.2.0/HAA-resource-v1.0.6.zip";

        var sumsHotfixText = $"{resSha}  HAA-resource-v1.0.7.zip\n";
        var sumsFullText = $"{fullSha}  HAA-2.2.0-win-x64.zip\n{new string('a', 64)}  HAA-resource-v1.0.6.zip\n";
        var releasesJson = $$"""
        [
          {
            "tag_name": "v2.2.1",
            "draft": false,
            "prerelease": false,
            "body": "紧急资源热修 v1.0.7",
            "assets": [
              { "name": "HAA-resource-v1.0.7.zip", "browser_download_url": "{{resHotfixUrl}}", "size": {{resBytes.Length}} },
              { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsHotfixUrl}}", "size": {{sumsHotfixText.Length}} }
            ]
          },
          {
            "tag_name": "v2.2.0",
            "draft": false,
            "prerelease": false,
            "body": "软件更新 2.2.0（含资源 v1.0.6）",
            "assets": [
              { "name": "HAA-2.2.0-win-x64.zip", "browser_download_url": "{{fullUrl}}", "size": {{fullBytes.Length}} },
              { "name": "HAA-resource-v1.0.6.zip", "browser_download_url": "{{resBundledUrl}}", "size": 1024 },
              { "name": "SHA256SUMS.txt", "browser_download_url": "{{sumsFullUrl}}", "size": {{sumsFullText.Length}} }
            ]
          }
        ]
        """;

        var hits = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var routes = new Dictionary<string, (HttpStatusCode Status, byte[] Body, string MediaType)>(StringComparer.OrdinalIgnoreCase)
        {
            [feedUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(releasesJson), "application/json"),
            [sumsHotfixUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsHotfixText), "text/plain"),
            [sumsFullUrl] = (HttpStatusCode.OK, Encoding.UTF8.GetBytes(sumsFullText), "text/plain"),
            [fullUrl] = (HttpStatusCode.OK, fullBytes, "application/zip"),
            [resHotfixUrl] = (HttpStatusCode.OK, resBytes, "application/zip"),
        };

        using var http = new HttpClient(new InlineRouteHttpHandler(url =>
        {
            hits.AddOrUpdate(url, 1, (_, prev) => prev + 1);
            return routes.TryGetValue(url, out var r) ? r : (HttpStatusCode.NotFound, [], "text/plain");
        }));

        var doc105 = new InterfaceLoader().Load(Path.Combine(tempDir, "assets"), "zh_cn", bypassCache: true);
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, doc105, TimeSpan.FromMilliseconds(20));
        configStore.Current.Update.AutoCheck = false;
        configStore.Current.Update.AutoDownload = true;
        configStore.SaveImmediate();

        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(
            tempDir,
            "2.0.0",
            http,
            updaterCapabilityProbe: _ => new UpdaterCapabilities(true, "0.3.0", ["full", "ota", "resource"], true));

        // 1. Software full (2.2.0, covers v1.0.6) + newer uncovered resource hotfix (v1.0.7):
        //    Auto-download MUST download software ONLY (resourceDownloads == 0), persist hint, and surface deferred notice!
        using (var vm = new MainViewModel(
            tempDir, configStore, doc105, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs))
        {
            vm.Settings.UpdateFeedUrl = feedUrl;
            vm.Settings.ResourceUpdateFeedUrl = "";
            vm.Settings.AutoDownloadUpdates = true;

            await vm.Settings.CheckUpdateAsync(silentIfLatest: false);

            Assert.Equal(1, hits.GetValueOrDefault(fullUrl));
            Assert.Equal(0, hits.GetValueOrDefault(resHotfixUrl));
            Assert.False(vm.Settings.LastResourceCoveredBySoftwareFullPackage);
            Assert.NotNull(updateSvc.Pending);
            Assert.Equal("full", updateSvc.Pending!.PackageType);
            Assert.Equal("2.2.0", updateSvc.Pending.TargetVersion);
            Assert.True(vm.Settings.HasDeferredResourceHotfix);
            Assert.Equal("v1.0.7", vm.Settings.DeferredResourceHotfix!.ResourceVersion);
            Assert.Contains("v1.0.7", vm.Settings.DeferredResourceHotfixNotice);
            Assert.Contains("v1.0.7", vm.Settings.UpdateStatus);
            Assert.Contains("v1.0.7", vm.UpdateBannerText);

            var hintStore = new ResourceHotfixHintStore(tempDir);
            Assert.True(File.Exists(hintStore.HintFilePath));
            Assert.Equal("v1.0.7", hintStore.Load()!.ResourceVersion);

            // Even manual DownloadResourceUpdateAsync while full is pending must skip downloading resource ZIP
            await vm.Settings.DownloadResourceUpdateAsync();
            Assert.Equal(0, hits.GetValueOrDefault(resHotfixUrl));
            Assert.True(vm.Settings.HasDeferredResourceHotfix);
        }

        // 2. Simulate reboot after software update succeeded (Pending == null, AutoCheckUpdates == false, installed resource == v1.0.6 < v1.0.7)
        updateSvc.PendingStore.Clear();
        File.WriteAllText(Path.Combine(tempDir, "assets", "interface.json"), MakeInterfaceJson("v1.0.6"));
        var doc106 = new InterfaceLoader().Load(Path.Combine(tempDir, "assets"), "zh_cn", bypassCache: true);
        using (var cfgReboot = new ConfigStore(tempDir, doc106, TimeSpan.FromMilliseconds(20)))
        {
            cfgReboot.Current.Update.AutoCheck = false;
            var updateSvcReboot = new UpdateService(tempDir, "2.2.0");
            using var vmReboot = new MainViewModel(
                tempDir, cfgReboot, doc106, discovery, runtimeFactory, runner, updateSvcReboot,
                new ImmediateDispatcher(), new FakeDialogService());

            Assert.False(vmReboot.Settings.AutoCheckUpdates);
            Assert.True(updateSvcReboot.Pending is null);
            Assert.True(vmReboot.Settings.HasDeferredResourceHotfix, "Deferred resource hotfix must surface on startup even when AutoCheckUpdates == false");
            Assert.Contains("v1.0.7", vmReboot.Settings.DeferredResourceHotfixNotice);
            Assert.Contains("v1.0.7", vmReboot.Settings.UpdateStatus);
            Assert.Contains("v1.0.7", vmReboot.UpdateBannerText);
        }

        // 3. Simulate resource update to v1.0.7 completed -> hint auto-clears on startup!
        File.WriteAllText(Path.Combine(tempDir, "assets", "interface.json"), MakeInterfaceJson("v1.0.7"));
        var doc107 = new InterfaceLoader().Load(Path.Combine(tempDir, "assets"), "zh_cn", bypassCache: true);
        using (var cfgDone = new ConfigStore(tempDir, doc107, TimeSpan.FromMilliseconds(20)))
        {
            cfgDone.Current.Update.AutoCheck = false;
            var updateSvcDone = new UpdateService(tempDir, "2.2.0");
            using var vmDone = new MainViewModel(
                tempDir, cfgDone, doc107, discovery, runtimeFactory, runner, updateSvcDone,
                new ImmediateDispatcher(), new FakeDialogService());

            Assert.False(vmDone.Settings.HasDeferredResourceHotfix);
            Assert.Equal("", vmDone.Settings.DeferredResourceHotfixNotice);
            Assert.False(File.Exists(new ResourceHotfixHintStore(tempDir).HintFilePath), "Hint file must auto-clear once installed resource catches up");
        }

        Console.WriteLine($"    [Metric P1-3/DeferredHotfix] softwareDownloads={hits.GetValueOrDefault(fullUrl)} resourceDownloads={hits.GetValueOrDefault(resHotfixUrl)} surfacedWithAutoCheckFalse=true autoClearedAtTarget=true");
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("CodexR2.AppExecutePendingUpdateOrLoadInterface_InProgressTrue_AutoRollsBackBeforeLoad", () =>
{
    var tempRoot = Path.Combine(Path.GetTempPath(), $"haa-r2-app-inprog-{Guid.NewGuid():N}");
    var backupDir = Path.Combine(tempRoot, "update", "resource-rollback-20261220-interrupted");
    Directory.CreateDirectory(Path.Combine(tempRoot, "assets", "new_dir"));
    Directory.CreateDirectory(Path.Combine(tempRoot, "assets", "resource", "base"));
    Directory.CreateDirectory(Path.Combine(backupDir, "assets", "resource", "base"));
    Directory.CreateDirectory(Path.Combine(tempRoot, "updater"));
    File.WriteAllText(Path.Combine(tempRoot, "updater", "HAA.Updater.exe"), "stub");
    try
    {
        var goodInterfaceJson = """{"interface_version":2,"name":"HAA","version":"v1.0.5","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""";
        var partialNewInterfaceJson = """{"interface_version":2,"name":"HAA","version":"v1.0.6","resource":[{"name":"CN","path":["resource/base"]}],"task":[{"name":"启动游戏","entry":"Startup.Entry"}]}""";
        var origFilelist = "HAA.exe\nassets/interface.json\nassets/01_asset.txt\nassets/retired.txt\n";

        // Preserved clean backup from before crash
        File.WriteAllText(Path.Combine(backupDir, "assets", "interface.json"), goodInterfaceJson);
        File.WriteAllText(Path.Combine(backupDir, "assets", "resource", "base", "pipeline.json"), """{"Startup.Entry":{}}""");
        File.WriteAllText(Path.Combine(backupDir, "assets", "01_asset.txt"), "good-v1.0.5");
        File.WriteAllText(Path.Combine(backupDir, "assets", "retired.txt"), "retired-v1.0.5");
        File.WriteAllText(Path.Combine(backupDir, "filelist.txt"), origFilelist);

        // Live disk simulates sudden crash mid-apply: interface.json itself is still valid JSON,
        // so ONLY inProgress==true triggers immediate rollback BEFORE InterfaceLoader.Load() and BEFORE pending recovery!
        File.WriteAllText(Path.Combine(tempRoot, "assets", "interface.json"), partialNewInterfaceJson);
        File.WriteAllText(Path.Combine(tempRoot, "assets", "resource", "base", "pipeline.json"), """{"Startup.Entry":{}}""");
        File.WriteAllText(Path.Combine(tempRoot, "assets", "01_asset.txt"), "half-written-v1.0.6");
        File.WriteAllText(Path.Combine(tempRoot, "assets", "new_dir", "created_partial.txt"), "partial-new");
        File.WriteAllText(Path.Combine(tempRoot, "assets", "new_dir", ".partial.1234.haa-tmp"), "stray");
        File.WriteAllText(Path.Combine(tempRoot, "filelist.txt"), "HAA.exe\nassets/partial.txt\n");

        var updateSvc = new UpdateService(tempRoot, "2.0.0");
        var pendingPkg = Path.Combine(tempRoot, "HAA-resource-v1.0.6.zip");
        File.WriteAllText(pendingPkg, "stub");
        updateSvc.PendingStore.Register("v1.0.6", pendingPkg, "resource");
        updateSvc.RollbackStore.WriteUnconfirmed(new UnconfirmedResourceUpdateRecord
        {
            InProgress = true,
            BackupDir = backupDir,
            TargetVersion = "v1.0.6",
            PreviousVersion = "v1.0.5",
            CreatedPaths = ["assets/new_dir/created_partial.txt"],
            CreatedDirs = ["assets/new_dir"],
            ReplacedPaths = ["assets/interface.json", "assets/01_asset.txt"],
            DeletedPaths = ["assets/retired.txt"],
            HadFilelist = true,
            AppliedAtUtc = DateTimeOffset.UtcNow,
        });

        var handedOff = Haa.Wpf.App.ExecutePendingUpdateOrLoadInterface(
            tempRoot,
            smokeUiMode: false,
            updateSvc,
            out var loadedDoc,
            dryRunNoStart: true);

        Assert.False(handedOff, "Interrupted resource rollback must clear stuck resource pending and boot into restored resources");
        Assert.NotNull(loadedDoc);
        Assert.Equal("v1.0.5", loadedDoc!.Version);
        Assert.Equal("good-v1.0.5", File.ReadAllText(Path.Combine(tempRoot, "assets", "01_asset.txt")));
        Assert.Equal("retired-v1.0.5", File.ReadAllText(Path.Combine(tempRoot, "assets", "retired.txt")));
        Assert.Equal(origFilelist, File.ReadAllText(Path.Combine(tempRoot, "filelist.txt")));
        Assert.False(File.Exists(Path.Combine(tempRoot, "assets", "new_dir", "created_partial.txt")));
        Assert.False(Directory.Exists(Path.Combine(tempRoot, "assets", "new_dir")));
        Assert.False(updateSvc.RollbackStore.HasUnconfirmedUpdate);
        Assert.False(Directory.Exists(backupDir));
        Assert.True(updateSvc.Pending is null);

        var notice = updateSvc.PendingStore.ConsumeResult();
        Assert.Contains("中断", notice);
        Assert.Contains("回滚", notice);

        Console.WriteLine("    [Metric CodexR2/AppInterruptedRollback] rolledBackBeforeLoad=true restoredVersion=v1.0.5 clearedStuckPending=true");
    }
    finally { Cleanup(tempRoot); }
});

testRunner.AddAsync("P1_2.MainViewModel_ColdStartWarmIpcLateWakeDedupAndDisabledSlotGuards", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-p12-wpf-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var adbFile = Path.Combine(tempDir, "adb.exe");
        File.WriteAllText(adbFile, "stub");

        // 1. Cold start --autorun --schedule-slot 1 (enabled slot -> runs 1 time, deduped against regular/late eval & warm IPC)
        int coldEnabledRuns = 0;
        {
            var coldDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local);
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession
            {
                RunTaskHandler = (_, _) =>
                {
                    Interlocked.Increment(ref coldEnabledRuns);
                    coldDone.TrySetResult();
                    return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                }
            };

            var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            configStore.Current.Update.AutoCheck = false;
            configStore.Current.Ui.AutoStartTasksOnLaunch = false;

            var schedProfile = HaaProfile.CreateDefault("p_cold_sched", "冷启动定时方案");
            LegacyConfigMigrator.EnsureProfileTasksMatchInterface(schedProfile, interfaceDoc);
            schedProfile.Connection.AdbPath = adbFile;
            schedProfile.Connection.Address = "emulator-5554";
            foreach (var t in schedProfile.Tasks)
                t.Enabled = t.Entry == "Startup.Entry";
            configStore.Current.Profiles.Add(schedProfile);

            configStore.Current.Schedule.EnsureSlotCount();
            configStore.Current.Schedule.UseCustomProfilePerSlot = true;
            configStore.Current.Schedule.Slots[0].Enabled = true;
            configStore.Current.Schedule.Slots[0].Hour = 4;
            configStore.Current.Schedule.Slots[0].Minute = 5;
            configStore.Current.Schedule.Slots[0].ProfileId = "p_cold_sched";

            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(
                repoRoot,
                runtimeFactory,
                discovery,
                agentLauncher: new FakeAgentLauncher(),
                postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(tempDir, "2.0.0");

            using var vmCold = new MainViewModel(
                tempDir,
                configStore,
                interfaceDoc,
                discovery,
                runtimeFactory,
                runner,
                updateSvc,
                new ImmediateDispatcher(),
                dialogs,
                launchOptions: AppLaunchOptions.Parse(["--autorun", "--schedule-slot", "1"]),
                schedulerClock: () => clock);

            await vmCold.RunPostStartupTasksAsync();
            var hit = await Task.WhenAny(coldDone.Task, Task.Delay(5000));
            Assert.True(ReferenceEquals(hit, coldDone.Task), "Cold-start enabled --autorun slot did not execute.");
            Assert.Equal("p_cold_sched", vmCold.Settings.ActiveProfile.Id);

            // Regular eval, late-wake eval, and warm IPC for same (2026-12-20, slot 0, 04:05) -> 0 duplicates!
            clock = new DateTime(2026, 12, 20, 4, 5, 25, DateTimeKind.Local);
            Assert.Equal(0, vmCold.Scheduler.EvaluateOnce().Count);
            clock = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
            Assert.Equal(0, vmCold.Scheduler.EvaluateOnce().Count);
            Assert.False(vmCold.HandleForwardedScheduleTrigger(
                new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 6, 10, DateTimeKind.Local))));

            await Task.Delay(120);
            Assert.Equal(1, Volatile.Read(ref coldEnabledRuns));
        }

        // 2. Cold start --autorun --schedule-slot 1 when slot 0 is DISABLED -> 0 runs!
        int coldDisabledRuns = 0;
        {
            var clock = new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local);
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession
            {
                RunTaskHandler = (_, _) =>
                {
                    Interlocked.Increment(ref coldDisabledRuns);
                    return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                }
            };

            var subDir = Path.Combine(tempDir, "cold-disabled");
            Directory.CreateDirectory(subDir);
            var configStore = new ConfigStore(subDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            configStore.Current.Update.AutoCheck = false;
            configStore.Current.Ui.AutoStartTasksOnLaunch = false;
            configStore.Current.Schedule.EnsureSlotCount();
            configStore.Current.Schedule.Slots[0].Enabled = false;
            configStore.Current.Schedule.Slots[0].Hour = 4;
            configStore.Current.Schedule.Slots[0].Minute = 5;

            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(
                repoRoot,
                runtimeFactory,
                discovery,
                agentLauncher: new FakeAgentLauncher(),
                postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(subDir, "2.0.0");

            using var vmDisabled = new MainViewModel(
                subDir,
                configStore,
                interfaceDoc,
                discovery,
                runtimeFactory,
                runner,
                updateSvc,
                new ImmediateDispatcher(),
                dialogs,
                launchOptions: AppLaunchOptions.Parse(["--autorun", "--schedule-slot", "1"]),
                schedulerClock: () => clock);
            vmDisabled.Connection.AdbPath = adbFile;
            vmDisabled.Connection.Address = "emulator-5554";
            foreach (var t in vmDisabled.TaskQueue.Tasks)
                t.IsEnabled = t.Model.Entry == "Startup.Entry";

            await vmDisabled.RunPostStartupTasksAsync();
            await Task.Delay(120);
            Assert.Equal(0, Volatile.Read(ref coldDisabledRuns));
        }

        // 3. Warm IPC forward via SingleInstanceGuard named pipe -> HandleForwardedScheduleTrigger + late wake + dedup + disabled slot
        int warmRuns = 0;
        {
            var firstWarmRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondLateWakeRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new DateTime(2026, 12, 20, 4, 4, 55, DateTimeKind.Local);
            var dialogs = new FakeDialogService();
            var env = new FakeEmulatorEnv();
            var session = new FakeSession
            {
                RunTaskHandler = (_, _) =>
                {
                    var n = Interlocked.Increment(ref warmRuns);
                    if (n == 1) firstWarmRun.TrySetResult();
                    else if (n == 2) secondLateWakeRun.TrySetResult();
                    return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
                }
            };

            var subDir = Path.Combine(tempDir, "warm-ipc");
            Directory.CreateDirectory(subDir);
            var configStore = new ConfigStore(subDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
            configStore.Current.Update.AutoCheck = false;
            configStore.Current.Ui.AutoStartTasksOnLaunch = false;

            var warmProfile = HaaProfile.CreateDefault("p_warm_ipc", "热实例IPC定时方案");
            LegacyConfigMigrator.EnsureProfileTasksMatchInterface(warmProfile, interfaceDoc);
            warmProfile.Connection.AdbPath = adbFile;
            warmProfile.Connection.Address = "emulator-5554";
            foreach (var t in warmProfile.Tasks)
                t.Enabled = t.Entry == "Startup.Entry";
            configStore.Current.Profiles.Add(warmProfile);

            configStore.Current.Schedule.EnsureSlotCount();
            configStore.Current.Schedule.UseCustomProfilePerSlot = true;
            // Slot 0: enabled 04:05 (warm IPC target)
            configStore.Current.Schedule.Slots[0].Enabled = true;
            configStore.Current.Schedule.Slots[0].Hour = 4;
            configStore.Current.Schedule.Slots[0].Minute = 5;
            configStore.Current.Schedule.Slots[0].ProfileId = "p_warm_ipc";
            // Slot 1: disabled 04:05 (must NOT fire)
            configStore.Current.Schedule.Slots[1].Enabled = false;
            configStore.Current.Schedule.Slots[1].Hour = 4;
            configStore.Current.Schedule.Slots[1].Minute = 5;
            // Slot 2: enabled 05:05 (late-wake catch-up target: 05:04:55 -> 05:06:05)
            configStore.Current.Schedule.Slots[2].Enabled = true;
            configStore.Current.Schedule.Slots[2].Hour = 5;
            configStore.Current.Schedule.Slots[2].Minute = 5;
            configStore.Current.Schedule.Slots[2].ProfileId = "p_warm_ipc";
            // Slot 3: enabled 06:00 (beyond-window target: 05:59:55 -> 06:16:00 -> 0 fires)
            configStore.Current.Schedule.Slots[3].Enabled = true;
            configStore.Current.Schedule.Slots[3].Hour = 6;
            configStore.Current.Schedule.Slots[3].Minute = 0;

            var discovery = new EmulatorDiscovery(env);
            var runtimeFactory = new FakeRuntimeFactory(session);
            var runner = new TaskRunner(
                repoRoot,
                runtimeFactory,
                discovery,
                agentLauncher: new FakeAgentLauncher(),
                postActionSystem: new NoopPostActionSystem());
            var updateSvc = new UpdateService(subDir, "2.0.0");

            using var vmWarm = new MainViewModel(
                subDir,
                configStore,
                interfaceDoc,
                discovery,
                runtimeFactory,
                runner,
                updateSvc,
                new ImmediateDispatcher(),
                dialogs,
                launchOptions: AppLaunchOptions.Default,
                schedulerClock: () => clock);

            // Seed baseline eval at 04:04:55
            Assert.Equal(0, vmWarm.Scheduler.EvaluateOnce().Count);

            var uniqueMutex = $@"Global\HAA_TEST_P12_WPF_{Guid.NewGuid():N}";
            var ipcHandled = new ManualResetEventSlim(false);
            using var primaryGuard = SingleInstanceGuard.TryAcquire(uniqueMutex);
            Assert.True(primaryGuard.IsPrimaryInstance);
            primaryGuard.StartActivationListener(
                onActivationRequested: () => vmWarm.RequestBringToFront(),
                onScheduleTriggerReceived: payload =>
                {
                    vmWarm.HandleForwardedScheduleTrigger(payload);
                    ipcHandled.Set();
                });

            // Secondary --autorun --schedule-slot 1 forwards payload to running primary
            using var secondaryGuard = SingleInstanceGuard.TryAcquire(uniqueMutex);
            Assert.False(secondaryGuard.IsPrimaryInstance);
            Assert.True(secondaryGuard.TrySignalPrimaryInstance(
                new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 5, 8, DateTimeKind.Local))));
            Assert.True(ipcHandled.Wait(TimeSpan.FromSeconds(3)), "Primary did not handle forwarded IPC payload.");

            var hit1 = await Task.WhenAny(firstWarmRun.Task, Task.Delay(5000));
            Assert.True(ReferenceEquals(hit1, firstWarmRun.Task), "Warm IPC forwarded trigger did not run task queue.");
            Assert.Equal("p_warm_ipc", vmWarm.Settings.ActiveProfile.Id);
            await Task.Delay(120);
            Assert.Equal(1, Volatile.Read(ref warmRuns));

            // Duplicate warm IPC for same (2026-12-20, slot 0, 04:05) -> 0
            Assert.False(vmWarm.HandleForwardedScheduleTrigger(
                new ScheduleTriggerPayload(true, 0, new DateTime(2026, 12, 20, 4, 5, 30, DateTimeKind.Local))));

            // Cross-minute late wake jump 04:04:55 -> 04:06:05 for already-IPC-claimed slot 0 -> 0 duplicates!
            clock = new DateTime(2026, 12, 20, 4, 6, 5, DateTimeKind.Local);
            Assert.Equal(0, vmWarm.Scheduler.EvaluateOnce().Count);

            // Disabled slot 1 via warm IPC -> 0
            Assert.False(vmWarm.HandleForwardedScheduleTrigger(
                new ScheduleTriggerPayload(true, 1, new DateTime(2026, 12, 20, 4, 5, 10, DateTimeKind.Local))));

            // Unclaimed enabled slot 2: late-wake jump 05:04:55 -> 05:06:05 -> runs ONCE!
            clock = new DateTime(2026, 12, 20, 5, 4, 55, DateTimeKind.Local);
            Assert.Equal(0, vmWarm.Scheduler.EvaluateOnce().Count);
            clock = new DateTime(2026, 12, 20, 5, 6, 5, DateTimeKind.Local);
            var lateTriggered = vmWarm.Scheduler.EvaluateOnce();
            Assert.Equal(1, lateTriggered.Count);
            Assert.Equal(2, lateTriggered[0].Index);

            var hit2 = await Task.WhenAny(secondLateWakeRun.Task, Task.Delay(5000));
            Assert.True(ReferenceEquals(hit2, secondLateWakeRun.Task), "Late-wake catch-up on slot 2 did not run task queue.");
            await Task.Delay(120);
            Assert.Equal(2, Volatile.Read(ref warmRuns));

            // Beyond grace window for slot 3 (05:59:55 -> 06:16:00) -> 0!
            clock = new DateTime(2026, 12, 20, 5, 59, 55, DateTimeKind.Local);
            Assert.Equal(0, vmWarm.Scheduler.EvaluateOnce().Count);
            clock = new DateTime(2026, 12, 20, 6, 16, 0, DateTimeKind.Local);
            Assert.Equal(0, vmWarm.Scheduler.EvaluateOnce().Count);
            await Task.Delay(120);
            Assert.Equal(2, Volatile.Read(ref warmRuns));
        }

        Console.WriteLine($"    [Metric P1-2/WPF-LateWakeIPC] coldEnabledRuns={coldEnabledRuns} coldDisabledRuns={coldDisabledRuns} warmIpcAndLateWakeRuns={warmRuns}");
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("LogCards.SplitsPerTaskRun_AndSyncsWithVisibleLogsAndEviction", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.False(vm.TaskQueue.HasLogs);
        Assert.Equal(0, vm.TaskQueue.LogCards.Count);

        var thumb = CreateModule12PatternFrame(64, 36, 20, 80, 140);

        // Run 1: Startup stopped manually
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：启动游戏", IsSectionDivider: true));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "HAA", "正在停止任务..."));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "HAA", "任务已停止：启动游戏", DurationText: "用时 0h 0m 10s", Thumbnail: thumb));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "HAA", "任务已由用户手动停止。"));

        Assert.True(vm.TaskQueue.HasLogs);
        Assert.Equal(1, vm.TaskQueue.LogCards.Count);
        Assert.Equal("启动游戏", vm.TaskQueue.LogCards[0].HeaderTitle);
        Assert.Equal(LogRunCardStatus.Stopped, vm.TaskQueue.LogCards[0].Status);
        Assert.Equal("用时 0h 0m 10s", vm.TaskQueue.LogCards[0].DurationText);
        Assert.Equal(3, vm.TaskQueue.LogCards[0].Entries.Count);

        // Run 2: Connection preamble -> new card automatically after stopped card
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "Python Agent 已连接"));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "设备已连接：127.0.0.1:5555"));
        Assert.Equal(2, vm.TaskQueue.LogCards.Count);
        Assert.Equal("运行准备", vm.TaskQueue.LogCards[1].HeaderTitle);
        Assert.Equal(LogRunCardStatus.Running, vm.TaskQueue.LogCards[1].Status);
        Assert.Equal(2, vm.TaskQueue.LogCards[1].Entries.Count);

        // Run 2 Task 1: Startup succeeds
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：启动游戏", IsSectionDivider: true));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "完成任务：启动游戏", DurationText: "用时 0h 0m 13s", Thumbnail: thumb));
        Assert.Equal(3, vm.TaskQueue.LogCards.Count);
        Assert.Equal(LogRunCardStatus.Succeeded, vm.TaskQueue.LogCards[1].Status);
        Assert.Equal("启动游戏", vm.TaskQueue.LogCards[2].HeaderTitle);
        Assert.Equal(LogRunCardStatus.Succeeded, vm.TaskQueue.LogCards[2].Status);
        Assert.Equal("用时 0h 0m 13s", vm.TaskQueue.LogCards[2].DurationText);

        // Run 2 Task 2: Mid-task error stays in same card until terminal failure
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：地城作战", IsSectionDivider: true));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Error, "Agent", "进入的地城与所选不符，已中止并返回主页", Thumbnail: thumb));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "返回主页成功", Thumbnail: thumb));
        Assert.Equal(4, vm.TaskQueue.LogCards.Count);
        Assert.Equal(LogRunCardStatus.Running, vm.TaskQueue.LogCards[3].Status);
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Error, "HAA", "任务失败：地城作战（Failed）", DurationText: "用时 0h 0m 12s", Thumbnail: thumb));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Warning, "HAA", "部分任务执行失败。"));
        Assert.Equal(4, vm.TaskQueue.LogCards.Count);
        Assert.Equal("地城作战", vm.TaskQueue.LogCards[3].HeaderTitle);
        Assert.Equal(LogRunCardStatus.Failed, vm.TaskQueue.LogCards[3].Status);
        Assert.Equal(4, vm.TaskQueue.LogCards[3].Entries.Count);

        // Rebuild via toggling CompactLogs & ShowDetailedLogs preserves exact 4 cards and statuses
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.ShowDetailedLogs = true;
        Assert.Equal(4, vm.TaskQueue.LogCards.Count);
        Assert.Equal(LogRunCardStatus.Stopped, vm.TaskQueue.LogCards[0].Status);
        Assert.Equal(LogRunCardStatus.Succeeded, vm.TaskQueue.LogCards[2].Status);
        Assert.Equal(LogRunCardStatus.Failed, vm.TaskQueue.LogCards[3].Status);

        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.False(vm.TaskQueue.HasLogs);
        Assert.Equal(0, vm.TaskQueue.LogCards.Count);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("OptionField.SanitizesMiddleDots_CompactNumericGrid_AndCustomStagePlaceholders", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var combat = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combat);

        // CombatTeamField collapses redundant sub-label and supplies clear placeholder
        Assert.NotNull(vm.TaskQueue.CombatTeamField);
        Assert.False(vm.TaskQueue.CombatTeamField!.InputItems[0].ShowLabel);
        Assert.Contains("1-15", vm.TaskQueue.CombatTeamField.InputItems[0].Placeholder);

        // choose_stage_AP DisplayCases has zero middle dots (\u00B7) and SanitizeDisplayText strips them cleanly
        var stageField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        Assert.False(stageField.DisplayCases.Any(c => c.Label.Contains('\u00B7')));
        Assert.Equal("属性 - 火 N3", OptionFieldViewModel.SanitizeDisplayText("属性\u00B7火 N3"));

        // challenge_goal renders inline with challenge_goal_ap_value (hidden as separate row) and concise 0-value description
        var goalField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal");
        var goalApField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_ap_value");
        Assert.True(goalField.HasInlineChild);
        Assert.True(ReferenceEquals(goalField.InlineNumericInput, goalApField.InputItems[0]));
        Assert.False(goalApField.IsVisibleInForm);
        Assert.Equal(1, goalApField.InputItems.Count);
        Assert.False(goalApField.InputItems[0].ShowLabel);
        Assert.Equal(96.0, goalApField.InputItems[0].InputWidth);
        Assert.Contains("0", goalApField.InputItems[0].Placeholder);
        Assert.Contains("跳过", goalApField.InputItems[0].Placeholder);
        Assert.Contains("严格不超过", goalApField.Description);
        Assert.Contains("跳过", goalApField.Description);

        goalField.SelectedCase = "challenge_count";
        var goalCountField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "challenge_goal_count_value");
        Assert.True(goalField.HasInlineChild);
        Assert.True(ReferenceEquals(goalField.InlineNumericInput, goalCountField.InputItems[0]));
        Assert.False(goalCountField.IsVisibleInForm);

        // Multi-int schema option ("A") activates compact 2-column numeric grid automatically
        var multiIntSpec = interfaceDoc.Options["A"];
        var multiIntVm = new OptionFieldViewModel(
            multiIntSpec,
            new OptionValue(),
            indentLevel: 0,
            isAdvanced: false,
            stateFilePath: Path.Combine(dir, "state.json"),
            onValueChanged: () => { },
            onStructureChanged: () => { });
        Assert.True(multiIntVm.IsCompactNumericGrid);
        Assert.Equal(2, multiIntVm.CompactGridColumns);

        // Activity custom stage inputs provide clear placeholders and clean labels
        stageField.SelectedCase = "活动关卡";
        var activityField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "custom_stage_Activity");
        Assert.True(activityField.IsNested);
        Assert.False(activityField.IsCompactNumericGrid);
        Assert.Equal("输入副本或兑换物关键词", activityField.InputItems[0].Placeholder);
        Assert.False(string.IsNullOrWhiteSpace(activityField.InputItems[1].Placeholder));

        // Daily custom stage inputs provide clear placeholders
        stageField.SelectedCase = "自定义每日任务";
        var dailyField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "custom_stage_AP");
        Assert.True(dailyField.IsNested);
        Assert.Equal("输入副本或关卡名称关键词", dailyField.InputItems[0].Placeholder);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CombatPreset.DuplicateSubfolderNamesUseRelativePathAndClearingNeverResurrectsLegacy", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var subA = Path.Combine(dir, "data", "auto_combat", "event_a");
        var subB = Path.Combine(dir, "data", "auto_combat", "event_b");
        var supportsDir = Path.Combine(dir, "data", "auto_combat", "supports");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);
        Directory.CreateDirectory(supportsDir);
        File.WriteAllText(Path.Combine(subA, "boss.json"),
            """{"team":{"LEADER":{"name":"moritaka","id":4}},"fight":{"action":{"1":[]}}}""");
        File.WriteAllText(Path.Combine(subB, "boss.json"),
            """{"team":{"LEADER":{"name":"horkeu","id":10}},"fight":{"action":{"1":[],"2":[]}}}""");
        File.WriteAllText(Path.Combine(supportsDir, "fast_atk.json"),
            """{"meta":{"type":"support","name":"fast_atk","description":"高攻速刷"},"team":{"SUPPORT":{"rules":[]}}}""");
        File.WriteAllText(Path.Combine(supportsDir, "same_note.json"),
            """{"meta":{"type":"support","name":"same_note","description":"same_note"},"team":{"SUPPORT":{"rules":[]}}}""");

        vm.TaskQueue.RefreshCombatPresetChoices();

        var fastSupport = vm.TaskQueue.SupportPresetChoices.FirstOrDefault(c => c.Key == "supports/fast_atk.json");
        var sameNoteSupport = vm.TaskQueue.SupportPresetChoices.FirstOrDefault(c => c.Key == "supports/same_note.json");
        Assert.NotNull(fastSupport);
        Assert.NotNull(sameNoteSupport);
        Assert.Equal("fast_atk - 高攻速刷", fastSupport!.Label);
        Assert.Equal("same_note", sameNoteSupport!.Label);

        var presetA = vm.TaskQueue.CombatPresetChoices.FirstOrDefault(c => c.Key == "event_a/boss.json");
        var presetB = vm.TaskQueue.CombatPresetChoices.FirstOrDefault(c => c.Key == "event_b/boss.json");
        Assert.NotNull(presetA);
        Assert.NotNull(presetB);
        Assert.Equal("event_a/boss", presetA!.Label);
        Assert.Equal("event_b/boss", presetB!.Label);

        var scriptA = vm.TaskQueue.CombatScriptChoices.FirstOrDefault(c => c.Key == "event_a/boss.json");
        var scriptB = vm.TaskQueue.CombatScriptChoices.FirstOrDefault(c => c.Key == "event_b/boss.json");
        Assert.NotNull(scriptA);
        Assert.NotNull(scriptB);
        Assert.Equal("event_a/boss", scriptA!.Label);
        Assert.Equal("event_b/boss", scriptB!.Label);

        var combat = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        var reward = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Reward.Entry");
        vm.TaskQueue.SelectTask(combat);

        // Inject stale hidden legacy keys before selecting/clearing to verify they are stripped and never resurrected.
        combat.Model.Options["json_load"] = new OptionValue { Value = "自定义选择组合" };
        combat.Model.Options["select_combat_list"] = new OptionValue
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["战斗列表文件名"] = "stale_legacy.json" }
        };

        vm.TaskQueue.SelectedFormationPresetFile = "event_a/boss.json";
        vm.TaskQueue.SelectedCombatScript = "event_b/boss.json";
        Assert.Equal("event_a/boss.json", combat.Model.Options[OptionCompiler.CombatFormationPresetOptionKey].Value);
        Assert.Equal("event_b/boss.json", combat.Model.Options[OptionCompiler.CombatScriptOptionKey].Value);
        Assert.False(combat.Model.Options.ContainsKey("json_load"));
        Assert.False(combat.Model.Options.ContainsKey("select_combat_list"));

        // Clearing script and switching tasks back must not resurrect stale select_combat_list.
        combat.Model.Options["select_combat_list"] = new OptionValue
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["战斗列表文件名"] = "stale_legacy.json" }
        };
        vm.TaskQueue.SelectedCombatScript = "";
        Assert.False(combat.Model.Options.ContainsKey(OptionCompiler.CombatScriptOptionKey));
        Assert.False(combat.Model.Options.ContainsKey("select_combat_list"));

        vm.TaskQueue.SelectTask(reward);
        vm.TaskQueue.SelectTask(combat);
        Assert.Equal("event_a/boss.json", vm.TaskQueue.SelectedFormationPresetFile);
        Assert.Equal("", vm.TaskQueue.SelectedCombatScript);
    }
    finally { Cleanup(dir); }
});

ToolboxArchitectureGuardTests.Register(testRunner, repoRoot, interfaceDoc);
ToolboxBugRegressionTests.Register(testRunner, interfaceDoc);
HeartpickViewModelTests.Register(testRunner, repoRoot, interfaceDoc);
UiPreferenceRoutingTests.Register(testRunner, interfaceDoc);
StartupAndTrayFallbackTests.Register(testRunner, repoRoot, interfaceDoc);
ConnectionOptionsUnificationTests.Register(testRunner, repoRoot, interfaceDoc);
RunLogVirtualizationTests.Register(testRunner, repoRoot, interfaceDoc);
AccessibilityBehaviorTests.Register(testRunner, repoRoot, interfaceDoc);
MainWindowToastEscapeTests.Register(testRunner, repoRoot);

testRunner.Add("UiPolish.BackgroundOverlayTransparencyAndSmoothSettingsGuards", () =>
{
    var wpfRoot = Path.Combine(repoRoot, "src", "Haa.Wpf");
    var appCs = File.ReadAllText(Path.Combine(wpfRoot, "App.xaml.cs"));
    Assert.False(appCs.Contains("\"#FAFFFFFF\"", StringComparison.Ordinal),
        "App.xaml.cs must keep HaaShellOverlayBrush/HaaCardOverlayBrush translucent so background images remain visible.");
    Assert.False(appCs.Contains("\"#F21E2025\"", StringComparison.Ordinal),
        "App.xaml.cs must keep dark HaaShellOverlayBrush/HaaCardOverlayBrush translucent so background images remain visible.");

    var stylesXaml = File.ReadAllText(Path.Combine(wpfRoot, "Themes", "HaaStyles.xaml"));
    Assert.False(stylesXaml.Contains("Color=\"#FAFFFFFF\"", StringComparison.Ordinal),
        "HaaStyles.xaml must not use near-opaque #FAFFFFFF overlay brushes.");

    var mainWindowXaml = File.ReadAllText(Path.Combine(wpfRoot, "MainWindow.xaml"));
    Assert.Contains("<BitmapCache", mainWindowXaml);

    foreach (var viewRel in new[] { "Views\\SettingsView.xaml", "Views\\CopilotView.xaml", "Views\\ToolboxView.xaml" })
    {
        var viewXaml = File.ReadAllText(Path.Combine(wpfRoot, viewRel));
        Assert.False(viewXaml.Contains("<Grid Margin=\"0\" Background=\"{DynamicResource HaaSurfaceBrush}\">", StringComparison.Ordinal),
            $"{viewRel} root Grid must stay Transparent so MainWindow wallpaper is visible.");
        Assert.False(viewXaml.Contains("<Grid Background=\"{DynamicResource HaaSurfaceBrush}\">", StringComparison.Ordinal),
            $"{viewRel} root Grid must stay Transparent so MainWindow wallpaper is visible.");
    }

    var transitionCs = File.ReadAllText(Path.Combine(wpfRoot, "Infrastructure", "TransitionHelper.cs"));
    Assert.Contains("ConditionalWeakTable<ScrollViewer, ScrollOffsetProxy>", transitionCs);

    // SettingsViewModel.ApplyFilter must only notify sections whose visibility actually changed.
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var changedProps = new List<string>();
        vm.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null && e.PropertyName.StartsWith("Is", StringComparison.Ordinal))
                changedProps.Add(e.PropertyName);
        };

        vm.Settings.SearchQuery = "连接 adb";
        Assert.True(changedProps.Contains(nameof(SettingsViewModel.IsUpdateSectionVisible)));
        Assert.False(changedProps.Contains(nameof(SettingsViewModel.IsConnectionSectionVisible)),
            "Connection section remained visible and must not emit redundant PropertyChanged.");

        changedProps.Clear();
        vm.Settings.SearchQuery = "adb";
        Assert.Equal(0, changedProps.Count, "Search refinement that keeps identical section visibility must emit 0 section visibility notifications.");
    }
    finally { Cleanup(dir); }
});

testRunner.Add("PostAction.IsDoNothing_FalseClickNotifiesAndStaysTrue", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var pa = vm.TaskQueue.PostAction;
        Assert.True(pa.IsDoNothing);

        var notified = new List<string>();
        pa.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                notified.Add(e.PropertyName);
        };

        pa.IsDoNothing = false;
        Assert.True(pa.IsDoNothing);
        Assert.True(notified.Contains(nameof(PostActionViewModel.IsDoNothing)));
    }
    finally { Cleanup(dir); }
});

testRunner.Add("PostAction.RunOtherPicker_ExcludesActiveProfilePersistsAndUpdatesSummary", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        var pa = vm.TaskQueue.PostAction;
        Assert.False(pa.HasOtherProfiles);
        Assert.Equal(0, pa.AvailableOtherProfiles.Count);

        pa.ExitMode = PostActionExitMode.RunOther;
        Assert.True(pa.IsRunOtherSelected);
        Assert.Contains("未选择目标", pa.SummaryText);

        var defaultProfile = vm.Settings.ActiveProfile;
        dialogs.NextPromptText = "小号方案";
        vm.Settings.CreateProfileCommand.Execute(null);
        var altProfile = vm.Settings.ActiveProfile;
        Assert.True(pa.HasOtherProfiles);
        Assert.Equal(1, pa.AvailableOtherProfiles.Count);
        Assert.Equal(defaultProfile.Id, pa.AvailableOtherProfiles[0].Id);

        // Switch back to default profile and select altProfile as target
        vm.Settings.ActiveProfile = defaultProfile;
        Assert.Equal(1, pa.AvailableOtherProfiles.Count);
        Assert.Equal(altProfile.Id, pa.AvailableOtherProfiles[0].Id);
        Assert.False(pa.AvailableOtherProfiles.Any(p => string.Equals(p.Id, defaultProfile.Id, StringComparison.OrdinalIgnoreCase)));

        pa.OtherProfileId = altProfile.Id;
        Assert.Contains("小号方案", pa.SummaryText);

        // Delete altProfile -> AvailableOtherProfiles updates and SummaryText falls back to warning label
        vm.Settings.ActiveProfile = altProfile;
        dialogs.NextConfirmResult = true;
        vm.Settings.DeleteProfileCommand.Execute(null);
        Assert.Equal(defaultProfile.Id, vm.Settings.ActiveProfile.Id);
        Assert.Equal(0, pa.AvailableOtherProfiles.Count);
        Assert.False(pa.HasOtherProfiles);
        Assert.Contains("未选择目标", pa.SummaryText);
    }
    finally { Cleanup(dir); }
});

HelpBadgeEscapeTests.Register(testRunner);
AtlasIconTests.Register(testRunner);
testRunner.AddAsync("PostAction.DesktopChaining_SwitchesProfileAndPreventsCycleAndMissingTarget", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), $"haa-chain-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        var docNoAgent = interfaceDoc with { Agent = null };

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var ranEntries = new List<string>();
        var session = new FakeSession
        {
            RunTaskHandler = (entry, _) =>
            {
                ranEntries.Add(entry);
                return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
            }
        };

        var configStore = new ConfigStore(dir, docNoAgent, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);

        MainViewModel? mainVm = null;
        var postSys = new DefaultPostActionSystem
        {
            OnSwitchProfileWithResult = targetId => mainVm is not null
                ? mainVm.SwitchAndRunProfileAsync(targetId)
                : Task.FromResult(false)
        };
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: postSys);
        var updateSvc = new UpdateService(dir, "2.0.0");

        using var vm = new MainViewModel(
            dir, configStore, docNoAgent, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs);
        mainVm = vm;

        // Create second profile B
        var profileA = vm.Settings.ActiveProfile;
        dialogs.NextPromptText = "方案B";
        vm.Settings.CreateProfileCommand.Execute(null);
        var profileB = vm.Settings.ActiveProfile;

        foreach (var p in new[] { profileA, profileB })
        {
            p.Connection.AdbPath = @"C:\adb.exe";
            p.Connection.Address = "emulator-5554";
            foreach (var t in p.Tasks)
                t.Enabled = false;
        }
        profileA.Tasks.First(t => t.Entry == "Startup.Entry").Enabled = true;
        profileB.Tasks.First(t => t.Entry == "Reward.Entry").Enabled = true;

        // 1. Valid chain A -> B (and B -> A cycle guard!)
        profileA.PostAction.ExitMode = PostActionExitMode.RunOther;
        profileA.PostAction.OtherProfileId = profileB.Id;
        profileB.PostAction.ExitMode = PostActionExitMode.RunOther;
        profileB.PostAction.OtherProfileId = profileA.Id;

        vm.Settings.ActiveProfile = profileA;
        await vm.TaskQueue.LinkStartOrStopAsync();

        Assert.Equal(profileB.Id, vm.Settings.ActiveProfile.Id);
        Assert.Equal(2, ranEntries.Count);
        Assert.Equal("Startup.Entry", ranEntries[0]);
        Assert.Equal("Reward.Entry", ranEntries[1]);
        Assert.True(vm.TaskQueue.VisibleLogs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("循环")));

        // 2. Missing target profile logs warning and does not switch
        var missingResult = await vm.SwitchAndRunProfileAsync("non-existent-profile");
        Assert.False(missingResult);
        Assert.Equal(profileB.Id, vm.Settings.ActiveProfile.Id);
        Assert.True(vm.TaskQueue.VisibleLogs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("未找到目标配置方案")));
    }
    finally { Cleanup(dir); }
});

// ---- Modal Keyboard Accessibility Regression Tests ----
var modalStaRunner = new SharedStaRunner();

static void EnsureModalWpfResources()
{
    if (System.Windows.Application.Current is null)
        _ = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };

    var appRes = System.Windows.Application.Current!.Resources;
    if (!appRes.Contains("HaaPrimaryButtonStyle"))
    {
        appRes.MergedDictionaries.Add(new HandyControl.Themes.ThemeResources());
        appRes.MergedDictionaries.Add(new HandyControl.Themes.Theme());
        appRes.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HAA;component/Themes/HaaStyles.xaml", UriKind.Absolute)
        });
    }
}

static void PumpModalDispatcher(System.Windows.Threading.DispatcherPriority priority = System.Windows.Threading.DispatcherPriority.Background)
{
    var frame = new System.Windows.Threading.DispatcherFrame();
    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
        priority,
        new Action(() => frame.Continue = false));
    System.Windows.Threading.Dispatcher.PushFrame(frame);
}

SettingsAccentRadioTests.Register(testRunner, repoRoot, modalStaRunner.Run, EnsureModalWpfResources, () => PumpModalDispatcher());
testRunner.Add("ModalAccessibility.CardPickerDialog_KeyboardNavigationSelectionAndFilterStability", () =>
{
    // 1. Verify 6-column grid navigation math including row boundaries and partial last row
    Assert.Equal(1, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(0, 14, 6, System.Windows.Input.Key.Right));
    Assert.Equal(6, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(5, 14, 6, System.Windows.Input.Key.Right));
    Assert.Equal(13, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(13, 14, 6, System.Windows.Input.Key.Right));
    Assert.Equal(0, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(0, 14, 6, System.Windows.Input.Key.Left));
    Assert.Equal(5, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(6, 14, 6, System.Windows.Input.Key.Left));
    Assert.Equal(7, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(1, 14, 6, System.Windows.Input.Key.Down));
    Assert.Equal(13, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(10, 14, 6, System.Windows.Input.Key.Down));
    Assert.Equal(12, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(12, 14, 6, System.Windows.Input.Key.Down));
    Assert.Equal(1, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(7, 14, 6, System.Windows.Input.Key.Up));
    Assert.Equal(2, Haa.Wpf.Views.Controls.CardPickerDialog.ComputeGridNavigationIndex(2, 14, 6, System.Windows.Input.Key.Up));

    // 2. Verify AutomationName exposes Title + Subtitle for screen readers
    var namedTile = new Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem(_ => { })
    {
        Title = "测试角色 #01",
        Subtitle = "5★ / 火 / 斩击",
    };
    Assert.Equal("测试角色 #01, 5★ / 火 / 斩击", namedTile.AutomationName);

    // 3. Verify live WPF dialog keyboard selection (Space/Enter), virtualized navigation, and filter stability
    modalStaRunner.Run(() =>
    {
        EnsureModalWpfResources();

        var items = new List<Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem>();
        for (int i = 0; i < 14; i++)
        {
            var entry = new Haa.Core.Formation.CharacterCardEntry(
                Key: $"char_{i:D2}",
                VariantId: i + 1,
                LowStarElement: "",
                IsLowStar: false,
                Rarity: 5,
                Element: "fire",
                Weapon: "slash",
                DisplayNameZh: $"角色{i:D2}",
                DisplayNameJp: $"キャラ{i:D2}",
                DisplayNameEn: $"Char{i:D2}",
                Aliases: [],
                IconPath: "");
            items.Add(new Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem(_ => { })
            {
                Title = entry.DisplayTitle,
                Subtitle = entry.Subtitle,
                SearchBlob = entry.SearchBlob,
                Rarity = entry.Rarity,
                CategoryKey = entry.Element,
                Payload = entry,
            });
        }

        var dlg = new Haa.Wpf.Views.Controls.CardPickerDialog(
            isCharacterMode: true,
            title: "选择测试卡片",
            allowClear: true,
            items: items,
            chips: [("all_items", "全部"), ("fire", "火")])
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };

        try
        {
            dlg.Show();
            PumpModalDispatcher();

            var confirmBtn = (System.Windows.Controls.Button)dlg.FindName("ConfirmButton")!;
            var searchBox = (System.Windows.Controls.TextBox)dlg.FindName("SearchBox")!;
            Assert.False(confirmBtn.IsEnabled);

            // Space selects tile and enables ConfirmButton
            Assert.True(dlg.HandleTileKeyDown(items[0], System.Windows.Input.Key.Space));
            Assert.True(items[0].IsSelected);
            Assert.True(confirmBtn.IsEnabled);

            // Arrow navigation across virtualized rows does not throw
            Assert.True(dlg.HandleTileKeyDown(items[0], System.Windows.Input.Key.Right));
            Assert.True(dlg.HandleTileKeyDown(items[1], System.Windows.Input.Key.Down));
            PumpModalDispatcher();

            // Filtering out the selected tile clears selection cleanly without crashing on recycled containers
            searchBox.Text = "no_such_card_zzz";
            var applyFilter = typeof(Haa.Wpf.Views.Controls.CardPickerDialog)
                .GetMethod("ApplyFilter", BindingFlags.Instance | BindingFlags.NonPublic)!;
            applyFilter.Invoke(dlg, null);
            PumpModalDispatcher();
            Assert.False(items[0].IsSelected);
            Assert.False(confirmBtn.IsEnabled);

            // Restoring filter and pressing Enter on tile selects and commits
            searchBox.Text = "";
            applyFilter.Invoke(dlg, null);
            PumpModalDispatcher();
            Assert.True(dlg.HandleTileKeyDown(items[1], System.Windows.Input.Key.Enter));
            Assert.NotNull(dlg.SelectedCharacter);
            Assert.Equal("char_01", dlg.SelectedCharacter!.Key);
            Assert.False(dlg.IsVisible);
        }
        finally
        {
            if (dlg.IsVisible)
                dlg.Close();
        }
    });
});

testRunner.Add("ModalAccessibility.CardPickerDialog_TilesExposeRadioButtonUiaRoleAndSelectionPattern", () =>
{
    modalStaRunner.Run(() =>
    {
        EnsureModalWpfResources();

        var items = new List<Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem>();
        for (int i = 0; i < 4; i++)
        {
            var entry = new Haa.Core.Formation.CharacterCardEntry(
                Key: $"uia_char_{i:D2}",
                VariantId: i + 1,
                LowStarElement: "",
                IsLowStar: false,
                Rarity: 5,
                Element: "fire",
                Weapon: "slash",
                DisplayNameZh: $"测试角色{i:D2}",
                DisplayNameJp: $"テスト{i:D2}",
                DisplayNameEn: $"TestChar{i:D2}",
                Aliases: [],
                IconPath: "");
            items.Add(new Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem(_ => { })
            {
                Title = entry.DisplayTitle,
                Subtitle = entry.Subtitle,
                FullTooltip = $"{entry.DisplayTitle}\n{entry.Key}\n{entry.Subtitle}",
                SearchBlob = entry.SearchBlob,
                Rarity = entry.Rarity,
                CategoryKey = entry.Element,
                Payload = entry,
            });
        }

        var dlg = new Haa.Wpf.Views.Controls.CardPickerDialog(
            isCharacterMode: true,
            title: "选择测试卡片",
            allowClear: true,
            items: items,
            chips: [("all_items", "全部"), ("fire", "火")])
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };

        static void CollectTileButtons(System.Windows.DependencyObject parent, List<System.Windows.Controls.RadioButton> results)
        {
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is System.Windows.Controls.RadioButton rb && rb.Name == "TileButton")
                    results.Add(rb);
                CollectTileButtons(child, results);
            }
        }

        try
        {
            dlg.Show();
            dlg.UpdateLayout();
            PumpModalDispatcher();

            var confirmBtn = (System.Windows.Controls.Button)dlg.FindName("ConfirmButton")!;
            var rowList = (System.Windows.Controls.ListBox)dlg.FindName("CardRowListBox")!;
            var tileButtons = new List<System.Windows.Controls.RadioButton>();
            CollectTileButtons(rowList, tileButtons);

            Assert.True(tileButtons.Count >= 2);
            var rb0 = tileButtons[0];
            var rb1 = tileButtons[1];
            Assert.NotNull(rb0.FocusVisualStyle);
            Assert.True(string.IsNullOrEmpty(rb0.GroupName));

            var peer0 = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(rb0);
            var peer1 = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(rb1);
            Assert.NotNull(peer0);
            Assert.NotNull(peer1);

            Assert.Equal(System.Windows.Automation.Peers.AutomationControlType.RadioButton, peer0!.GetAutomationControlType());
            Assert.Equal(items[0].AutomationName, peer0.GetName());
            Assert.Equal(items[0].FullTooltip, peer0.GetHelpText());

            var sel0 = peer0.GetPattern(System.Windows.Automation.Peers.PatternInterface.SelectionItem)
                as System.Windows.Automation.Provider.ISelectionItemProvider;
            var sel1 = peer1!.GetPattern(System.Windows.Automation.Peers.PatternInterface.SelectionItem)
                as System.Windows.Automation.Provider.ISelectionItemProvider;
            Assert.NotNull(sel0);
            Assert.NotNull(sel1);

            Assert.False(sel0!.IsSelected);
            Assert.False(sel1!.IsSelected);
            Assert.False(confirmBtn.IsEnabled);

            // Programmatic UIA Select() on first tile selects it and enables ConfirmButton
            sel0.Select();
            PumpModalDispatcher();
            Assert.True(sel0.IsSelected);
            Assert.True(items[0].IsSelected);
            Assert.False(sel1.IsSelected);
            Assert.False(items[1].IsSelected);
            Assert.True(confirmBtn.IsEnabled);

            // Programmatic UIA Select() on second tile switches single selection cleanly
            sel1.Select();
            PumpModalDispatcher();
            Assert.False(sel0.IsSelected);
            Assert.False(items[0].IsSelected);
            Assert.True(sel1.IsSelected);
            Assert.True(items[1].IsSelected);
            Assert.True(confirmBtn.IsEnabled);
        }
        finally
        {
            if (dlg.IsVisible)
                dlg.Close();
        }
    });
});

LiveRegionNoticeTests.Register(testRunner, repoRoot);
testRunner.Add("ModalAccessibility.AnnouncementWindow_KeyboardScrollUnlockAndEscapeDismissal", () =>
{
    modalStaRunner.Run(() =>
    {
        EnsureModalWpfResources();

        var longMarkdown = string.Join("\n\n", Enumerable.Range(1, 35).Select(i => $"### 公告段落 {i}\n- 这是用于测试键盘滚动与底部解锁的第 {i} 段公告内容。"));
        var longDoc = new AnnouncementDocument(
            AnnouncementKey: "test-long-announcement",
            RawMarkdown: longMarkdown,
            Sections:
            [
                new AnnouncementSection("全部公告", true, longMarkdown),
                new AnnouncementSection("次要分区", true, "### 次要分区\n- 简短内容"),
            ]);

        var win = new Haa.Wpf.Views.AnnouncementWindow(longDoc, requireScrollToBottom: true, initialChecked: false)
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };

        try
        {
            var scrollViewer = (System.Windows.Controls.ScrollViewer)win.FindName("ContentScrollViewer")!;
            var sectionList = (System.Windows.Controls.ListBox)win.FindName("SectionListBox")!;
            var confirmBtn = (System.Windows.Controls.Button)win.FindName("ConfirmButton")!;
            var doNotShowBox = (System.Windows.Controls.CheckBox)win.FindName("DoNotShowCheckBox")!;

            Assert.True(scrollViewer.Focusable);
            Assert.True(scrollViewer.IsTabStop);
            Assert.True(confirmBtn.IsDefault);
            Assert.False(confirmBtn.IsEnabled);
            Assert.False(doNotShowBox.IsEnabled);

            win.Show();
            PumpModalDispatcher();
            PumpModalDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);

            // Initial focus lands on ContentScrollViewer
            Assert.True(ReferenceEquals(System.Windows.Input.FocusManager.GetFocusedElement(win), scrollViewer));

            // Down / PageDown scroll ContentScrollViewer, Home returns to top, End reaches bottom and unlocks confirm
            Assert.True(win.HandlePreviewKey(System.Windows.Input.Key.PageDown));
            PumpModalDispatcher();
            Assert.True(scrollViewer.VerticalOffset > 0, $"Expected VerticalOffset > 0 after PageDown, got {scrollViewer.VerticalOffset}");

            Assert.True(win.HandlePreviewKey(System.Windows.Input.Key.Home));
            PumpModalDispatcher();
            Assert.Equal(0.0, scrollViewer.VerticalOffset);

            Assert.True(win.HandlePreviewKey(System.Windows.Input.Key.End));
            PumpModalDispatcher();
            Assert.True(win.HasScrolledToBottom);
            Assert.True(confirmBtn.IsEnabled);
            Assert.True(doNotShowBox.IsEnabled);

            // Arrow keys remain available to SectionListBox when SectionListBox has focus
            sectionList.Focus();
            Assert.False(win.HandlePreviewKey(System.Windows.Input.Key.Down));
        }
        finally
        {
            if (win.IsVisible)
                win.Close();
        }

        // Escape dismisses early without enabling DoNotShowAgain
        var escapeWin = new Haa.Wpf.Views.AnnouncementWindow(longDoc, requireScrollToBottom: true, initialChecked: false)
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };
        try
        {
            escapeWin.Show();
            PumpModalDispatcher();
            var escapeConfirm = (System.Windows.Controls.Button)escapeWin.FindName("ConfirmButton")!;
            Assert.False(escapeConfirm.IsEnabled);

            Assert.True(escapeWin.HandlePreviewKey(System.Windows.Input.Key.Escape));
            Assert.False(escapeWin.DoNotShowAgain);
            Assert.False(escapeWin.IsVisible);
        }
        finally
        {
            if (escapeWin.IsVisible)
                escapeWin.Close();
        }

        // Short announcement still unlocks automatically via CheckInitialFitIfNoScroll
        var shortDoc = new AnnouncementDocument(
            AnnouncementKey: "test-short-announcement",
            RawMarkdown: "### 短公告\n- 一行内容",
            Sections: [new AnnouncementSection("全部公告", true, "### 短公告\n- 一行内容")]);
        var shortWin = new Haa.Wpf.Views.AnnouncementWindow(shortDoc, requireScrollToBottom: true, initialChecked: false)
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };
        try
        {
            shortWin.Show();
            PumpModalDispatcher();
            PumpModalDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);
            var shortConfirm = (System.Windows.Controls.Button)shortWin.FindName("ConfirmButton")!;
            Assert.True(shortConfirm.IsEnabled);
        }
        finally
        {
            if (shortWin.IsVisible)
                shortWin.Close();
        }
    });
});

testRunner.Add("ModalAccessibility.ImagePreviewDialog_CloseButtonFocusAndEscapeExit", () =>
{
    modalStaRunner.Run(() =>
    {
        EnsureModalWpfResources();

        var pixels = new byte[4 * 4 * 4];
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            4, 4, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32,
            null,
            pixels,
            4 * 4);
        bmp.Freeze();

        var dlg = new Haa.Wpf.Views.Controls.ImagePreviewDialog(bmp, "键盘可访问性测试")
        {
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };

        try
        {
            var previewContainer = (System.Windows.Controls.Border)dlg.FindName("PreviewContainer")!;
            var closeButton = (System.Windows.Controls.Button)dlg.FindName("CloseButton")!;

            Assert.True(previewContainer.Focusable);
            Assert.Equal(System.Windows.Visibility.Visible, closeButton.Visibility);
            Assert.True(closeButton.IsCancel);

            dlg.Show();
            PumpModalDispatcher();

            Assert.True(ReferenceEquals(System.Windows.Input.FocusManager.GetFocusedElement(dlg), closeButton));
            Assert.True(dlg.HandlePreviewKey(System.Windows.Input.Key.Escape));
            Assert.False(dlg.IsVisible);
        }
        finally
        {
            if (dlg.IsVisible)
                dlg.Close();
        }
    });
});

FormsContrastAndLabelsTests.Register(testRunner, repoRoot, interfaceDoc);
testRunner.AddAsync("Schedule.ForceStart_InterruptsSlowTeardown_SwitchesProfileAfterIdle_AndStartsQueuedRun", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-sched-force-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var adbFile = Path.Combine(tempDir, "adb.exe");
        File.WriteAllText(adbFile, "fake");

        var run1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowTeardownFinish = new ManualResetEventSlim(false);
        var teardownEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCount = 0;

        var session1 = new DisposableFakeSession(
            runTaskHandler: async (_, ct) =>
            {
                run1Started.TrySetResult();
                try { await Task.Delay(30000, ct); } catch (OperationCanceledException) { }
                return new MaaTaskRunResult(false, MaaStatus.Cancelled);
            },
            onDispose: () =>
            {
                teardownEntered.TrySetResult();
                allowTeardownFinish.Wait(TimeSpan.FromSeconds(10));
            });

        var session2 = new DisposableFakeSession(
            runTaskHandler: (_, _) =>
            {
                run2Started.TrySetResult();
                return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
            });

        var runtimeFactory = new FakeRuntimeFactory(() =>
        {
            var n = Interlocked.Increment(ref runCount);
            return n == 1 ? session1 : session2;
        });

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        configStore.Current.Update.AutoCheck = false;
        configStore.Current.Ui.AutoStartTasksOnLaunch = false;

        var profileA = configStore.Current.GetActiveProfile();
        profileA.Connection.AdbPath = adbFile;
        profileA.Connection.Address = "emulator-5554";
        foreach (var t in profileA.Tasks)
            t.Enabled = t.Entry == "Startup.Entry";

        var profileB = HaaProfile.CreateDefault("p_sched_target", "定时目标方案");
        LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profileB, interfaceDoc);
        profileB.Connection.AdbPath = adbFile;
        profileB.Connection.Address = "emulator-5554";
        foreach (var t in profileB.Tasks)
            t.Enabled = t.Entry == "Startup.Entry";
        configStore.Current.Profiles.Add(profileB);

        configStore.Current.Schedule.EnsureSlotCount();
        configStore.Current.Schedule.ForceStart = true;
        configStore.Current.Schedule.UseCustomProfilePerSlot = true;
        configStore.Current.Schedule.Slots[0].Enabled = true;
        configStore.Current.Schedule.Slots[0].Hour = 8;
        configStore.Current.Schedule.Slots[0].Minute = 30;
        configStore.Current.Schedule.Slots[0].ProfileId = profileB.Id;

        var discovery = new EmulatorDiscovery(env);
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        var clock = new DateTime(2026, 12, 23, 8, 30, 0, DateTimeKind.Local);
        using var vm = new MainViewModel(
            tempDir,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            runner,
            updateSvc,
            new ImmediateDispatcher(),
            dialogs,
            schedulerClock: () => clock);

        var run1UiTask = vm.TaskQueue.LinkStartOrStopAsync();
        Assert.True(ReferenceEquals(await Task.WhenAny(run1Started.Task, Task.Delay(5000)), run1Started.Task), "Run 1 did not start.");

        // Trigger ForceStart while Run 1 is active.
        var triggered = vm.Scheduler.EvaluateOnce();
        Assert.Equal(1, triggered.Count);

        // Wait until Run 1 enters teardown; profile must NOT have switched yet while Stopping.
        Assert.True(ReferenceEquals(await Task.WhenAny(teardownEntered.Task, Task.Delay(5000)), teardownEntered.Task), "Run 1 did not enter teardown.");
        Assert.Equal(RunnerPhase.Stopping, runner.Phase);
        Assert.Equal(profileA.Id, vm.Settings.ActiveProfile.Id);

        // Release teardown -> Run 1 finishes -> Idle -> switches to Profile B -> starts Run 2 automatically.
        allowTeardownFinish.Set();
        await run1UiTask;

        Assert.True(ReferenceEquals(await Task.WhenAny(run2Started.Task, Task.Delay(5000)), run2Started.Task), "Queued ForceStart run did not start after Idle.");
        Assert.Equal(profileB.Id, vm.Settings.ActiveProfile.Id);
        Assert.Equal(2, Volatile.Read(ref runCount));
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Schedule.ForceStart_CoalescesRapidTriggers_AndNonForceStartSkipsWhenBusy", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-sched-coalesce-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var adbFile = Path.Combine(tempDir, "adb.exe");
        File.WriteAllText(adbFile, "fake");

        var run1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRun1Exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCount = 0;

        var session = new FakeSession
        {
            RunTaskHandler = async (_, ct) =>
            {
                var n = Interlocked.Increment(ref runCount);
                if (n == 1)
                {
                    run1Started.TrySetResult();
                    await Task.WhenAny(allowRun1Exit.Task, Task.Delay(30000, ct));
                    return new MaaTaskRunResult(false, MaaStatus.Cancelled);
                }
                run2Done.TrySetResult();
                return new MaaTaskRunResult(true, MaaStatus.Succeeded);
            }
        };

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        configStore.Current.Update.AutoCheck = false;
        configStore.Current.Ui.AutoStartTasksOnLaunch = false;

        var profileA = configStore.Current.GetActiveProfile();
        profileA.Connection.AdbPath = adbFile;
        profileA.Connection.Address = "emulator-5554";
        foreach (var t in profileA.Tasks) t.Enabled = t.Entry == "Startup.Entry";

        var profileB = HaaProfile.CreateDefault("p_rapid_b", "方案B");
        LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profileB, interfaceDoc);
        profileB.Connection.AdbPath = adbFile;
        profileB.Connection.Address = "emulator-5554";
        foreach (var t in profileB.Tasks) t.Enabled = t.Entry == "Startup.Entry";
        configStore.Current.Profiles.Add(profileB);

        var profileC = HaaProfile.CreateDefault("p_rapid_c", "方案C");
        LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profileC, interfaceDoc);
        profileC.Connection.AdbPath = adbFile;
        profileC.Connection.Address = "emulator-5554";
        foreach (var t in profileC.Tasks) t.Enabled = t.Entry == "Startup.Entry";
        configStore.Current.Profiles.Add(profileC);

        configStore.Current.Schedule.EnsureSlotCount();
        configStore.Current.Schedule.UseCustomProfilePerSlot = true;

        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(repoRoot, runtimeFactory, discovery, agentLauncher: new FakeAgentLauncher(), postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);

        var run1Task = vm.TaskQueue.LinkStartOrStopAsync();
        Assert.True(ReferenceEquals(await Task.WhenAny(run1Started.Task, Task.Delay(5000)), run1Started.Task));

        // 1. Non-ForceStart while busy -> skips cleanly without stopping Run 1
        configStore.Current.Schedule.ForceStart = false;
        await vm.DispatchScheduledRunOnUiThreadAsync(0, new ScheduleSlotConfig { Enabled = true, ProfileId = profileB.Id }, null);
        Assert.Equal(RunnerPhase.Running, runner.Phase);

        // 2. Rapid ForceStart triggers -> coalesce to single latest (Profile C)
        configStore.Current.Schedule.ForceStart = true;
        await vm.DispatchScheduledRunOnUiThreadAsync(0, new ScheduleSlotConfig { Enabled = true, ProfileId = profileB.Id }, null);
        await vm.DispatchScheduledRunOnUiThreadAsync(1, new ScheduleSlotConfig { Enabled = true, ProfileId = profileC.Id }, null);

        allowRun1Exit.TrySetResult();
        await run1Task;

        Assert.True(ReferenceEquals(await Task.WhenAny(run2Done.Task, Task.Delay(5000)), run2Done.Task));
        await Task.Delay(120);
        Assert.Equal(profileC.Id, vm.Settings.ActiveProfile.Id);
        Assert.Equal(2, Volatile.Read(ref runCount));
    }
    finally { Cleanup(tempDir); }
});

testRunner.AddAsync("Schedule.DispatchScheduledRun_IsolatesExceptionsAndLogsErrorWithoutThrowing", async () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.Settings.ScheduleForceStart = true;
        vm.Settings.ScheduleShowWindowBeforeForceStart = true;
        vm.BringToFrontRequested += () => throw new InvalidOperationException("Simulated dispatch failure");

        // Must NOT throw (would otherwise hit App.OnDispatcherUnhandledException -> MessageBox.Show)
        await vm.DispatchScheduledRunOnUiThreadAsync(0, new ScheduleSlotConfig { Enabled = true, Hour = 9, Minute = 0 }, null);

        Assert.True(
            vm.TaskQueue.VisibleLogs.Any(l => l.Level == LogLevel.Error && l.Message.Contains("Simulated dispatch failure")),
            "Expected fault-isolated scheduled dispatch to log an error entry.");
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("ActiveRunLocks.TaskQueueCommandsAndSettingsProfileGuards_DisableDuringRunAndReenableOnIdle", async () =>
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-active-locks-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
        var adbFile = Path.Combine(tempDir, "adb.exe");
        File.WriteAllText(adbFile, "fake");

        var runStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession
        {
            RunTaskHandler = async (_, _) =>
            {
                runStarted.TrySetResult();
                await allowFinish.Task;
                return new MaaTaskRunResult(true, MaaStatus.Succeeded);
            }
        };

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        configStore.Current.Update.AutoCheck = false;
        configStore.Current.Ui.AutoStartTasksOnLaunch = false;

        var profileA = configStore.Current.GetActiveProfile();
        profileA.Connection.AdbPath = adbFile;
        profileA.Connection.Address = "emulator-5554";
        foreach (var t in profileA.Tasks) t.Enabled = t.Entry == "Startup.Entry";

        var profileB = HaaProfile.CreateDefault("p_lock_b", "锁定测试方案B");
        LegacyConfigMigrator.EnsureProfileTasksMatchInterface(profileB, interfaceDoc);
        configStore.Current.Profiles.Add(profileB);

        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(repoRoot, runtimeFactory, discovery, agentLauncher: new FakeAgentLauncher(), postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);

        var firstTask = vm.TaskQueue.Tasks[0];
        var firstTemplate = interfaceDoc.Tasks[0];

        // Idle state: all queue mutation commands & profile commands are enabled
        Assert.True(vm.TaskQueue.AddTaskCommand.CanExecute(firstTemplate));
        Assert.True(vm.TaskQueue.DuplicateTaskCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.RenameTaskCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.DeleteTaskCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.MoveTaskUpCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.MoveTaskDownCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.SelectAllCommand.CanExecute(null));
        Assert.True(vm.TaskQueue.ClearSelectionCommand.CanExecute(null));
        Assert.True(vm.Settings.DeleteProfileCommand.CanExecute(null));
        Assert.True(vm.Settings.CreateProfileCommand.CanExecute(null));
        Assert.True(vm.Settings.RenameProfileCommand.CanExecute(null));

        // Start active run
        var runTask = vm.TaskQueue.LinkStartOrStopAsync();
        Assert.True(ReferenceEquals(await Task.WhenAny(runStarted.Task, Task.Delay(5000)), runStarted.Task));
        Assert.True(vm.TaskQueue.IsRunning);

        // Active run: all 8 queue mutation commands must return false from CanExecute
        Assert.False(vm.TaskQueue.AddTaskCommand.CanExecute(firstTemplate));
        Assert.False(vm.TaskQueue.DuplicateTaskCommand.CanExecute(firstTask));
        Assert.False(vm.TaskQueue.RenameTaskCommand.CanExecute(firstTask));
        Assert.False(vm.TaskQueue.DeleteTaskCommand.CanExecute(firstTask));
        Assert.False(vm.TaskQueue.MoveTaskUpCommand.CanExecute(firstTask));
        Assert.False(vm.TaskQueue.MoveTaskDownCommand.CanExecute(firstTask));
        Assert.False(vm.TaskQueue.SelectAllCommand.CanExecute(null));
        Assert.False(vm.TaskQueue.ClearSelectionCommand.CanExecute(null));

        // Active run: SettingsViewModel rejects ActiveProfile switch and disables profile commands
        Assert.True(vm.Settings.IsRunnerBusy);
        Assert.False(vm.Settings.CanEditProfiles);
        Assert.False(vm.Settings.CreateProfileCommand.CanExecute(null));
        Assert.False(vm.Settings.RenameProfileCommand.CanExecute(null));
        Assert.False(vm.Settings.DeleteProfileCommand.CanExecute(null));

        vm.Settings.ActiveProfile = profileB;
        Assert.Equal(profileA.Id, vm.Settings.ActiveProfile.Id);

        // Complete run -> Idle: commands and profile switching re-enable
        allowFinish.TrySetResult();
        await runTask;
        Assert.False(vm.TaskQueue.IsRunning);

        Assert.True(vm.TaskQueue.AddTaskCommand.CanExecute(firstTemplate));
        Assert.True(vm.TaskQueue.DuplicateTaskCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.RenameTaskCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.DeleteTaskCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.MoveTaskUpCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.MoveTaskDownCommand.CanExecute(firstTask));
        Assert.True(vm.TaskQueue.SelectAllCommand.CanExecute(null));
        Assert.True(vm.TaskQueue.ClearSelectionCommand.CanExecute(null));

        Assert.False(vm.Settings.IsRunnerBusy);
        Assert.True(vm.Settings.CanEditProfiles);
        Assert.True(vm.Settings.DeleteProfileCommand.CanExecute(null));
        vm.Settings.ActiveProfile = profileB;
        Assert.Equal(profileB.Id, vm.Settings.ActiveProfile.Id);
    }
    finally { Cleanup(tempDir); }
});

testRunner.Add("TaskQueue.RemainingApPreset_AddsConfiguredCombatTaskAndCompilesCleanly", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var preset = vm.TaskQueue.TaskTemplates.FirstOrDefault(t =>
            string.Equals(t.Id, TaskPresetCatalog.RemainingApPresetId, StringComparison.Ordinal));
        Assert.NotNull(preset);
        Assert.Equal("剩余体力", preset!.Label);
        Assert.True(vm.TaskQueue.AddTaskCommand.CanExecute(preset));

        var countBefore = vm.TaskQueue.Tasks.Count;
        vm.TaskQueue.AddTaskCommand.Execute(preset);
        Assert.Equal(countBefore + 1, vm.TaskQueue.Tasks.Count);

        var added = vm.TaskQueue.Tasks[^1];
        Assert.Equal("剩余体力", added.DisplayName);
        Assert.Equal("Combat.Entry", added.TaskTypeId);
        Assert.True(added.IsEnabled);
        Assert.Equal("challenge_count", added.Model.Options["challenge_goal"].Value);
        Assert.Equal("1", added.Model.Options["challenge_goal_count_value"].Inputs!["challenge_goal_value"]);

        var compiled = OptionCompiler.CompileTaskOverride(interfaceDoc, added.Model.Entry, added.Model.Options);
        Assert.Equal(0, compiled.ValidationErrors.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Settings.RapidCategorySwitching_CoalescesScrollAndEmitsZeroFilterChurn", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var sectionPropsChanged = 0;
        var scrolledKeys = new List<string>();
        vm.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null && e.PropertyName.EndsWith("SectionVisible", StringComparison.Ordinal))
                sectionPropsChanged++;
        };
        vm.Settings.ScrollToSectionRequested += key => scrolledKeys.Add(key);

        foreach (var cat in vm.Settings.Categories.Where(c => !c.IsAdvanced))
            vm.Settings.SelectedCategory = cat;
        foreach (var cat in vm.Settings.Categories.Where(c => !c.IsAdvanced).Reverse())
            vm.Settings.SelectedCategory = cat;

        Assert.Equal(0, sectionPropsChanged);
        Assert.True(scrolledKeys.Count >= 8);
    }
    finally { Cleanup(dir); }

    modalStaRunner.Run(() =>
    {
        EnsureModalWpfResources();
        using var vm = CreateMainVm(out var dir, out _, out _, out _);
        var view = new Haa.Wpf.Views.SettingsView { DataContext = vm.Settings };
        var host = new System.Windows.Window
        {
            Content = view,
            Width = 980,
            Height = 660,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
        };

        try
        {
            host.Show();
            host.UpdateLayout();
            PumpModalDispatcher();

            var sv = (System.Windows.Controls.ScrollViewer)view.FindName("SettingsScrollViewer")!;
            Assert.NotNull(sv);

            // Rapidly cycle categories including a collapsed section and verify final offset targets the last category cleanly
            vm.Settings.IsAboutExpanded = false;
            PumpModalDispatcher();

            vm.Settings.SelectedCategory = vm.Settings.Categories.First(c => c.Key == "UiAndLog");
            vm.Settings.SelectedCategory = vm.Settings.Categories.First(c => c.Key == "Schedule");
            vm.Settings.SelectedCategory = vm.Settings.Categories.First(c => c.Key == "About");
            PumpModalDispatcher(System.Windows.Threading.DispatcherPriority.Loaded);

            Assert.True(vm.Settings.IsAboutExpanded, "Collapsed target section should expand on category selection.");
            Assert.True(sv.VerticalOffset >= 0);

            vm.Settings.SelectedCategory = vm.Settings.Categories.First(c => c.Key == "Connection");
            PumpModalDispatcher(System.Windows.Threading.DispatcherPriority.Loaded);
            Assert.True(sv.VerticalOffset < 20.0, $"Expected scroll back to top for Connection, got {sv.VerticalOffset}");
        }
        finally
        {
            if (host.IsVisible)
                host.Close();
            Cleanup(dir);
        }
    });
});

DecorativeTooltipAndHeartpickFocusTests.Register(testRunner, repoRoot);
return await testRunner.RunAsync();

sealed class DisposableFakeSession(
    Func<string, CancellationToken, Task<MaaTaskRunResult>> runTaskHandler,
    Action? onDispose = null) : IMaaSession
{
    public string FrameworkVersion => "6.0.0-wpf-test";
    public bool IsConnected { get; private set; }
    public bool IsAgentConnected { get; private set; }
    public event Action<MaaEventMessage>? TaskerEvent { add { } remove { } }
    public void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw) { }
    public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default) { IsConnected = true; return Task.FromResult(true); }
    public string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000) => "45678";
    public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default) { IsAgentConnected = true; return Task.FromResult(true); }
    public void DisconnectAgent() => IsAgentConnected = false;
    public Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default)
        => runTaskHandler(entry, ct);
    public void PostStop() { }
    public Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<MaaImageFrame?>(null);
    public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320) => null;
    public (int Width, int Height)? GetResolution() => (1280, 720);
    public void Dispose() => onDispose?.Invoke();
}

sealed class InlineScheduledTaskRunner : IScheduledTaskCommandRunner
{
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<ScheduledTaskCommandResult>> _handler;

    public InlineScheduledTaskRunner(Func<string, IReadOnlyList<string>, ScheduledTaskCommandResult> handler)
        => _handler = (file, args, _) => Task.FromResult(handler(file, args));

    public InlineScheduledTaskRunner(Func<string, IReadOnlyList<string>, CancellationToken, Task<ScheduledTaskCommandResult>> handler)
        => _handler = handler;

    public Task<ScheduledTaskCommandResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
        => _handler(fileName, arguments, ct);
}

sealed class InlineRouteHttpHandler(Func<string, (HttpStatusCode Status, byte[] Body, string MediaType)> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.AbsoluteUri ?? "";
        var (status, body, mediaType) = responder(url);
        var resp = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
        resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        resp.Content.Headers.ContentLength = body.Length;
        return Task.FromResult(resp);
    }
}

sealed class ManualQueueDispatcher : IUiDispatcher
{
    private readonly Queue<Action> _queue = new();

    public bool IsPaused { get; set; }

    public bool CheckAccess() => true;

    public void Invoke(Action action) => action();

    public void BeginInvoke(Action action, System.Windows.Threading.DispatcherPriority priority = System.Windows.Threading.DispatcherPriority.Normal)
    {
        if (!IsPaused)
        {
            action();
            return;
        }
        lock (_queue)
            _queue.Enqueue(action);
    }

    public int FlushAll()
    {
        int executed = 0;
        while (true)
        {
            Action? next;
            lock (_queue)
                next = _queue.Count > 0 ? _queue.Dequeue() : null;
            if (next is null)
                break;
            next();
            executed++;
        }
        return executed;
    }
}

sealed class SharedStaRunner
{
    private readonly BlockingCollection<(Action Work, ManualResetEventSlim Done, Action<Exception> OnError)> _work = new();
    private readonly Thread _thread;

    public SharedStaRunner()
    {
        _thread = new Thread(() =>
        {
            foreach (var item in _work.GetConsumingEnumerable())
            {
                try
                {
                    item.Work();
                }
                catch (Exception ex)
                {
                    item.OnError(ex);
                }
                finally
                {
                    item.Done.Set();
                }
            }
        })
        {
            IsBackground = true,
            Name = "ModalAccessibilityStaTestThread",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Run(Action action)
    {
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        _work.Add((action, done, ex => captured = ex));
        done.Wait();
        if (captured is not null)
            throw new Exception("STA modal accessibility test failed", captured);
    }
}
