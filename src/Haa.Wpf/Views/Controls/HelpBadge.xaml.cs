using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Views.Controls;

public partial class HelpBadge : UserControl
{
    private readonly DispatcherTimer _closeTimer;
    private bool _isPinnedByToggle;
    private bool _isPointerOverPopup;
    private Window? _attachedWindow;

    public static readonly DependencyProperty HelpTextProperty = DependencyProperty.Register(
        nameof(HelpText),
        typeof(string),
        typeof(HelpBadge),
        new PropertyMetadata("", OnHelpTextChanged));

    public static readonly DependencyProperty HasHelpTextProperty = DependencyProperty.Register(
        nameof(HasHelpText),
        typeof(bool),
        typeof(HelpBadge),
        new PropertyMetadata(false));

    public static readonly DependencyProperty ResolvedHelpTextProperty = DependencyProperty.Register(
        nameof(ResolvedHelpText),
        typeof(string),
        typeof(HelpBadge),
        new PropertyMetadata(""));

    public static readonly DependencyProperty HelpTitleProperty = DependencyProperty.Register(
        nameof(HelpTitle),
        typeof(string),
        typeof(HelpBadge),
        new PropertyMetadata("帮助说明"));

    public static readonly DependencyProperty IsPopupOpenProperty = DependencyProperty.Register(
        nameof(IsPopupOpen),
        typeof(bool),
        typeof(HelpBadge),
        new PropertyMetadata(false, OnIsPopupOpenChanged));

    public string HelpText
    {
        get => (string)GetValue(HelpTextProperty);
        set => SetValue(HelpTextProperty, value);
    }

    public bool HasHelpText
    {
        get => (bool)GetValue(HasHelpTextProperty);
        private set => SetValue(HasHelpTextProperty, value);
    }

    public string ResolvedHelpText
    {
        get => (string)GetValue(ResolvedHelpTextProperty);
        private set => SetValue(ResolvedHelpTextProperty, value);
    }

    public string HelpTitle
    {
        get => (string)GetValue(HelpTitleProperty);
        set => SetValue(HelpTitleProperty, value);
    }

    public bool IsPopupOpen
    {
        get => (bool)GetValue(IsPopupOpenProperty);
        set => SetValue(IsPopupOpenProperty, value);
    }

    public ToggleButton TriggerButton => HelpToggleButton;

    public string PopupText => HelpPopupTextBlock.Text;

    public HelpBadge()
    {
        InitializeComponent();
        _closeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(140)
        };
        _closeTimer.Tick += OnCloseTimerTick;
        Unloaded += OnUnloaded;
    }

    public void DismissPopup()
    {
        _closeTimer.Stop();
        _isPinnedByToggle = false;
        IsPopupOpen = false;
        HelpToggleButton.IsChecked = false;
    }

    private static void OnHelpTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (HelpBadge)d;
        var text = (e.NewValue as string)?.Trim() ?? "";
        ctrl.ResolvedHelpText = text;
        ctrl.HasHelpText = text.Length > 0;
        ctrl.Visibility = ctrl.HasHelpText ? Visibility.Visible : Visibility.Collapsed;
        ctrl.HelpPopupTextBlock.Text = text;
        if (!ctrl.HasHelpText)
            ctrl.DismissPopup();
    }

    private void OnHelpToggleClick(object sender, RoutedEventArgs e)
    {
        if (!HasHelpText)
            return;

        _closeTimer.Stop();
        if (HelpToggleButton.IsChecked == true)
        {
            _isPinnedByToggle = true;
            IsPopupOpen = true;
        }
        else
        {
            _isPinnedByToggle = false;
            IsPopupOpen = false;
        }
    }

    private void OnTriggerMouseEnter(object sender, MouseEventArgs e)
    {
        _closeTimer.Stop();
        AnimateBadgeOpacity(1.0);
        if (HasHelpText)
            IsPopupOpen = true;
    }

    private void OnTriggerMouseLeave(object sender, MouseEventArgs e)
    {
        AnimateBadgeOpacity(0.88);
        ScheduleCloseIfNotPinned();
    }

    private void OnPopupMouseEnter(object sender, MouseEventArgs e)
    {
        _isPointerOverPopup = true;
        _closeTimer.Stop();
    }

    private void OnPopupMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerOverPopup = false;
        ScheduleCloseIfNotPinned();
    }

    private void OnHelpPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsPopupOpen)
        {
            DismissPopup();
            e.Handled = true;
        }
    }

    private void OnTriggerLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_isPointerOverPopup && !HelpToggleButton.IsMouseOver)
        {
            DismissPopup();
        }
    }

    private void OnCloseTimerTick(object? sender, EventArgs e)
    {
        _closeTimer.Stop();
        if (_isPinnedByToggle)
            return;

        if (!HelpToggleButton.IsMouseOver && !_isPointerOverPopup && !HelpToggleButton.IsKeyboardFocused)
            IsPopupOpen = false;
    }

    private void ScheduleCloseIfNotPinned()
    {
        if (_isPinnedByToggle)
            return;

        _closeTimer.Stop();
        _closeTimer.Start();
    }

    private static void OnIsPopupOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (HelpBadge)d;
        if (e.NewValue is true)
        {
            ctrl.AttachWindowEscapeHandler();
        }
        else
        {
            ctrl.DetachWindowEscapeHandler();
        }
    }

    private void AttachWindowEscapeHandler()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_attachedWindow, window))
            return;

        DetachWindowEscapeHandler();
        if (window is null)
            return;

        _attachedWindow = window;
        _attachedWindow.PreviewKeyDown += OnHelpPreviewKeyDown;
    }

    private void DetachWindowEscapeHandler()
    {
        if (_attachedWindow is null)
            return;

        _attachedWindow.PreviewKeyDown -= OnHelpPreviewKeyDown;
        _attachedWindow = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _closeTimer.Stop();
        DetachWindowEscapeHandler();
        IsPopupOpen = false;
    }

    private void AnimateBadgeOpacity(double target)
    {
        var dur = TransitionHelper.Duration <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(140);
        BadgeBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(target, new Duration(dur)));
    }
}
