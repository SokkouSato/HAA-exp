using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;
using Haa.Wpf.Views;

namespace Haa.Wpf.Tests;

public static class RunLogVirtualizationTests
{
    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        runner.Add("RunLogVirtualization.FlatLogCardRows_SyncsAppendCompactionTopTrimRebuildAndClear", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-log-virt-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var dialogs = new FakeDialogService();
                var env = new FakeEmulatorEnv();
                var session = new FakeSession();
                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var discovery = new EmulatorDiscovery(env);
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
                var updateSvc = new UpdateService(tempDir, "2.0.0");

                using var vm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    dialogs);

                var tq = vm.TaskQueue;
                tq.ClearLogsCommand.Execute(null);
                Assert.Equal(0, tq.FlatLogCardRows.Count);
                AssertFlatRowInvariant(tq);

                // 1. Section divider creates a standalone header row
                tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：启动游戏", IsSectionDivider: true));
                Assert.Equal(1, tq.LogCards.Count);
                Assert.Equal(1, tq.FlatLogCardRows.Count);
                Assert.True(tq.FlatLogCardRows[0] is LogCardHeaderRowViewModel);
                Assert.Equal(LogCardRowPosition.Standalone, tq.FlatLogCardRows[0].Position);
                AssertFlatRowInvariant(tq);

                // 2. First entry transitions header Standalone -> First, and entry is Last
                tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别主页"));
                Assert.Equal(2, tq.FlatLogCardRows.Count);
                Assert.Equal(LogCardRowPosition.First, tq.FlatLogCardRows[0].Position);
                Assert.True(tq.FlatLogCardRows[1] is LogCardEntryRowViewModel);
                Assert.Equal(LogCardRowPosition.Last, tq.FlatLogCardRows[1].Position);
                AssertFlatRowInvariant(tq);

                // 3. Repeat compaction updates RepeatCount in-place without adding rows or shifting positions
                tq.CompactLogs = true;
                tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别主页"));
                tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别主页"));
                Assert.Equal(2, tq.FlatLogCardRows.Count);
                var compactedEntry = ((LogCardEntryRowViewModel)tq.FlatLogCardRows[1]).Entry;
                Assert.Equal(3, compactedEntry.RepeatCount);
                Assert.Equal("(×3)", compactedEntry.RepeatText);
                Assert.Equal(LogCardRowPosition.Last, tq.FlatLogCardRows[1].Position);
                AssertFlatRowInvariant(tq);

                // 4. Second entry transitions first entry Last -> Middle and appends new Last entry
                tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "完成任务：启动游戏", DurationText: "用时 0h 0m 5s"));
                Assert.Equal(3, tq.FlatLogCardRows.Count);
                Assert.Equal(LogCardRowPosition.First, tq.FlatLogCardRows[0].Position);
                Assert.Equal(LogCardRowPosition.Middle, tq.FlatLogCardRows[1].Position);
                Assert.Equal(LogCardRowPosition.Last, tq.FlatLogCardRows[2].Position);
                Assert.Equal(LogRunCardStatus.Succeeded, tq.FlatLogCardRows[0].Card.Status);
                AssertFlatRowInvariant(tq);

                // 5. Unpinned bulk append > 2000 logs defers trim, then re-pinning trims back to 2000 and keeps FlatLogCardRows in sync
                vm.Settings.ShowDetailedLogs = true;
                vm.Settings.CompactLogs = false;
                tq.ClearLogsCommand.Execute(null);
                tq.IsLogViewPinnedToBottom = false;

                for (int cardIdx = 0; cardIdx < 21; cardIdx++)
                {
                    tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", $"开始任务：批量任务 {cardIdx}", IsSectionDivider: true));
                    for (int step = 0; step < 100; step++)
                    {
                        tq.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", $"批量日志 {cardIdx}-{step}"));
                    }
                }

                Assert.Equal(2121, tq.VisibleLogs.Count);
                Assert.Equal(21, tq.LogCards.Count);
                AssertFlatRowInvariant(tq);

                // Re-pinning triggers top trimming down to DefaultVisibleLogCap (2000)
                tq.IsLogViewPinnedToBottom = true;
                Assert.Equal(2000, tq.VisibleLogs.Count);
                AssertFlatRowInvariant(tq);

                // 6. Rebuild via toggling CompactLogs & ShowDetailedLogs preserves invariant
                tq.CompactLogs = true;
                AssertFlatRowInvariant(tq);
                tq.ShowDetailedLogs = false;
                AssertFlatRowInvariant(tq);

                // 7. Clear removes all flat rows
                tq.ClearLogsCommand.Execute(null);
                Assert.Equal(0, tq.VisibleLogs.Count);
                Assert.Equal(0, tq.LogCards.Count);
                Assert.Equal(0, tq.FlatLogCardRows.Count);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        });

        runner.Add("RunLogVirtualization.TaskQueueViewXaml_EnablesVirtualizationAndRemovesNestedLogItemsControls", () =>
        {
            var taskQueueXamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "TaskQueueView.xaml");
            var stylesXamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Themes", "HaaStyles.xaml");
            Assert.True(File.Exists(taskQueueXamlPath), $"Missing {taskQueueXamlPath}");
            Assert.True(File.Exists(stylesXamlPath), $"Missing {stylesXamlPath}");

            XNamespace wpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

            var doc = XDocument.Load(taskQueueXamlPath);
            var namedElements = doc.Descendants()
                .Where(e => e.Attribute(xNs + "Name") is not null)
                .ToDictionary(e => e.Attribute(xNs + "Name")!.Value, e => e, StringComparer.Ordinal);

            // Outer LogScrollViewer and nested LogCardsControl must be gone
            Assert.False(namedElements.ContainsKey("LogScrollViewer"), "LogScrollViewer must be replaced by virtualized ListBox controls.");
            Assert.False(namedElements.ContainsKey("LogCardsControl"), "LogCardsControl must be replaced by LogCardsListBox.");

            Assert.True(namedElements.TryGetValue("LogCardsListBox", out var cardsListBox), "Missing LogCardsListBox.");
            Assert.True(namedElements.TryGetValue("PlainLogsListBox", out var plainListBox), "Missing PlainLogsListBox.");

            Assert.Equal("ListBox", cardsListBox!.Name.LocalName);
            Assert.Equal("ListBox", plainListBox!.Name.LocalName);
            Assert.Equal("{Binding FlatLogCardRows}", cardsListBox.Attribute("ItemsSource")?.Value);
            Assert.Equal("{Binding VisibleLogs}", plainListBox.Attribute("ItemsSource")?.Value);

            foreach (var lb in new[] { cardsListBox, plainListBox })
            {
                var name = lb.Attribute(xNs + "Name")!.Value;
                Assert.Equal("True", lb.Attribute("VirtualizingStackPanel.IsVirtualizing")?.Value);
                Assert.Equal("Recycling", lb.Attribute("VirtualizingStackPanel.VirtualizationMode")?.Value);
                Assert.Equal("True", lb.Attribute("ScrollViewer.CanContentScroll")?.Value);
                Assert.Equal("Pixel", lb.Attribute("VirtualizingPanel.ScrollUnit")?.Value);
                Assert.Equal("Disabled", lb.Attribute("ScrollViewer.HorizontalScrollBarVisibility")?.Value);
                Assert.Equal("OnLogPreviewMouseWheel", lb.Attribute("PreviewMouseWheel")?.Value);
                Assert.Equal("OnLogScrollChanged", lb.Attribute("ScrollViewer.ScrollChanged")?.Value);
                Assert.False(
                    lb.Descendants(wpfNs + "ItemsControl").Any(),
                    $"{name} must not contain nested non-virtualized ItemsControl elements.");
            }

            // HaaWellListBoxStyle must forward ScrollViewer.CanContentScroll to its internal ScrollViewer
            var stylesDoc = XDocument.Load(stylesXamlPath);
            var wellStyle = stylesDoc.Descendants(wpfNs + "Style")
                .FirstOrDefault(s => s.Attribute(xNs + "Key")?.Value == "HaaWellListBoxStyle");
            Assert.NotNull(wellStyle);
            var sv = wellStyle!.Descendants(wpfNs + "ScrollViewer").FirstOrDefault();
            Assert.NotNull(sv);
            Assert.Equal("{TemplateBinding ScrollViewer.CanContentScroll}", sv!.Attribute("CanContentScroll")?.Value);
        });

        runner.Add("RunLogVirtualization.VisualTreeAndBatchBenchmark_BoundsRealizedContainersAndLayoutTime", () =>
        {
            Exception? staEx = null;
            var t = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

                    // Build 2,000 flattened rows (40 cards x 50 rows)
                    var rows2000 = new ObservableCollection<string>();
                    for (int i = 0; i < 2000; i++)
                        rows2000.Add($"[12:00:00] [INFO] 自动化步骤日志 #{i}");

                    // 1. Virtualized ListBox matching LogCardsListBox configuration
                    var virtualizedListBox = new ListBox
                    {
                        Width = 380,
                        Height = 560,
                        ItemsSource = rows2000,
                        Focusable = false,
                        IsTabStop = false,
                    };
                    VirtualizingStackPanel.SetIsVirtualizing(virtualizedListBox, true);
                    VirtualizingStackPanel.SetVirtualizationMode(virtualizedListBox, VirtualizationMode.Recycling);
                    ScrollViewer.SetCanContentScroll(virtualizedListBox, true);
                    VirtualizingPanel.SetScrollUnit(virtualizedListBox, ScrollUnit.Pixel);
                    ScrollViewer.SetHorizontalScrollBarVisibility(virtualizedListBox, ScrollBarVisibility.Disabled);

                    var hostVirtual = new Border { Width = 380, Height = 560, Child = virtualizedListBox };
                    hostVirtual.Measure(new Size(380, 560));
                    hostVirtual.Arrange(new Rect(0, 0, 380, 560));
                    hostVirtual.UpdateLayout();

                    var realizedAt2000 = CountVisualDescendants<ListBoxItem>(virtualizedListBox);
                    Assert.True(realizedAt2000 > 0 && realizedAt2000 < 60,
                        $"Expected < 60 realized ListBoxItem containers at 2,000 rows, got {realizedAt2000}.");

                    // Benchmark 50ms flush batch (+25 rows + UpdateLayout) on virtualized ListBox at 2,000 rows
                    var swVirt = Stopwatch.StartNew();
                    for (int i = 0; i < 25; i++)
                        rows2000.Add($"[12:00:01] [INFO] 增量批次日志 #{i}");
                    hostVirtual.UpdateLayout();
                    swVirt.Stop();

                    // Append up to 15,000 unpinned rows and confirm realized containers stay bounded < 60
                    for (int i = rows2000.Count; i < 15000; i++)
                        rows2000.Add($"[12:00:02] [INFO] 未固定历史日志 #{i}");
                    hostVirtual.UpdateLayout();
                    var realizedAt15000 = CountVisualDescendants<ListBoxItem>(virtualizedListBox);
                    Assert.True(realizedAt15000 > 0 && realizedAt15000 < 60,
                        $"Expected < 60 realized ListBoxItem containers at 15,000 rows, got {realizedAt15000}.");

                    // 2. Baseline non-virtualized ScrollViewer + ItemsControl at 2,000 rows
                    var baselineRows = new ObservableCollection<string>();
                    for (int i = 0; i < 2000; i++)
                        baselineRows.Add($"[12:00:00] [INFO] 自动化步骤日志 #{i}");

                    var baselineItemsControl = new ItemsControl { ItemsSource = baselineRows };
                    var baselineScrollViewer = new ScrollViewer
                    {
                        Width = 380,
                        Height = 560,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = baselineItemsControl
                    };
                    var hostBaseline = new Border { Width = 380, Height = 560, Child = baselineScrollViewer };
                    hostBaseline.Measure(new Size(380, 560));
                    hostBaseline.Arrange(new Rect(0, 0, 380, 560));
                    hostBaseline.UpdateLayout();

                    var baselineVisuals = CountVisualDescendants<ContentPresenter>(baselineItemsControl);
                    var swBase = Stopwatch.StartNew();
                    for (int i = 0; i < 25; i++)
                        baselineRows.Add($"[12:00:01] [INFO] 增量批次日志 #{i}");
                    baselineScrollViewer.ScrollToEnd();
                    hostBaseline.UpdateLayout();
                    swBase.Stop();

                    Assert.True(realizedAt2000 < baselineVisuals,
                        $"Virtualized containers ({realizedAt2000}) must be far lower than baseline ({baselineVisuals}).");

                    Console.WriteLine(
                        $"    [Metric RunLogVirtualization] realized@2k={realizedAt2000} realized@15k={realizedAt15000} baselineVisuals@2k={baselineVisuals} batchVirtMs={swVirt.Elapsed.TotalMilliseconds:F2}ms batchBaselineMs={swBase.Elapsed.TotalMilliseconds:F2}ms");
                }
                catch (Exception ex) { staEx = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (staEx is not null)
                throw new Exception("STA virtualization check failed", staEx);
        });

        runner.Add("RunLogVirtualization.TaskQueueViewXaml_EnablesKeyboardFocusAndFocusVisualOnLogLists", () =>
        {
            var taskQueueXamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "TaskQueueView.xaml");
            var stylesXamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Themes", "HaaStyles.xaml");
            Assert.True(File.Exists(taskQueueXamlPath), $"Missing {taskQueueXamlPath}");
            Assert.True(File.Exists(stylesXamlPath), $"Missing {stylesXamlPath}");

            XNamespace wpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

            var stylesDoc = XDocument.Load(stylesXamlPath);
            var wellStyle = stylesDoc.Descendants(wpfNs + "Style")
                .FirstOrDefault(s => s.Attribute(xNs + "Key")?.Value == "HaaWellListBoxStyle");
            Assert.NotNull(wellStyle);

            var focusVisualSetter = wellStyle!.Elements(wpfNs + "Setter")
                .FirstOrDefault(s => s.Attribute("Property")?.Value == "FocusVisualStyle");
            Assert.NotNull(focusVisualSetter);
            Assert.Equal("{StaticResource HaaFocusVisualStyle}", focusVisualSetter!.Attribute("Value")?.Value);

            var sv = wellStyle.Descendants(wpfNs + "ScrollViewer").FirstOrDefault();
            Assert.NotNull(sv);
            Assert.Equal("False", sv!.Attribute("Focusable")?.Value);

            var doc = XDocument.Load(taskQueueXamlPath);
            var namedElements = doc.Descendants()
                .Where(e => e.Attribute(xNs + "Name") is not null)
                .ToDictionary(e => e.Attribute(xNs + "Name")!.Value, e => e, StringComparer.Ordinal);

            var cardsListBox = namedElements["LogCardsListBox"];
            var plainListBox = namedElements["PlainLogsListBox"];

            Assert.Equal("Continue", cardsListBox.Attribute("KeyboardNavigation.TabNavigation")?.Value);

            foreach (var lb in new[] { cardsListBox, plainListBox })
            {
                var name = lb.Attribute(xNs + "Name")!.Value;
                Assert.Equal("{StaticResource HaaWellListBoxStyle}", lb.Attribute("Style")?.Value);
                Assert.Equal("True", lb.Attribute("Focusable")?.Value);
                Assert.Equal("{Binding HasLogs}", lb.Attribute("IsTabStop")?.Value);
                Assert.Equal("运行日志", lb.Attribute("AutomationProperties.Name")?.Value);
                Assert.Equal("OnLogPreviewKeyDown", lb.Attribute("PreviewKeyDown")?.Value);

                var itemContainerStyle = lb.Element(wpfNs + "ListBox.ItemContainerStyle")?.Element(wpfNs + "Style");
                Assert.NotNull(itemContainerStyle);
                var setters = itemContainerStyle!.Elements(wpfNs + "Setter")
                    .ToDictionary(s => s.Attribute("Property")!.Value, s => s.Attribute("Value")?.Value, StringComparer.Ordinal);
                Assert.Equal("False", setters["Focusable"]);
                Assert.Equal("False", setters["IsTabStop"]);
                Assert.False(
                    setters.ContainsKey("FocusVisualStyle"),
                    $"{name} ListBoxItem style must not override FocusVisualStyle to {{x:Null}}.");
            }
        });

        runner.Add("RunLogVirtualization.HandleLogPreviewKey_RoutesVerticalScrollKeysAndSyncsPinToBottom", () =>
        {
            Exception? staEx = null;
            var t = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

                    var pinned = true;
                    var pinCalls = new List<bool>();
                    void SetPinned(bool value)
                    {
                        pinned = value;
                        pinCalls.Add(value);
                    }

                    // Null ScrollViewer guard before template application
                    Assert.False(TaskQueueView.HandleLogPreviewKey(Key.Down, null, SetPinned));
                    Assert.False(TaskQueueView.HandleLogPreviewKey(Key.Home, null, SetPinned));
                    Assert.Equal(0, pinCalls.Count);
                    Assert.True(pinned);

                    // Build a real scrollable WPF ScrollViewer with tall content
                    var panel = new StackPanel();
                    for (int i = 0; i < 120; i++)
                        panel.Children.Add(new TextBlock { Text = $"[12:00:00] [INFO] 键盘滚动日志 #{i}", Height = 24 });

                    var sv = new ScrollViewer
                    {
                        Width = 380,
                        Height = 200,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = panel,
                    };
                    var host = new Border { Width = 380, Height = 200, Child = sv };
                    host.Measure(new Size(380, 200));
                    host.Arrange(new Rect(0, 0, 380, 200));
                    host.UpdateLayout();

                    Assert.True(sv.ScrollableHeight > 0, $"Expected scrollable content, got ScrollableHeight={sv.ScrollableHeight}");
                    Assert.Equal(0.0, sv.VerticalOffset);

                    // Non-scroll keys must not be handled so Tab/Enter/Space keep working
                    Assert.False(TaskQueueView.HandleLogPreviewKey(Key.Tab, sv, SetPinned));
                    Assert.False(TaskQueueView.HandleLogPreviewKey(Key.Enter, sv, SetPinned));
                    Assert.False(TaskQueueView.HandleLogPreviewKey(Key.Space, sv, SetPinned));
                    Assert.Equal(0, pinCalls.Count);
                    Assert.Equal(0.0, sv.VerticalOffset);

                    // Down and PageDown scroll downward without forcing unpin
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.Down, sv, SetPinned));
                    host.UpdateLayout();
                    var afterDown = sv.VerticalOffset;
                    Assert.True(afterDown > 0, $"Expected VerticalOffset > 0 after Down, got {afterDown}");

                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.PageDown, sv, SetPinned));
                    host.UpdateLayout();
                    var afterPageDown = sv.VerticalOffset;
                    Assert.True(afterPageDown > afterDown, $"Expected VerticalOffset > {afterDown} after PageDown, got {afterPageDown}");

                    // End jumps to bottom and re-pins
                    pinned = false;
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.End, sv, SetPinned));
                    host.UpdateLayout();
                    Assert.True(pinned);
                    Assert.Equal(sv.ScrollableHeight, sv.VerticalOffset);

                    // Up unpins immediately and scrolls upward
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.Up, sv, SetPinned));
                    host.UpdateLayout();
                    Assert.False(pinned);
                    Assert.True(sv.VerticalOffset < sv.ScrollableHeight, "Expected Up to scroll upward from bottom.");

                    // Re-pin with End, then PageUp unpins and scrolls upward
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.End, sv, SetPinned));
                    host.UpdateLayout();
                    Assert.True(pinned);
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.PageUp, sv, SetPinned));
                    host.UpdateLayout();
                    Assert.False(pinned);
                    Assert.True(sv.VerticalOffset < sv.ScrollableHeight, "Expected PageUp to scroll upward from bottom.");

                    // Re-pin with End, then Home unpins and jumps to top
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.End, sv, SetPinned));
                    host.UpdateLayout();
                    Assert.True(pinned);
                    Assert.True(TaskQueueView.HandleLogPreviewKey(Key.Home, sv, SetPinned));
                    host.UpdateLayout();
                    Assert.False(pinned);
                    Assert.Equal(0.0, sv.VerticalOffset);
                }
                catch (Exception ex) { staEx = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (staEx is not null)
                throw new Exception("STA keyboard scroll check failed", staEx);
        });
    }

    private static void AssertFlatRowInvariant(TaskQueueViewModel tq)
    {
        var expectedCount = tq.LogCards.Count + tq.LogCards.Sum(c => c.Entries.Count);
        Assert.Equal(expectedCount, tq.FlatLogCardRows.Count);

        int flatIdx = 0;
        foreach (var card in tq.LogCards)
        {
            var headerRow = tq.FlatLogCardRows[flatIdx++];
            Assert.True(headerRow is LogCardHeaderRowViewModel, $"Expected header row at index {flatIdx - 1}.");
            Assert.True(ReferenceEquals(headerRow.Card, card), "Header row Card reference mismatch.");

            var expectedHeaderPos = card.Entries.Count == 0
                ? LogCardRowPosition.Standalone
                : LogCardRowPosition.First;
            Assert.Equal(expectedHeaderPos, headerRow.Position);

            for (int j = 0; j < card.Entries.Count; j++)
            {
                var entryRow = tq.FlatLogCardRows[flatIdx++];
                Assert.True(entryRow is LogCardEntryRowViewModel, $"Expected entry row at index {flatIdx - 1}.");
                Assert.True(ReferenceEquals(entryRow.Card, card), "Entry row Card reference mismatch.");
                Assert.True(ReferenceEquals(entryRow.Entry, card.Entries[j]), "Entry row Entry reference mismatch.");

                var expectedEntryPos = j == card.Entries.Count - 1
                    ? LogCardRowPosition.Last
                    : LogCardRowPosition.Middle;
                Assert.Equal(expectedEntryPos, entryRow.Position);
            }
        }
    }

    private static int CountVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = 0;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T)
                count++;
            count += CountVisualDescendants<T>(child);
        }
        return count;
    }
}
