using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;
using Haa.Wpf.Views;

namespace Haa.Wpf;

public partial class MainWindow : HandyControl.Controls.Window
{
    private readonly MainViewModel? _vm;
    private readonly DispatcherTimer _toastTimer;
    private readonly ToastTimingController _toastTiming;
    private TrayIconService? _trayService;
    private bool _hiddenToTray;
    private bool _explicitExitRequested;
    private int _previousTabIndex;

    public MainWindow()
    {
        InitializeComponent();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(ToastTimingController.DefaultInfoDurationSeconds) };
        _toastTiming = new ToastTimingController(
            startTimer: interval =>
            {
                _toastTimer.Stop();
                _toastTimer.Interval = interval;
                _toastTimer.Start();
            },
            stopTimer: () => _toastTimer.Stop());
        _toastTimer.Tick += (_, _) =>
        {
            _toastTiming.OnTimerTick();
            ToastHost.Visibility = Visibility.Collapsed;
        };
        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Closed += (_, _) =>
        {
            _trayService?.Dispose();
            _trayService = null;
            WindowsToastHelper.Cleanup();
        };
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        _vm = viewModel;
        _previousTabIndex = viewModel.SelectedTabIndex;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.BringToFrontRequested += OnBringToFrontRequested;
        viewModel.TrayPreferencesChanged += UpdateTrayIconState;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        _trayService = new TrayIconService(
            this,
            onRestore: OnBringToFrontRequested,
            isRunningProvider: () => _vm.TaskQueue.IsRunning,
            onToggleRun: () => _ = _vm.TaskQueue.LinkStartOrStopAsync(),
            onExit: () =>
            {
                MarkExplicitExit();
                Application.Current?.Shutdown();
            });
        _trayService.Attach();

        if (WindowState == WindowState.Minimized && _vm.MinimizeToTray)
            HideToTray();
        else
            UpdateTrayIconState();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        if (WindowState == WindowState.Minimized && _vm.MinimizeToTray)
        {
            HideToTray();
        }
        else if (WindowState != WindowState.Minimized)
        {
            if (_hiddenToTray)
            {
                _hiddenToTray = false;
                ShowInTaskbar = true;
            }
            UpdateTrayIconState();
        }
    }

    public void MarkExplicitExit() => _explicitExitRequested = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm is not null &&
            TryHandleClosingToTray(
                closeToTray: _vm.CloseToTray,
                explicitExitRequested: _explicitExitRequested,
                smokeUiMode: _vm.LaunchOptions.SmokeUi,
                tryHideToTray: TryHideToTrayCore,
                out var cancelClose) &&
            cancelClose)
        {
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
    }

    private void HideToTray()
        => _ = TryHideToTrayCore();

    private bool TryHideToTrayCore()
    {
        if (_vm is null || _trayService is null)
        {
            _hiddenToTray = false;
            if (!ShowInTaskbar)
                ShowInTaskbar = true;
            return false;
        }

        return TryHideToTray(
            ensureTrayVisible: () => _trayService.SetVisible(true, _vm.TitleText),
            setShowInTaskbar: show =>
            {
                if (ShowInTaskbar != show)
                    ShowInTaskbar = show;
            },
            hideWindow: Hide,
            out _hiddenToTray);
    }

    internal static bool TryHandleClosingToTray(
        bool closeToTray,
        bool explicitExitRequested,
        bool smokeUiMode,
        Func<bool> tryHideToTray,
        out bool cancelClose)
    {
        if (!closeToTray || explicitExitRequested || smokeUiMode)
        {
            cancelClose = false;
            return false;
        }

        if (tryHideToTray())
        {
            cancelClose = true;
            return true;
        }

        cancelClose = false;
        return false;
    }

    internal static bool TryHideToTray(
        Func<bool> ensureTrayVisible,
        Action<bool> setShowInTaskbar,
        Action hideWindow,
        out bool hiddenToTray)
    {
        if (!ensureTrayVisible())
        {
            hiddenToTray = false;
            setShowInTaskbar(true);
            return false;
        }

        hiddenToTray = true;
        // Hide the window BEFORE updating ShowInTaskbar so Win32/DWM does not flash
        // an extended-style frame redraw on a still-visible window.
        hideWindow();
        setShowInTaskbar(false);
        return true;
    }

    public void UpdateTrayIconState()
    {
        if (_vm is null || _trayService is null) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateTrayIconState);
            return;
        }
        var shouldShow = _vm.ShowTrayIcon || _hiddenToTray || (WindowState == WindowState.Minimized && _vm.MinimizeToTray);
        _trayService.SetVisible(shouldShow, _vm.TitleText);
    }

    public bool TryShowTrayBalloon(string title, string message, bool isError = false)
        => _trayService?.TryShowBalloon(title, message, isError) == true;

    private void OnBringToFrontRequested()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnBringToFrontRequested);
            return;
        }
        _hiddenToTray = false;
        if (!ShowInTaskbar)
            ShowInTaskbar = true;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Show();
        Activate();
        UpdateTrayIconState();
    }

    public void ShowInAppToast(string title, string message, bool isError = false, double? durationSeconds = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowInAppToast(title, message, isError, durationSeconds));
            return;
        }

        var t = (title ?? "").Trim();
        var m = (message ?? "").Trim();
        var text = string.IsNullOrEmpty(m)
            ? (string.IsNullOrEmpty(t) ? "HAA" : t)
            : (string.IsNullOrEmpty(t) || string.Equals(t, "HAA", StringComparison.OrdinalIgnoreCase) || m.StartsWith(t, StringComparison.OrdinalIgnoreCase)
                ? m
                : $"{t} / {m}");

        LiveRegionBehavior.SetSetting(
            ToastMessageText,
            isError ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        ToastMessageText.Text = text;
        ToastTimeText.Text = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
        var statusBrush = TryFindResource(isError ? "HaaDangerTextBrush" : "HaaAccentTextBrush") as Brush
                          ?? (isError ? Brushes.Crimson : Brushes.DarkOrange);
        ToastIconFrame.BorderBrush = TryFindResource(isError ? "HaaDangerBrush" : "HaaAccentBorderBrush") as Brush
                                     ?? statusBrush;
        ToastMessageText.Foreground = isError
            ? statusBrush
            : (TryFindResource("HaaTextPrimaryBrush") as Brush ?? Brushes.Black);
        ToastHost.Visibility = Visibility.Visible;
        TransitionHelper.AnimateEntrance(ToastHost, offsetY: 0, offsetX: 16);

        var disableAutoDismiss = _vm?.DisableToastAutoDismiss ?? false;
        var configuredInfoDuration = _vm?.InfoToastDurationSeconds ?? ToastTimingController.DefaultInfoDurationSeconds;
        var effectiveSeconds = ToastTimingController.ResolveDurationSeconds(
            isError,
            durationSeconds,
            disableAutoDismiss,
            configuredInfoDuration);
        _toastTiming.Show(effectiveSeconds);
    }

    private void DismissToast()
    {
        var shouldRestoreFocus = ToastHost.IsKeyboardFocusWithin;
        _toastTiming.Dismiss();
        ToastHost.Visibility = Visibility.Collapsed;
        if (shouldRestoreFocus)
            MainTabControl.Focus();
    }

    private void OnDismissToastClick(object sender, RoutedEventArgs e)
    {
        DismissToast();
    }

    private void OnToastMouseEnter(object sender, MouseEventArgs e)
    {
        _toastTiming.SetPointerOver(true);
    }

    private void OnToastMouseLeave(object sender, MouseEventArgs e)
    {
        _toastTiming.SetPointerOver(false);
    }

    private void OnToastKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _toastTiming.SetKeyboardFocusWithin(e.NewValue is true);
    }

    internal static bool ShouldDismissToastOnWindowKeyDown(
        Key key,
        bool isHandled,
        bool isToastVisible,
        bool hasOpenPopupOrDropDown)
        => key == Key.Escape && !isHandled && isToastVisible && !hasOpenPopupOrDropDown;

    private static bool HasOpenPopupOrDropDown(object? originalSource)
    {
        var current = originalSource as DependencyObject;
        while (current is not null)
        {
            if (current is System.Windows.Controls.ComboBox { IsDropDownOpen: true }
                || current is System.Windows.Controls.Primitives.Popup { IsOpen: true })
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (!ShouldDismissToastOnWindowKeyDown(
                e.Key,
                e.Handled,
                ToastHost.Visibility == Visibility.Visible,
                HasOpenPopupOrDropDown(e.OriginalSource)))
        {
            return;
        }

        DismissToast();
        e.Handled = true;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TitleText))
        {
            UpdateTrayIconState();
            return;
        }

        if (e.PropertyName != nameof(MainViewModel.SelectedTabIndex) || _vm is null)
            return;

        var newIndex = _vm.SelectedTabIndex;
        var deltaX = newIndex > _previousTabIndex ? 14 : (newIndex < _previousTabIndex ? -14 : 0);
        _previousTabIndex = newIndex;

        EnsureTabContentLoaded(newIndex);
        if (MainTabControl.Template?.FindName("PART_SelectedContentHost", MainTabControl) is UIElement host)
            TransitionHelper.AnimateEntrance(host, offsetY: 0, offsetX: deltaX, animateOpacity: false);
    }

    public void EnsureTabContentLoaded(int tabIndex)
    {
        if (_vm is null) return;
        switch (tabIndex)
        {
            case 1 when CopilotTab.Content is null:
                CopilotTab.Content = new CopilotView { DataContext = _vm.Copilot };
                break;
            case 2 when ToolboxTab.Content is null:
                ToolboxTab.Content = new ToolboxView { DataContext = _vm.Toolbox };
                break;
            case 3 when SettingsTab.Content is null:
                SettingsTab.Content = new SettingsView { DataContext = _vm.Settings };
                break;
        }
    }
}
