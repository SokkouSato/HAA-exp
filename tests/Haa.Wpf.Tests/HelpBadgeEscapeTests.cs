using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Haa.Wpf.Views.Controls;

namespace Haa.Wpf.Tests;

public static class HelpBadgeEscapeTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("HelpBadge.EscapeDismissesOpenPopupFromHostWindowWithoutMovingFocus", () =>
        {
            RunOnSta(() =>
            {
                EnsureHelpBadgeResources();

                var siblingBox = new TextBox { Width = 120, Text = "sibling" };
                var siblingEscapeCount = 0;
                siblingBox.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key == Key.Escape)
                        siblingEscapeCount++;
                };

                var badge = new HelpBadge { HelpText = "悬停帮助说明" };
                var panel = new StackPanel();
                panel.Children.Add(siblingBox);
                panel.Children.Add(badge);

                var window = CreateOffscreenWindow(panel);
                try
                {
                    window.Show();
                    PumpDispatcher();

                    FocusManager.SetFocusedElement(window, siblingBox);
                    siblingBox.Focus();
                    Assert.True(ReferenceEquals(FocusManager.GetFocusedElement(window), siblingBox),
                        "Expected sibling TextBox to hold focus before opening HelpBadge.");
                    Assert.False(badge.TriggerButton.IsKeyboardFocused,
                        "HelpBadge trigger must not hold keyboard focus during hover-open simulation.");

                    // Simulate hover-open without moving keyboard focus into HelpBadge
                    badge.IsPopupOpen = true;
                    Assert.True(badge.IsPopupOpen);
                    Assert.True(ReferenceEquals(FocusManager.GetFocusedElement(window), siblingBox));

                    // Non-Escape key must not dismiss the popup or be handled by HelpBadge
                    var nonEscapeArgs = RaisePreviewKeyDown(window, siblingBox, Key.A);
                    Assert.False(nonEscapeArgs.Handled, "Non-Escape key should not be handled by HelpBadge.");
                    Assert.True(badge.IsPopupOpen, "Non-Escape key should leave HelpBadge popup open.");

                    // Escape tunnels through host Window, dismisses popup, marks Handled, and preserves sibling focus
                    var escapeArgs = RaisePreviewKeyDown(window, siblingBox, Key.Escape);
                    Assert.True(escapeArgs.Handled, "Escape should be handled while HelpBadge popup is open.");
                    Assert.False(badge.IsPopupOpen, "Escape should dismiss the open HelpBadge popup.");
                    Assert.False(badge.TriggerButton.IsChecked == true, "Dismissing popup should uncheck TriggerButton.");
                    Assert.Equal(0, siblingEscapeCount, "Handled Escape must not propagate to sibling PreviewKeyDown.");
                    Assert.True(ReferenceEquals(FocusManager.GetFocusedElement(window), siblingBox),
                        "Dismissing HelpBadge with Escape must preserve keyboard focus on the sibling control.");
                }
                finally
                {
                    if (window.IsVisible)
                        window.Close();
                    PumpDispatcher();
                }
            });
        });

        runner.Add("HelpBadge.ClosingOrUnloadingDetachesHostWindowEscapeHandler", () =>
        {
            RunOnSta(() =>
            {
                EnsureHelpBadgeResources();

                var siblingBox = new TextBox { Width = 120 };
                var badge = new HelpBadge { HelpText = "卸载清理测试" };
                var panel = new StackPanel();
                panel.Children.Add(siblingBox);
                panel.Children.Add(badge);

                var window = CreateOffscreenWindow(panel);
                try
                {
                    window.Show();
                    PumpDispatcher();

                    // 1. Closing popup detaches host window handler so subsequent Escape stays unhandled
                    badge.IsPopupOpen = true;
                    Assert.True(badge.IsPopupOpen);
                    badge.IsPopupOpen = false;

                    var escapeAfterClose = RaisePreviewKeyDown(window, siblingBox, Key.Escape);
                    Assert.False(escapeAfterClose.Handled,
                        "Escape should stay unhandled after HelpBadge popup has already closed.");

                    // 2. Unloading HelpBadge while popup is open closes popup and detaches host window handler
                    badge.IsPopupOpen = true;
                    Assert.True(badge.IsPopupOpen);

                    panel.Children.Remove(badge);
                    window.UpdateLayout();
                    PumpDispatcher();

                    Assert.False(badge.IsPopupOpen, "Unloading HelpBadge should close its popup.");
                    var escapeAfterUnload = RaisePreviewKeyDown(window, siblingBox, Key.Escape);
                    Assert.False(escapeAfterUnload.Handled,
                        "Escape should stay unhandled after HelpBadge is unloaded from the host Window.");

                    // 3. Detached HelpBadge (Window.GetWindow(this) == null) opens and dismisses without throwing
                    var detached = new HelpBadge { HelpText = "独立控件测试" };
                    detached.IsPopupOpen = true;
                    Assert.True(detached.IsPopupOpen);
                    detached.DismissPopup();
                    Assert.False(detached.IsPopupOpen);
                }
                finally
                {
                    if (window.IsVisible)
                        window.Close();
                    PumpDispatcher();
                }
            });
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (staEx is not null)
            throw new Exception("STA HelpBadge escape test failed", staEx);
    }

    private static void EnsureHelpBadgeResources()
    {
        if (Application.Current is null)
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        var appRes = Application.Current!.Resources;
        if (!appRes.Contains("HaaFontCaption"))
            appRes["HaaFontCaption"] = 12.0;
    }

    private static Window CreateOffscreenWindow(UIElement content)
    {
        return new Window
        {
            Width = 320,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            Content = content,
        };
    }

    private static KeyEventArgs RaisePreviewKeyDown(Window hostWindow, UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(hostWindow);
        Assert.NotNull(source, "Expected shown host Window to have a PresentationSource.");

        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source!, 0, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
            Source = target,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static void PumpDispatcher(DispatcherPriority priority = DispatcherPriority.Background)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            priority,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
