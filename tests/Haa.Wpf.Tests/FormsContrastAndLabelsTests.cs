using System.Globalization;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Tests;

public static class FormsContrastAndLabelsTests
{
    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        runner.Add("Forms.AllViewInputsAndProgressBars_HaveProgrammaticLabel", () =>
        {
            var viewsRoot = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views");
            Assert.True(Directory.Exists(viewsRoot), $"Views directory not found: {viewsRoot}");

            var targetControls = new HashSet<string>(StringComparer.Ordinal)
            {
                "TextBox",
                "ComboBox",
                "Slider",
                "ProgressBar"
            };

            var violations = new List<string>();
            foreach (var xamlPath in Directory.EnumerateFiles(viewsRoot, "*.xaml", SearchOption.AllDirectories))
            {
                var doc = XDocument.Load(xamlPath, LoadOptions.SetLineInfo);
                var relative = Path.GetRelativePath(repoRoot, xamlPath).Replace('\\', '/');

                foreach (var element in doc.Descendants())
                {
                    if (!targetControls.Contains(element.Name.LocalName))
                        continue;

                    var hasLabel = element.Attributes().Any(attr =>
                        attr.Name.LocalName is "AutomationProperties.Name"
                            or "AutomationProperties.LabeledBy"
                            or "AccessibilityHelper.LabeledByElement");

                    if (!hasLabel)
                    {
                        var lineInfo = (System.Xml.IXmlLineInfo)element;
                        var line = lineInfo.HasLineInfo() ? lineInfo.LineNumber : 0;
                        violations.Add($"{relative}:{line} <{element.Name.LocalName}>");
                    }
                }
            }

            Assert.Equal(0, violations.Count,
                $"Found unlabeled form/progress controls:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
        });

        runner.Add("Forms.OptionInputItemViewModel_AccessibleLabel_FallsBackThroughDisplayLabelLabelParentAndName", () =>
        {
            var withLabel = new OptionInputItemViewModel(
                new InterfaceInputField("count", "次数", "string", "1", "", ""),
                "1",
                (_, _) => { },
                showLabel: false,
                parentLabel: "父选项");
            Assert.Equal("次数", withLabel.AccessibleLabel);

            var withParentFallback = new OptionInputItemViewModel(
                new InterfaceInputField("raw_key", "", "string", "1", "", ""),
                "1",
                (_, _) => { },
                showLabel: false,
                parentLabel: "体力回复上限");
            Assert.Equal("体力回复上限", withParentFallback.AccessibleLabel);

            var withNameFallback = new OptionInputItemViewModel(
                new InterfaceInputField("raw_key", "", "string", "1", "", ""),
                "1",
                (_, _) => { },
                showLabel: false,
                parentLabel: null);
            Assert.Equal("raw_key", withNameFallback.AccessibleLabel);
        });

        runner.Add("Contrast.WcagContrastHelper_AccentBorder_MeetsThreeToOneOnSurfaceAndSubtleSurface", () =>
        {
            var presets = new[]
            {
                Color.FromRgb(0xF0, 0xA0, 0x20),
                Color.FromRgb(0x18, 0xA0, 0x58),
                Color.FromRgb(0x20, 0x80, 0xF0),
                Color.FromRgb(0xD0, 0x30, 0x50),
                Color.FromRgb(0x8A, 0x2B, 0xE2),
                Color.FromRgb(0xFF, 0xDD, 0x00),
                Color.FromRgb(0x10, 0x10, 0x10),
                Color.FromRgb(0xFF, 0xFF, 0xFF),
                Color.FromRgb(0x88, 0x88, 0x88),
            };

            var lightSurface = WcagContrastHelper.LightSurface;
            var lightSubtleSurface = WcagContrastHelper.LightSubtleSurface;
            var darkSurface = WcagContrastHelper.DarkSurface;
            var darkSubtleSurface = WcagContrastHelper.DarkSubtleSurface;

            foreach (var preset in presets)
            {
                var light = WcagContrastHelper.DeriveAccentTokens(preset, isDark: false);
                var lightOnSurface = WcagContrastHelper.ContrastRatio(light.AccentBorder, lightSurface);
                var lightOnSubtle = WcagContrastHelper.ContrastRatio(light.AccentBorder, lightSubtleSurface);
                Assert.True(lightOnSurface >= 3.0,
                    $"Light AccentBorder {light.AccentBorder} for {preset} had {lightOnSurface:F2}:1 on surface");
                Assert.True(lightOnSubtle >= 3.0,
                    $"Light AccentBorder {light.AccentBorder} for {preset} had {lightOnSubtle:F2}:1 on subtle surface");

                var dark = WcagContrastHelper.DeriveAccentTokens(preset, isDark: true);
                var darkOnSurface = WcagContrastHelper.ContrastRatio(dark.AccentBorder, darkSurface);
                var darkOnSubtle = WcagContrastHelper.ContrastRatio(dark.AccentBorder, darkSubtleSurface);
                Assert.True(darkOnSurface >= 3.0,
                    $"Dark AccentBorder {dark.AccentBorder} for {preset} had {darkOnSurface:F2}:1 on surface");
                Assert.True(darkOnSubtle >= 3.0,
                    $"Dark AccentBorder {dark.AccentBorder} for {preset} had {darkOnSubtle:F2}:1 on subtle surface");
            }
        });

        runner.Add("Contrast.HeartpickBoardImageRenderer_PaletteTokens_MeetNormalTextContrast", () =>
        {
            var tokens = HeartpickBoardImageRenderer.ResolvePaletteTokens();
            var white = Color.FromRgb(0xFF, 0xFF, 0xFF);
            var onWhite = WcagContrastHelper.ContrastRatio(tokens.AccentText, white);
            var onSoft = WcagContrastHelper.ContrastRatio(tokens.AccentText, tokens.AccentSoft);

            Assert.True(onWhite >= 4.5, $"Export AccentText on #FFFFFF was {onWhite:F2}:1 (expected >= 4.5)");
            Assert.True(onSoft >= 4.5, $"Export AccentText on AccentSoft was {onSoft:F2}:1 (expected >= 4.5)");
        });

        runner.Add("Contrast.DangerHoverAndTaskStateFallbacks_MeetWcagContrast", () =>
        {
            var dangerHover = Color.FromRgb(0xA3, 0x1B, 0x19);
            var onDanger = Color.FromRgb(0xFF, 0xFF, 0xFF);
            var dangerRatio = WcagContrastHelper.ContrastRatio(onDanger, dangerHover);
            Assert.True(dangerRatio >= 4.5, $"#FFFFFF on #A31B19 was {dangerRatio:F2}:1 (expected >= 4.5)");

            var converter = new TaskStateToBrushConverter();
            var lightSurface = Color.FromRgb(0xFF, 0xFF, 0xFF);
            foreach (var state in new[]
            {
                TaskRunState.Pending,
                TaskRunState.Running,
                TaskRunState.Succeeded,
                TaskRunState.Failed,
                TaskRunState.Stopped,
                TaskRunState.Skipped
            })
            {
                var brush = converter.Convert(state, typeof(Brush), null!, CultureInfo.InvariantCulture) as SolidColorBrush;
                Assert.True(brush is not null, $"TaskStateToBrushConverter returned null for {state}");
                var ratio = WcagContrastHelper.ContrastRatio(brush!.Color, lightSurface);
                Assert.True(ratio >= 4.5, $"Fallback brush {brush.Color} for {state} had {ratio:F2}:1 on #FFFFFF");
            }
        });

        runner.Add("Contrast.StaticXamlGuards_InputShellsDangerButtonsErrorsAndCardPicker", () =>
        {
            var stylesXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Themes", "HaaStyles.xaml"));
            Assert.Contains("x:Key=\"HaaDangerHoverBrush\" Color=\"#A31B19\"", stylesXaml);
            Assert.Contains("x:Key=\"HaaInputShellBorderStyle\"", stylesXaml);
            Assert.Contains("x:Key=\"HaaDangerButtonTemplate\"", stylesXaml);
            Assert.Contains("x:Key=\"HaaDangerButtonStyle\"", stylesXaml);
            Assert.Contains("FocusVisualStyle\" Value=\"{StaticResource HaaFocusVisualStyle}\"", stylesXaml);
            Assert.Contains("<ControlTemplate TargetType=\"TextBox\">", stylesXaml);
            Assert.Contains("UseLayoutRounding=\"True\"", stylesXaml);
            Assert.False(stylesXaml.Contains("Property=\"IsKeyboardFocused\"", StringComparison.Ordinal),
                "HaaStyles.xaml must rely on keyboard-only FocusVisualStyle instead of IsKeyboardFocused border triggers.");
            Assert.False(stylesXaml.Contains("Property=\"IsKeyboardFocusWithin\"", StringComparison.Ordinal),
                "HaaStyles.xaml must not trigger dark focus border on mouse click via IsKeyboardFocusWithin.");

            var appCs = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "App.xaml.cs"));
            Assert.Contains("SetBrush(\"HaaDangerHoverBrush\", \"#A31B19\")", appCs);

            var settingsXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "SettingsView.xaml"));
            Assert.Contains("Style=\"{StaticResource HaaInputShellBorderStyle}\"", settingsXaml);
            Assert.Contains("Foreground=\"{DynamicResource HaaAccentBorderBrush}\"", settingsXaml);
            Assert.False(settingsXaml.Contains("Property=\"IsKeyboardFocused\"", StringComparison.Ordinal),
                "SettingsView.xaml must not trigger dark focus border on mouse click via IsKeyboardFocused.");

            var toolboxXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "ToolboxView.xaml"));
            Assert.Contains("Style=\"{StaticResource HaaInputShellBorderStyle}\"", toolboxXaml);
            Assert.False(toolboxXaml.Contains("Property=\"IsKeyboardFocused\"", StringComparison.Ordinal),
                "ToolboxView.xaml must not trigger dark focus border on mouse click via IsKeyboardFocused.");

            var announcementXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "AnnouncementWindow.xaml"));
            Assert.False(announcementXaml.Contains("Property=\"IsKeyboardFocused\"", StringComparison.Ordinal),
                "AnnouncementWindow.xaml must not trigger dark focus border on mouse click via IsKeyboardFocused.");

            var copilotXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "CopilotView.xaml"));
            Assert.Contains("Style=\"{StaticResource HaaInputShellBorderStyle}\"", copilotXaml);

            var shareDialogXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Controls", "TeamShareImportDialog.xaml"));
            Assert.Contains("BorderBrush=\"{DynamicResource HaaControlBorderBrush}\"", shareDialogXaml);

            var taskQueueXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "TaskQueueView.xaml"));
            Assert.Contains("Foreground=\"{DynamicResource HaaDangerTextBrush}\"", taskQueueXaml);
            Assert.Contains("Value=\"{StaticResource HaaDangerButtonTemplate}\"", taskQueueXaml);
            Assert.False(taskQueueXaml.Contains("controls:StatusIndicator", StringComparison.Ordinal),
                "TaskQueueView.xaml must not display redundant StatusIndicator badges.");
            Assert.False(taskQueueXaml.Contains("Binding IsSelected", StringComparison.Ordinal) &&
                         taskQueueXaml.Contains("TargetName=\"HoverActions\"", StringComparison.Ordinal) &&
                         taskQueueXaml.IndexOf("TargetName=\"HoverActions\"", StringComparison.Ordinal) != taskQueueXaml.LastIndexOf("TargetName=\"HoverActions\"", StringComparison.Ordinal),
                "TaskQueueView.xaml HoverActions must only trigger on IsMouseOver.");
            Assert.False(taskQueueXaml.Contains("Opacity=\"0.72\"", StringComparison.Ordinal),
                "TaskQueueView.xaml should not reduce evicted thumbnail label opacity below 1.0");

            var mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "MainWindow.xaml"));
            Assert.False(mainWindowXaml.Contains("StatusIndicator", StringComparison.Ordinal),
                "MainWindow.xaml toast must not display redundant StatusIndicator badge.");

            var helpBadgeXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Controls", "HelpBadge.xaml"));
            Assert.False(helpBadgeXaml.Contains("Opacity=\"0.88\"", StringComparison.Ordinal),
                "HelpBadge.xaml should not reduce BadgeBorder opacity below 1.0");

            var liveMonitorXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Tools", "LiveMonitorToolView.xaml"));
            Assert.Contains("Value=\"{StaticResource HaaDangerButtonTemplate}\"", liveMonitorXaml);

            var heartpickXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Tools", "HeartpickToolView.xaml"));
            Assert.Contains("Foreground=\"{DynamicResource HaaAccentBorderBrush}\"", heartpickXaml);

            var cardPickerXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Controls", "CardPickerDialog.xaml"));
            var checkedIdx = cardPickerXaml.IndexOf("Property=\"IsChecked\" Value=\"True\"", StringComparison.Ordinal);
            Assert.True(checkedIdx >= 0, "CardPickerDialog.xaml missing IsChecked trigger");
            Assert.False(cardPickerXaml.Contains("Property=\"IsKeyboardFocused\"", StringComparison.Ordinal),
                "CardPickerDialog.xaml must rely on keyboard-only FocusVisualStyle instead of IsKeyboardFocused border triggers.");
            Assert.Contains("FocusVisualStyle=\"{StaticResource HaaFocusVisualStyle}\"", cardPickerXaml);
            Assert.Contains("Value=\"{DynamicResource HaaAccentBorderBrush}\"", cardPickerXaml);
            Assert.Contains("x:Name=\"SearchLabel\"", cardPickerXaml);
        });

        runner.Add("Keyboard.CopilotFilterRow_PlacesRemoveButtonAfterFilterInputsInGrid", () =>
        {
            var copilotPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "CopilotView.xaml");
            var doc = XDocument.Load(copilotPath);
            var removeBtn = doc.Descendants().FirstOrDefault(e =>
                e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "RemoveRowBtn"));
            Assert.True(removeBtn is not null, "RemoveRowBtn not found in CopilotView.xaml");

            var parent = removeBtn!.Parent;
            Assert.True(parent is not null && parent.Name.LocalName == "Grid",
                $"RemoveRowBtn parent should be Grid, was {parent?.Name.LocalName}");

            var removeCol = removeBtn.Attributes().FirstOrDefault(a => a.Name.LocalName == "Grid.Column")?.Value;
            Assert.Equal("1", removeCol);

            var siblings = parent!.Elements().Where(e => e.Name.LocalName != "Grid.ColumnDefinitions").ToList();
            var stackIndex = siblings.FindIndex(e => e.Name.LocalName == "StackPanel");
            var removeIndex = siblings.IndexOf(removeBtn);
            Assert.True(stackIndex >= 0 && removeIndex > stackIndex,
                "Filter input StackPanel must appear before RemoveRowBtn in logical tab order");
        });

        runner.Add("Keyboard.AdbRecentAddress_ShiftDeleteHelperAndConnectionViewModelCanExecute", () =>
        {
            Assert.True(AccessibilityHelper.ShouldDeleteHighlightedComboBoxItem(
                isDropDownOpen: true, key: Key.Delete, modifiers: ModifierKeys.Shift, isComboBoxItemFocused: false));
            Assert.False(AccessibilityHelper.ShouldDeleteHighlightedComboBoxItem(
                isDropDownOpen: true, key: Key.Delete, modifiers: ModifierKeys.None, isComboBoxItemFocused: false));
            Assert.True(AccessibilityHelper.ShouldDeleteHighlightedComboBoxItem(
                isDropDownOpen: true, key: Key.Delete, modifiers: ModifierKeys.None, isComboBoxItemFocused: true));
            Assert.False(AccessibilityHelper.ShouldDeleteHighlightedComboBoxItem(
                isDropDownOpen: false, key: Key.Delete, modifiers: ModifierKeys.Shift, isComboBoxItemFocused: false));
            Assert.False(AccessibilityHelper.ShouldDeleteHighlightedComboBoxItem(
                isDropDownOpen: true, key: Key.Back, modifiers: ModifierKeys.Shift, isComboBoxItemFocused: true));

            Assert.Equal("127.0.0.1:5555",
                AccessibilityHelper.ResolveHighlightedComboBoxItem("127.0.0.1:5555", "127.0.0.1:16384"));
            Assert.Equal("127.0.0.1:16384",
                AccessibilityHelper.ResolveHighlightedComboBoxItem(null, "127.0.0.1:16384"));
            Assert.True(AccessibilityHelper.ResolveHighlightedComboBoxItem(null, null) is null);

            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-a11y-conn-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var discovery = new EmulatorDiscovery(new FakeEmulatorEnv());
                var runtimeFactory = new FakeRuntimeFactory(new FakeSession());
                var conn = new ConnectionViewModel(
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    new ImmediateDispatcher(),
                    new FakeDialogService());

                var canExecuteChangedCount = 0;
                conn.RemoveRecentAddressCommand.CanExecuteChanged += (_, _) => canExecuteChangedCount++;

                Assert.False(conn.RemoveRecentAddressCommand.CanExecute(""));
                Assert.False(conn.RemoveRecentAddressCommand.CanExecute("127.0.0.1:5555"));

                conn.RememberAddress("127.0.0.1:5555");
                Assert.True(conn.RemoveRecentAddressCommand.CanExecute("127.0.0.1:5555"));
                Assert.True(canExecuteChangedCount > 0, "RememberAddress should raise CanExecuteChanged");

                var beforeRemoveCount = canExecuteChangedCount;
                conn.RemoveRecentAddressCommand.Execute("127.0.0.1:5555");
                Assert.False(conn.RemoveRecentAddressCommand.CanExecute("127.0.0.1:5555"));
                Assert.True(canExecuteChangedCount > beforeRemoveCount, "RemoveRecentAddress should raise CanExecuteChanged");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }

            foreach (var viewName in new[] { "SettingsView.xaml", "TaskQueueView.xaml" })
            {
                var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", viewName));
                Assert.Contains("DeleteHighlightedItemCommand=\"{Binding RemoveRecentAddressCommand}\"", xaml);
                Assert.Contains("AutomationProperties.Name=\"移除当前历史地址\"", xaml);
                Assert.Contains("AutomationProperties.Name=\"移除此地址\"", xaml);
                Assert.Contains("AccessibilityHelper.IsDecorative=\"True\"", xaml);
            }
        });
    }
}
