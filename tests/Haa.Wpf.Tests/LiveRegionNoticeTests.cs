using System.Xml.Linq;

namespace Haa.Wpf.Tests;

public static class LiveRegionNoticeTests
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace InfraNs = "clr-namespace:Haa.Wpf.Infrastructure";

    public static void Register(TestRunner runner, string repoRoot)
    {
        runner.Add("LiveRegionNotice.CardPickerDialog_CountLabelHasPoliteDebouncedLiveRegion", () =>
        {
            var xamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Controls", "CardPickerDialog.xaml");
            var doc = XDocument.Load(xamlPath);
            var root = doc.Root ?? throw new InvalidOperationException("CardPickerDialog.xaml has no root element.");

            Assert.Equal(InfraNs.NamespaceName, root.GetNamespaceOfPrefix("infra")?.NamespaceName);

            var countLabel = doc.Descendants(WpfNs + "TextBlock")
                .SingleOrDefault(e => string.Equals((string?)e.Attribute(XamlNs + "Name"), "CountLabel", StringComparison.Ordinal));
            Assert.True(countLabel is not null, "CardPickerDialog.xaml must define TextBlock x:Name=\"CountLabel\".");
            Assert.Equal("Polite", (string?)countLabel!.Attribute(InfraNs + "LiveRegionBehavior.Setting"));
            Assert.Equal("300", (string?)countLabel.Attribute(InfraNs + "LiveRegionBehavior.DebounceMilliseconds"));
        });

        runner.Add("LiveRegionNotice.DebugCleanupToolView_DirectoryStatsSummaryHasPoliteLiveRegion", () =>
        {
            var xamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Tools", "DebugCleanupToolView.xaml");
            var doc = XDocument.Load(xamlPath);

            var statsText = doc.Descendants(WpfNs + "TextBlock")
                .SingleOrDefault(e => string.Equals((string?)e.Attribute("Text"), "{Binding DirectoryStatsSummary}", StringComparison.Ordinal));
            Assert.True(statsText is not null, "DebugCleanupToolView.xaml must bind TextBlock to DirectoryStatsSummary.");
            Assert.Equal("Polite", (string?)statsText!.Attribute(InfraNs + "LiveRegionBehavior.Setting"));
        });

        runner.Add("LiveRegionNotice.HeartpickToolView_PoolCountsHavePoliteLiveRegionsWithCustomDebounce", () =>
        {
            var xamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Tools", "HeartpickToolView.xaml");
            var doc = XDocument.Load(xamlPath);

            var quickPreview = doc.Descendants(WpfNs + "TextBlock")
                .SingleOrDefault(e => string.Equals((string?)e.Attribute("Text"), "{Binding QuickPoolPreviewText}", StringComparison.Ordinal));
            Assert.True(quickPreview is not null, "HeartpickToolView.xaml must bind TextBlock to QuickPoolPreviewText.");
            Assert.Equal("Polite", (string?)quickPreview!.Attribute(InfraNs + "LiveRegionBehavior.Setting"));

            var customSummary = doc.Descendants(WpfNs + "TextBlock")
                .SingleOrDefault(e => string.Equals((string?)e.Attribute("Text"), "{Binding CustomSelectionSummary}", StringComparison.Ordinal));
            Assert.True(customSummary is not null, "HeartpickToolView.xaml must bind TextBlock to CustomSelectionSummary.");
            Assert.Equal("Polite", (string?)customSummary!.Attribute(InfraNs + "LiveRegionBehavior.Setting"));
            Assert.Equal("300", (string?)customSummary.Attribute(InfraNs + "LiveRegionBehavior.DebounceMilliseconds"));
        });

        runner.Add("LiveRegionNotice.HeartpickToolView_StatusNoticeIsHoistedToRootRowAndAssertiveAcrossAllStages", () =>
        {
            var xamlPath = Path.Combine(repoRoot, "src", "Haa.Wpf", "Views", "Tools", "HeartpickToolView.xaml");
            var doc = XDocument.Load(xamlPath);
            var userControl = doc.Root ?? throw new InvalidOperationException("HeartpickToolView.xaml has no root element.");

            var rootGrid = userControl.Elements(WpfNs + "Grid").Single();
            var rowDefs = rootGrid.Element(WpfNs + "Grid.RowDefinitions")?.Elements(WpfNs + "RowDefinition").ToList();
            Assert.True(rowDefs is not null && rowDefs.Count == 2, "HeartpickToolView root Grid must define 2 rows (Auto notice + * stages).");
            Assert.Equal("Auto", (string?)rowDefs![0].Attribute("Height"));
            Assert.Equal("*", (string?)rowDefs[1].Attribute("Height"));

            var statusNoticeBlocks = doc.Descendants(WpfNs + "TextBlock")
                .Where(e => string.Equals((string?)e.Attribute("Text"), "{Binding StatusNotice}", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(1, statusNoticeBlocks.Count);

            var statusNoticeText = statusNoticeBlocks[0];
            Assert.Equal("Assertive", (string?)statusNoticeText.Attribute(InfraNs + "LiveRegionBehavior.Setting"));

            var noticeHost = statusNoticeText.Parent == rootGrid ? statusNoticeText : statusNoticeText.Parent;
            Assert.True(noticeHost is not null && noticeHost.Parent == rootGrid,
                "StatusNotice must be hosted directly under the root Grid (outside IsHomeStage).");
            Assert.Equal("0", (string?)noticeHost!.Attribute("Grid.Row"));
            var hostVisibility = (string?)noticeHost.Attribute("Visibility") ?? (string?)statusNoticeText.Attribute("Visibility");
            Assert.True(hostVisibility is not null && hostVisibility.Contains("StatusNotice", StringComparison.Ordinal) && hostVisibility.Contains("NonEmptyToVis", StringComparison.Ordinal),
                "StatusNotice root banner must collapse via NonEmptyToVis when empty.");

            var stageBindings = new[]
            {
                "IsHomeStage",
                "IsSelectPoolStage",
                "IsQuestionStage",
                "IsBoardStage",
            };
            foreach (var stageBinding in stageBindings)
            {
                var stageElement = rootGrid.Elements()
                    .SingleOrDefault(e => ((string?)e.Attribute("Visibility"))?.Contains(stageBinding, StringComparison.Ordinal) == true);
                Assert.True(stageElement is not null, $"Root Grid must contain direct child stage bound to {stageBinding}.");
                Assert.Equal("1", (string?)stageElement!.Attribute("Grid.Row"));
                Assert.False(stageElement.Descendants().Contains(statusNoticeText),
                    $"StatusNotice must not be nested inside {stageBinding}.");
            }
        });
    }
}
