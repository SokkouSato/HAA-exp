using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels.Tools;
using Haa.Wpf.Views.Tools;

namespace Haa.Wpf.Tests;

public static class DecorativeTooltipAndHeartpickFocusTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        runner.Add("Accessibility.IsDecorative_SetsAndClearsOffscreenBehaviorAndHitTesting", () =>
        {
            RunOnSta(() =>
            {
                var image = new Image();
                Assert.Equal(IsOffscreenBehavior.Default, AutomationProperties.GetIsOffscreenBehavior(image));
                Assert.True(image.IsHitTestVisible);

                AccessibilityHelper.SetIsDecorative(image, true);
                Assert.Equal(IsOffscreenBehavior.Offscreen, AutomationProperties.GetIsOffscreenBehavior(image));
                Assert.Equal(string.Empty, AutomationProperties.GetName(image));
                Assert.Equal(string.Empty, AutomationProperties.GetHelpText(image));
                Assert.False(image.IsHitTestVisible);
                Assert.False(image.Focusable);

                AccessibilityHelper.SetIsDecorative(image, false);
                Assert.Equal(DependencyProperty.UnsetValue, image.ReadLocalValue(AutomationProperties.IsOffscreenBehaviorProperty));
                Assert.Equal(DependencyProperty.UnsetValue, image.ReadLocalValue(AutomationProperties.NameProperty));
                Assert.Equal(DependencyProperty.UnsetValue, image.ReadLocalValue(AutomationProperties.HelpTextProperty));
                Assert.Equal(DependencyProperty.UnsetValue, image.ReadLocalValue(UIElement.IsHitTestVisibleProperty));
                Assert.Equal(DependencyProperty.UnsetValue, image.ReadLocalValue(UIElement.FocusableProperty));
                Assert.Equal(IsOffscreenBehavior.Default, AutomationProperties.GetIsOffscreenBehavior(image));
                Assert.True(image.IsHitTestVisible);

                var glyph = new TextBlock { Text = "?" };
                AccessibilityHelper.SetIsDecorative(glyph, true);
                Assert.Equal(IsOffscreenBehavior.Offscreen, AutomationProperties.GetIsOffscreenBehavior(glyph));
                Assert.Equal(string.Empty, AutomationProperties.GetName(glyph));
                Assert.False(glyph.IsHitTestVisible);
                Assert.False(glyph.Focusable);
            });
        });

        runner.Add("Accessibility.StaticXamlGuards_DecorativeIconsHiddenAndInformativeImagesPreserved", () =>
        {
            var wpfRoot = Path.Combine(repoRoot, "src", "Haa.Wpf");

            // CardPickerDialog.xaml: infra namespace + decorative tile Icon image
            var cardPickerXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "Controls", "CardPickerDialog.xaml"));
            Assert.Contains("xmlns:infra=\"clr-namespace:Haa.Wpf.Infrastructure\"", cardPickerXaml);
            Assert.True(
                Regex.IsMatch(
                    cardPickerXaml,
                    @"<Image\b[^>]*Source=""\{Binding Icon\}""[^>]*infra:AccessibilityHelper\.IsDecorative=""True""",
                    RegexOptions.Singleline),
                "CardPickerDialog.xaml tile Icon Image must set infra:AccessibilityHelper.IsDecorative=\"True\".");

            // CopilotView.xaml: decorative community ComboBox icon beside Label
            var copilotXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "CopilotView.xaml"));
            Assert.True(
                Regex.IsMatch(
                    copilotXaml,
                    @"DataType=""\{x:Type vm:CommunityOptionViewModel\}"".*?<Image\b[^>]*infra:AccessibilityHelper\.IsDecorative=""True""",
                    RegexOptions.Singleline),
                "CopilotView.xaml community ComboBox icon Image must set infra:AccessibilityHelper.IsDecorative=\"True\".");

            // HeartpickToolView.xaml: 3 redundant character icon images decorative, 1 showcase image informative
            var heartpickXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "Tools", "HeartpickToolView.xaml"));
            var decorativeIconMatches = Regex.Matches(
                heartpickXaml,
                @"<Image\b[^>]*Source=""\{Binding Icon\}""[^>]*infra:AccessibilityHelper\.IsDecorative=""True""",
                RegexOptions.Singleline);
            Assert.Equal(3, decorativeIconMatches.Count);

            var namedIconMatches = Regex.Matches(
                heartpickXaml,
                @"<Image\b[^>]*Source=""\{Binding Icon\}""[^>]*AutomationProperties\.Name=""\{Binding DisplayName\}""",
                RegexOptions.Singleline);
            Assert.Equal(1, namedIconMatches.Count);

            // Informative standalone images must NOT be marked decorative
            var imagePreviewXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "Controls", "ImagePreviewDialog.xaml"));
            Assert.False(
                imagePreviewXaml.Contains("IsDecorative=\"True\"", StringComparison.Ordinal),
                "ImagePreviewDialog.xaml informative preview image must not be marked decorative.");

            var liveMonitorXaml = File.ReadAllText(Path.Combine(wpfRoot, "Views", "Tools", "LiveMonitorToolView.xaml"));
            Assert.False(
                liveMonitorXaml.Contains("IsDecorative=\"True\"", StringComparison.Ordinal),
                "LiveMonitorToolView.xaml informative preview image must not be marked decorative.");
        });

        runner.Add("Accessibility.AutoNameFromToolTip_TracksDynamicUpdatesPreservesExplicitAndClears", () =>
        {
            RunOnSta(() =>
            {
                var button = new Button { ToolTip = "  点击选择角色  " };
                AccessibilityHelper.SetAutoNameFromToolTip(button, true);
                Assert.Equal("点击选择角色", AutomationProperties.GetName(button));

                // Dynamic string ToolTip updates refresh AutomationProperties.Name
                button.ToolTip = "当前角色：真白";
                Assert.Equal("当前角色：真白", AutomationProperties.GetName(button));

                // Clearing ToolTip to whitespace or null clears the auto-applied name
                button.ToolTip = "   ";
                Assert.Equal(string.Empty, AutomationProperties.GetName(button));
                Assert.Equal(DependencyProperty.UnsetValue, button.ReadLocalValue(AutomationProperties.NameProperty));

                button.ToolTip = "当前角色：黑子";
                Assert.Equal("当前角色：黑子", AutomationProperties.GetName(button));

                // Non-string ToolTip clears the auto-applied name
                button.ToolTip = new TextBlock { Text = "富文本提示" };
                Assert.Equal(string.Empty, AutomationProperties.GetName(button));
                Assert.Equal(DependencyProperty.UnsetValue, button.ReadLocalValue(AutomationProperties.NameProperty));

                // Explicit AutomationProperties.Name set after auto-apply is preserved on later ToolTip updates
                button.ToolTip = "恢复自动名称";
                Assert.Equal("恢复自动名称", AutomationProperties.GetName(button));
                AutomationProperties.SetName(button, "显式自定义名称");
                button.ToolTip = "新的提示词";
                Assert.Equal("显式自定义名称", AutomationProperties.GetName(button));

                // Explicit AutomationProperties.Name present before enabling AutoNameFromToolTip is preserved
                var explicitButton = new Button { ToolTip = "忽略此提示" };
                AutomationProperties.SetName(explicitButton, "预先定义的名称");
                AccessibilityHelper.SetAutoNameFromToolTip(explicitButton, true);
                Assert.Equal("预先定义的名称", AutomationProperties.GetName(explicitButton));
                explicitButton.ToolTip = "更新后的提示";
                Assert.Equal("预先定义的名称", AutomationProperties.GetName(explicitButton));
            });
        });

        runner.Add("Accessibility.AutoNameFromToolTip_DetachesOnUnloadedAndReattachesOnLoaded", () =>
        {
            RunOnSta(() =>
            {
                var button = new Button { ToolTip = "初始提示" };
                AccessibilityHelper.SetAutoNameFromToolTip(button, true);
                Assert.Equal("初始提示", AutomationProperties.GetName(button));

                // Unloaded detaches DependencyPropertyDescriptor listener
                button.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                button.ToolTip = "卸载期间更新";
                Assert.Equal("初始提示", AutomationProperties.GetName(button));

                // Loaded re-attaches listener and immediately syncs the latest ToolTip
                button.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.Equal("卸载期间更新", AutomationProperties.GetName(button));

                // Subsequent dynamic ToolTip updates sync again
                button.ToolTip = "重新加载后更新";
                Assert.Equal("重新加载后更新", AutomationProperties.GetName(button));

                // Disabling AutoNameFromToolTip unsubscribes all listeners
                AccessibilityHelper.SetAutoNameFromToolTip(button, false);
                button.ToolTip = "禁用后更新";
                Assert.Equal("重新加载后更新", AutomationProperties.GetName(button));
            });
        });

        runner.Add("Accessibility.HeartpickToolView_Stage4DeclaresStandingsBeforeActionBar", () =>
        {
            var heartpickXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Tools", "HeartpickToolView.xaml"));
            var boardStageIndex = heartpickXaml.IndexOf("IsBoardStage", StringComparison.Ordinal);
            Assert.True(boardStageIndex >= 0, "HeartpickToolView.xaml must declare Stage 4 (IsBoardStage).");

            var stage4Xaml = heartpickXaml[boardStageIndex..];
            var standingsBorderIndex = stage4Xaml.IndexOf("<Border Grid.Row=\"1\"", StringComparison.Ordinal);
            var actionBarIndex = stage4Xaml.IndexOf("<StackPanel Grid.Row=\"2\"", StringComparison.Ordinal);
            Assert.True(standingsBorderIndex >= 0, "Stage 4 must declare Grid.Row=\"1\" standings Border.");
            Assert.True(actionBarIndex >= 0, "Stage 4 must declare Grid.Row=\"2\" action bar StackPanel.");
            Assert.True(
                standingsBorderIndex < actionBarIndex,
                "Stage 4 must declare Grid.Row=\"1\" standings Border before Grid.Row=\"2\" action bar StackPanel so Tab order matches visual order.");
        });

        runner.Add("Accessibility.HeartpickToolView_FocusTargetSelectionAndGuardLogic", () =>
        {
            // Stage 1: Home
            Assert.Equal(
                HeartpickFocusTargetKind.HomeResumeDraft,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Home, HeartpickPoolSetupMode.Quick, hasDraft: true, questionCardCount: 0, boardRowCount: 0, canRefineBoard: false));
            Assert.Equal(
                HeartpickFocusTargetKind.HomeQuickTestMode,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Home, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 0, boardRowCount: 0, canRefineBoard: false));

            // Stage 2: SelectPool (Quick vs Custom)
            Assert.Equal(
                HeartpickFocusTargetKind.SelectPoolQuickPrimary,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.SelectPool, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 0, boardRowCount: 0, canRefineBoard: false));
            Assert.Equal(
                HeartpickFocusTargetKind.SelectPoolCustomSearch,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.SelectPool, HeartpickPoolSetupMode.Custom, hasDraft: false, questionCardCount: 0, boardRowCount: 0, canRefineBoard: false));

            // Stage 3: Question (candidate cards vs empty fallback)
            Assert.Equal(
                HeartpickFocusTargetKind.QuestionFirstCandidate,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Question, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 2, boardRowCount: 0, canRefineBoard: false));
            Assert.Equal(
                HeartpickFocusTargetKind.QuestionFallbackAction,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Question, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 0, boardRowCount: 0, canRefineBoard: false));

            // Stage 4: Board (rows present vs empty fallbacks)
            Assert.Equal(
                HeartpickFocusTargetKind.BoardStandingsList,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Board, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 0, boardRowCount: 5, canRefineBoard: true));
            Assert.Equal(
                HeartpickFocusTargetKind.BoardRefineAction,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Board, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 0, boardRowCount: 0, canRefineBoard: true));
            Assert.Equal(
                HeartpickFocusTargetKind.BoardBackToHomeAction,
                HeartpickToolView.ResolveStageFocusTarget(
                    HeartpickStage.Board, HeartpickPoolSetupMode.Quick, hasDraft: false, questionCardCount: 0, boardRowCount: 0, canRefineBoard: false));

            // Focus restoration guard: never steal from inactive windows/dialogs or external navigation controls
            Assert.True(HeartpickToolView.ShouldRestoreFocus(
                isLoaded: true, isVisible: true, isHostWindowActive: true, isFocusNullOrHostWindow: true, isFocusInsideView: false));
            Assert.True(HeartpickToolView.ShouldRestoreFocus(
                isLoaded: true, isVisible: true, isHostWindowActive: true, isFocusNullOrHostWindow: false, isFocusInsideView: true));
            Assert.False(HeartpickToolView.ShouldRestoreFocus(
                isLoaded: true, isVisible: true, isHostWindowActive: true, isFocusNullOrHostWindow: false, isFocusInsideView: false));
            Assert.False(HeartpickToolView.ShouldRestoreFocus(
                isLoaded: true, isVisible: true, isHostWindowActive: false, isFocusNullOrHostWindow: true, isFocusInsideView: true));
            Assert.False(HeartpickToolView.ShouldRestoreFocus(
                isLoaded: false, isVisible: true, isHostWindowActive: true, isFocusNullOrHostWindow: true, isFocusInsideView: true));
            Assert.False(HeartpickToolView.ShouldRestoreFocus(
                isLoaded: true, isVisible: false, isHostWindowActive: true, isFocusNullOrHostWindow: true, isFocusInsideView: true));
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new Exception("STA accessibility test failed", captured);
    }
}
