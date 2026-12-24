using System.Windows.Input;
using System.Xml.Linq;

namespace Haa.Wpf.Tests;

public static class MainWindowToastEscapeTests
{
    public static void Register(TestRunner testRunner, string repoRoot)
    {
        testRunner.Add("Accessibility.MainWindow_ShouldDismissToastOnWindowKeyDown_GuardsKeyHandledVisibilityAndPopups", () =>
        {
            // Visible toast + unhandled Escape + no open popup/dropdown -> dismisses toast
            Assert.True(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Escape,
                isHandled: false,
                isToastVisible: true,
                hasOpenPopupOrDropDown: false));

            // Hidden toast -> does not handle Escape
            Assert.False(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Escape,
                isHandled: false,
                isToastVisible: false,
                hasOpenPopupOrDropDown: false));

            // Non-Escape keys -> never dismiss toast
            Assert.False(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Enter,
                isHandled: false,
                isToastVisible: true,
                hasOpenPopupOrDropDown: false));
            Assert.False(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Space,
                isHandled: false,
                isToastVisible: true,
                hasOpenPopupOrDropDown: false));
            Assert.False(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Tab,
                isHandled: false,
                isToastVisible: true,
                hasOpenPopupOrDropDown: false));

            // Already handled by child control (e.g. HelpBadge popup or ComboBox) -> does not dismiss toast
            Assert.False(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Escape,
                isHandled: true,
                isToastVisible: true,
                hasOpenPopupOrDropDown: false));

            // Open ComboBox dropdown or Popup in ancestry -> does not dismiss toast
            Assert.False(MainWindow.ShouldDismissToastOnWindowKeyDown(
                Key.Escape,
                isHandled: false,
                isToastVisible: true,
                hasOpenPopupOrDropDown: true));
        });

        testRunner.Add("Accessibility.MainWindow_ToastEscapeXamlWiring_UsesWindowLevelKeyDown", () =>
        {
            var wpfRoot = Path.Combine(repoRoot, "src", "Haa.Wpf");
            var mainWindowXamlPath = Path.Combine(wpfRoot, "MainWindow.xaml");
            var doc = XDocument.Load(mainWindowXamlPath);
            var root = doc.Root;
            Assert.True(root is not null, "MainWindow.xaml must have a root element.");

            var windowKeyDown = root!.Attribute("KeyDown")?.Value;
            Assert.Equal("OnWindowKeyDown", windowKeyDown);

            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
            var toastHost = doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Attribute(xNs + "Name")?.Value, "ToastHost", StringComparison.Ordinal));
            Assert.True(toastHost is not null, "MainWindow.xaml must declare ToastHost.");
            Assert.True(
                toastHost!.Attribute("PreviewKeyDown") is null,
                "ToastHost must not bind PreviewKeyDown; Escape dismissal should bubble to MainWindow.KeyDown.");

            var toastCloseButton = doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Attribute(xNs + "Name")?.Value, "ToastCloseButton", StringComparison.Ordinal));
            Assert.True(toastCloseButton is not null, "MainWindow.xaml must declare ToastCloseButton.");
            Assert.Contains("Esc", toastCloseButton!.Attribute("ToolTip")?.Value ?? "");
        });
    }
}
