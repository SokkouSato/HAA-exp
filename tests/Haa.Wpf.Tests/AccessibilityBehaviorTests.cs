using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Media;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;
using Haa.Wpf.Views;

namespace Haa.Wpf.Tests;

public static class AccessibilityBehaviorTests
{
    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        runner.Add("Accessibility.LiveRegionTracker_DeduplicatesAndResetsOnHideOrClear", () =>
        {
            var tracker = new LiveRegionAnnouncementTracker();

            // Empty or whitespace never announces
            Assert.False(tracker.TryConsumeForAnnouncement("", isVisible: true));
            Assert.False(tracker.TryConsumeForAnnouncement("   ", isVisible: true));

            // Hidden element never announces
            Assert.False(tracker.TryConsumeForAnnouncement("连接成功", isVisible: false));

            // First visible non-empty text announces
            Assert.True(tracker.TryConsumeForAnnouncement("连接成功", isVisible: true));

            // Identical text while still visible is deduplicated
            Assert.False(tracker.TryConsumeForAnnouncement("连接成功", isVisible: true));
            Assert.False(tracker.TryConsumeForAnnouncement("  连接成功  ", isVisible: true));

            // Changed text announces
            Assert.True(tracker.TryConsumeForAnnouncement("连接失败", isVisible: true));

            // Hiding resets deduplication so reappearance of identical text announces again
            Assert.False(tracker.TryConsumeForAnnouncement("连接失败", isVisible: false));
            Assert.True(tracker.TryConsumeForAnnouncement("连接失败", isVisible: true));

            // Clearing text resets deduplication as well
            Assert.False(tracker.TryConsumeForAnnouncement("", isVisible: true));
            Assert.True(tracker.TryConsumeForAnnouncement("连接失败", isVisible: true));
        });

        runner.Add("Accessibility.ToastTiming_ResolvesErrorPersistenceAndUserDurationScaling", () =>
        {
            // Error toasts stay persistent (0) by default unless caller passes positive override
            Assert.Equal(0.0, ToastTimingController.ResolveDurationSeconds(
                isError: true, callerDurationOverride: null, disableAutoDismiss: false, configuredInfoDurationSeconds: 3.0));
            Assert.Equal(6.0, ToastTimingController.ResolveDurationSeconds(
                isError: true, callerDurationOverride: 6.0, disableAutoDismiss: false, configuredInfoDurationSeconds: 3.0));
            Assert.Equal(0.0, ToastTimingController.ResolveDurationSeconds(
                isError: true, callerDurationOverride: 0.0, disableAutoDismiss: false, configuredInfoDurationSeconds: 3.0));

            // Info toasts respect DisableToastAutoDismiss and clamp duration to [3, 30] (up to 10x default)
            Assert.Equal(3.0, ToastTimingController.ResolveDurationSeconds(
                isError: false, callerDurationOverride: null, disableAutoDismiss: false, configuredInfoDurationSeconds: 3.0));
            Assert.Equal(30.0, ToastTimingController.ResolveDurationSeconds(
                isError: false, callerDurationOverride: null, disableAutoDismiss: false, configuredInfoDurationSeconds: 30.0));
            Assert.Equal(30.0, ToastTimingController.ResolveDurationSeconds(
                isError: false, callerDurationOverride: null, disableAutoDismiss: false, configuredInfoDurationSeconds: 99.0));
            Assert.Equal(3.0, ToastTimingController.ResolveDurationSeconds(
                isError: false, callerDurationOverride: null, disableAutoDismiss: false, configuredInfoDurationSeconds: 0.5));
            Assert.Equal(0.0, ToastTimingController.ResolveDurationSeconds(
                isError: false, callerDurationOverride: null, disableAutoDismiss: true, configuredInfoDurationSeconds: 15.0));
            Assert.Equal(0.0, ToastTimingController.ResolveDurationSeconds(
                isError: false, callerDurationOverride: 0.0, disableAutoDismiss: false, configuredInfoDurationSeconds: 15.0));
        });

        runner.Add("Accessibility.ToastTiming_PausesOnHoverAndFocusAndResumesRemainingTime", () =>
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var startedIntervals = new List<TimeSpan>();
            var stopCount = 0;

            var controller = new ToastTimingController(
                startTimer: interval => startedIntervals.Add(interval),
                stopTimer: () => stopCount++,
                utcNow: () => now);

            // Show 10s info toast -> starts immediately
            controller.Show(10.0);
            Assert.True(controller.IsVisible);
            Assert.True(controller.IsTimerRunning);
            Assert.Equal(1, startedIntervals.Count);
            Assert.Equal(TimeSpan.FromSeconds(10), startedIntervals[0]);

            // Advance 3s, hover pointer -> pauses with 7s remaining
            now = now.AddSeconds(3);
            controller.SetPointerOver(true);
            Assert.True(controller.IsPaused);
            Assert.False(controller.IsTimerRunning);
            Assert.Equal(1, stopCount);
            Assert.Equal(TimeSpan.FromSeconds(7), controller.RemainingDuration);

            // Keyboard focus enters while still hovered -> stays paused
            now = now.AddSeconds(5);
            controller.SetKeyboardFocusWithin(true);
            Assert.True(controller.IsPaused);
            Assert.False(controller.IsTimerRunning);

            // Pointer leaves while keyboard focus is still inside -> stays paused
            controller.SetPointerOver(false);
            Assert.True(controller.IsPaused);
            Assert.False(controller.IsTimerRunning);
            Assert.Equal(1, startedIntervals.Count);

            // Keyboard focus leaves -> resumes with 7s remaining
            controller.SetKeyboardFocusWithin(false);
            Assert.False(controller.IsPaused);
            Assert.True(controller.IsTimerRunning);
            Assert.Equal(2, startedIntervals.Count);
            Assert.Equal(TimeSpan.FromSeconds(7), startedIntervals[1]);

            // Dismissing stops timer and prevents subsequent resume
            controller.Dismiss();
            Assert.False(controller.IsVisible);
            Assert.False(controller.IsTimerRunning);
            controller.SetPointerOver(true);
            controller.SetPointerOver(false);
            Assert.Equal(2, startedIntervals.Count);
        });

        runner.Add("Accessibility.OptionInputItemViewModel_ExposesINotifyDataErrorInfo", () =>
        {
            var spec = new InterfaceInputField(
                Name: "挑战次数",
                Label: "挑战次数",
                Description: "",
                Default: "1",
                PipelineType: "int",
                Verify: "^[0-9]+$");

            var item = new OptionInputItemViewModel(spec, "1", (_, _) => { });
            Assert.False(item.HasErrors);
            Assert.False(item.HasValidationError);

            var changedProps = new List<string?>();
            ((INotifyDataErrorInfo)item).ErrorsChanged += (_, e) => changedProps.Add(e.PropertyName);

            item.Text = "abc";
            Assert.True(item.HasErrors);
            Assert.True(item.HasValidationError);
            var errors = item.GetErrors(nameof(OptionInputItemViewModel.Text)).Cast<string>().ToList();
            Assert.Equal(1, errors.Count);
            Assert.Contains("^[0-9]+$", errors[0]);
            Assert.True(changedProps.Contains(nameof(OptionInputItemViewModel.Text)));

            changedProps.Clear();
            item.Text = "5";
            Assert.False(item.HasErrors);
            Assert.False(item.HasValidationError);
            Assert.Equal(0, item.GetErrors(nameof(OptionInputItemViewModel.Text)).Cast<string>().Count());
            Assert.True(changedProps.Contains(nameof(OptionInputItemViewModel.Text)));
        });

        runner.Add("Accessibility.CopilotViewModel_ExposesINotifyDataErrorInfoForAllValidatedFields", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-a11y-copilot-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var vm = new CopilotViewModel(dir, new FakeDialogService());
                var changedProps = new List<string?>();
                ((INotifyDataErrorInfo)vm).ErrorsChanged += (_, e) => changedProps.Add(e.PropertyName);

                Assert.False(vm.HasErrors);

                // 1. FilterExpression validation
                vm.UseCustomFilterExpression = true;
                vm.FilterExpression = "CHAR ~= \"[bad";
                Assert.True(vm.HasErrors);
                Assert.True(vm.GetErrors(nameof(CopilotViewModel.FilterExpression)).Cast<string>().Any());
                Assert.True(changedProps.Contains(nameof(CopilotViewModel.FilterExpression)));

                vm.UseCustomFilterExpression = false;
                Assert.False(vm.GetErrors(nameof(CopilotViewModel.FilterExpression)).Cast<string>().Any());

                // 2. SortExpression validation
                changedProps.Clear();
                vm.TieBreakerMode = "expression";
                vm.SortExpression = "min(ATK)";
                Assert.True(vm.HasErrors);
                Assert.True(vm.GetErrors(nameof(CopilotViewModel.SortExpression)).Cast<string>().Any());
                Assert.True(changedProps.Contains(nameof(CopilotViewModel.SortExpression)));

                vm.SortExpression = "0.4 * HP + 0.6 * ATK";
                Assert.False(vm.GetErrors(nameof(CopilotViewModel.SortExpression)).Cast<string>().Any());

                // 3. FightScriptText validation
                changedProps.Clear();
                vm.FightScriptText = "{ invalid json";
                Assert.True(vm.HasErrors);
                Assert.True(vm.GetErrors(nameof(CopilotViewModel.FightScriptText)).Cast<string>().Any());
                Assert.True(changedProps.Contains(nameof(CopilotViewModel.FightScriptText)));

                vm.FightScriptText = "";
                Assert.False(vm.HasErrors);
                Assert.False(vm.GetErrors(nameof(CopilotViewModel.FightScriptText)).Cast<string>().Any());
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Accessibility.SettingsToastPreferences_ClampAndPropagateToMainViewModel", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"haa-a11y-settings-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var configStore = new ConfigStore(dir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var env = new FakeEmulatorEnv();
                var discovery = new EmulatorDiscovery(env);
                var runtimeFactory = new FakeRuntimeFactory(new FakeSession());
                var taskRunner = new TaskRunner(dir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
                var updateSvc = new UpdateService(dir, "2.0.0");

                using var mainVm = new MainViewModel(
                    dir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    new FakeDialogService());

                Assert.False(mainVm.DisableToastAutoDismiss);
                Assert.Equal(3.0, mainVm.InfoToastDurationSeconds);

                mainVm.Settings.InfoToastDurationSeconds = 30.0;
                Assert.Equal(30.0, mainVm.InfoToastDurationSeconds);

                mainVm.Settings.InfoToastDurationSeconds = 100.0;
                Assert.Equal(30.0, mainVm.Settings.InfoToastDurationSeconds);

                mainVm.Settings.InfoToastDurationSeconds = 1.0;
                Assert.Equal(3.0, mainVm.Settings.InfoToastDurationSeconds);

                mainVm.Settings.DisableToastAutoDismiss = true;
                Assert.True(mainVm.DisableToastAutoDismiss);
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        });

        runner.Add("Accessibility.WcagContrastHelper_EnforcesAaTextAndUiContrastAcrossAllPresetsAndExtremes", () =>
        {
            var testAccents = new[]
            {
                Color.FromRgb(0x00, 0x67, 0xC0),
                Color.FromRgb(0x00, 0x78, 0xD4),
                Color.FromRgb(0x00, 0xB7, 0xC3),
                Color.FromRgb(0x10, 0x7C, 0x10),
                Color.FromRgb(0xE3, 0x00, 0x8C),
                Color.FromRgb(0xD1, 0x34, 0x38),
                Color.FromRgb(0xCA, 0x50, 0x10),
                Color.FromRgb(0x87, 0x64, 0xB8),
                Color.FromRgb(0xFF, 0xFF, 0x00),
                Color.FromRgb(0x00, 0x00, 0x00),
                Color.FromRgb(0xFF, 0xFF, 0xFF),
            };

            foreach (var accent in testAccents)
            {
                foreach (var isDark in new[] { false, true })
                {
                    var surface = isDark ? WcagContrastHelper.DarkSurface : WcagContrastHelper.LightSurface;
                    var tokens = WcagContrastHelper.DeriveAccentTokens(accent, isDark);

                    Assert.True(
                        WcagContrastHelper.ContrastRatio(tokens.OnAccent, tokens.AccentFill) >= 4.5,
                        $"OnAccent contrast failed for {accent} (isDark={isDark})");
                    Assert.True(
                        WcagContrastHelper.ContrastRatio(tokens.OnAccentHover, tokens.AccentHoverFill) >= 4.5,
                        $"OnAccentHover contrast failed for {accent} (isDark={isDark})");
                    Assert.True(
                        WcagContrastHelper.ContrastRatio(tokens.AccentText, surface) >= 4.5,
                        $"AccentText vs Surface contrast failed for {accent} (isDark={isDark})");
                    Assert.True(
                        WcagContrastHelper.ContrastRatio(tokens.AccentText, tokens.AccentSoft) >= 4.5,
                        $"AccentText vs AccentSoft contrast failed for {accent} (isDark={isDark})");
                    Assert.True(
                        WcagContrastHelper.ContrastRatio(tokens.AccentBorder, surface) >= 3.0,
                        $"AccentBorder vs Surface contrast failed for {accent} (isDark={isDark})");
                    Assert.True(
                        WcagContrastHelper.ContrastRatio(tokens.FocusRing, surface) >= 3.0,
                        $"FocusRing vs Surface contrast failed for {accent} (isDark={isDark})");
                }
            }
        });

        runner.Add("Accessibility.AnnouncementWindow_MapsMarkdownHeadingLevelsToUia", () =>
        {
            Assert.Equal(AutomationHeadingLevel.Level1, AnnouncementWindow.ResolveMarkdownHeadingLevel("# 标题"));
            Assert.Equal(AutomationHeadingLevel.Level2, AnnouncementWindow.ResolveMarkdownHeadingLevel("## 二级标题"));
            Assert.Equal(AutomationHeadingLevel.Level3, AnnouncementWindow.ResolveMarkdownHeadingLevel("### 三级标题"));
            Assert.Equal(AutomationHeadingLevel.Level4, AnnouncementWindow.ResolveMarkdownHeadingLevel("#### 四级标题"));
            Assert.Equal(AutomationHeadingLevel.None, AnnouncementWindow.ResolveMarkdownHeadingLevel("普通段落"));
            Assert.Equal(AutomationHeadingLevel.None, AnnouncementWindow.ResolveMarkdownHeadingLevel(""));
        });

        runner.Add("Accessibility.StatusConverters_ProvideNonColorLabelsAndGeometries", () =>
        {
            var taskLabel = new TaskStateToLabelConverter();
            Assert.Equal("运行中", taskLabel.Convert(TaskRunState.Running, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("已完成", taskLabel.Convert(TaskRunState.Succeeded, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("失败", taskLabel.Convert(TaskRunState.Failed, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("已停止", taskLabel.Convert(TaskRunState.Stopped, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("已跳过", taskLabel.Convert(TaskRunState.Skipped, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("等待中", taskLabel.Convert(TaskRunState.Pending, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("等待中", taskLabel.Convert(null, typeof(string), null!, CultureInfo.InvariantCulture));

            var taskGeometry = new TaskStateToGeometryConverter();
            Assert.True(taskGeometry.Convert(TaskRunState.Running, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(taskGeometry.Convert(TaskRunState.Succeeded, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(taskGeometry.Convert(TaskRunState.Failed, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(taskGeometry.Convert(TaskRunState.Stopped, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(taskGeometry.Convert(TaskRunState.Skipped, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(taskGeometry.Convert(TaskRunState.Pending, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(taskGeometry.Convert(null, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);

            var logLabel = new LogLevelToLabelConverter();
            Assert.Equal("调试", logLabel.Convert(LogLevel.Debug, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("成功", logLabel.Convert(LogLevel.Success, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("警告", logLabel.Convert(LogLevel.Warning, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("错误", logLabel.Convert(LogLevel.Error, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("信息", logLabel.Convert(LogLevel.Info, typeof(string), null!, CultureInfo.InvariantCulture));
            Assert.Equal("信息", logLabel.Convert(null, typeof(string), null!, CultureInfo.InvariantCulture));

            var logGeometry = new LogLevelToGeometryConverter();
            Assert.True(logGeometry.Convert(LogLevel.Debug, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(logGeometry.Convert(LogLevel.Success, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(logGeometry.Convert(LogLevel.Warning, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(logGeometry.Convert(LogLevel.Error, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(logGeometry.Convert(LogLevel.Info, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);
            Assert.True(logGeometry.Convert(null, typeof(Geometry), null!, CultureInfo.InvariantCulture) is Geometry);

            var eq = new EqualsIgnoreCaseConverter();
            Assert.Equal(true, eq.Convert(new object[] { "#0067C0", "#0067c0" }, typeof(bool), null!, CultureInfo.InvariantCulture));
            Assert.Equal(false, eq.Convert(new object[] { "#0067C0", "#107C10" }, typeof(bool), null!, CultureInfo.InvariantCulture));
        });

        runner.Add("Accessibility.SettingsView_AllowsBringIntoViewOnlyForKeyboardFocus", () =>
        {
            var control = new object();
            var other = new object();
            Assert.True(SettingsView.ShouldAllowBringIntoView(control, control));
            Assert.False(SettingsView.ShouldAllowBringIntoView(control, other));
            Assert.False(SettingsView.ShouldAllowBringIntoView(control, null));
            Assert.False(SettingsView.ShouldAllowBringIntoView(null, control));
        });

        runner.Add("Accessibility.StaticXamlGuards_NoForbiddenFocusSuppressionTabTrapsOrSub24Targets", () =>
        {
            var wpfRoot = Path.Combine(repoRoot, "src", "Haa.Wpf");
            var copilotXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "CopilotView.xaml"));
            Assert.False(copilotXaml.Contains("AcceptsTab=\"True\"", StringComparison.Ordinal),
                "CopilotView.xaml must not set AcceptsTab=\"True\" (keyboard Tab trap).");
            Assert.False(copilotXaml.Contains("FocusVisualStyle=\"{x:Null}\"", StringComparison.Ordinal),
                "CopilotView.xaml must not suppress FocusVisualStyle.");

            var settingsXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "SettingsView.xaml"));
            Assert.False(Regex.IsMatch(settingsXaml, @"<Button[^>]*Focusable=""False"""),
                "SettingsView.xaml must not set Focusable=\"False\" on interactive Buttons.");

            var helpBadgeXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "Controls", "HelpBadge.xaml"));
            Assert.Contains("<ToggleButton", helpBadgeXaml);
            Assert.Contains("<Popup", helpBadgeXaml);
        });
    }
}
