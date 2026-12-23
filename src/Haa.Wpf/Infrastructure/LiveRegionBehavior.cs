using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Pure deduplication and visibility-gating state machine for live-region announcements.
/// </summary>
public sealed class LiveRegionAnnouncementTracker
{
    private string? _lastAnnouncedText;

    public string? LastAnnouncedText => _lastAnnouncedText;

    /// <summary>
    /// Evaluates whether <paramref name="text"/> should be announced while <paramref name="isVisible"/>.
    /// Empty text or hidden state resets deduplication so a subsequent reappearance announces again.
    /// </summary>
    public bool TryConsumeForAnnouncement(string? text, bool isVisible)
    {
        var normalized = (text ?? "").Trim();
        if (!isVisible || normalized.Length == 0)
        {
            _lastAnnouncedText = null;
            return false;
        }

        if (string.Equals(_lastAnnouncedText, normalized, StringComparison.Ordinal))
            return false;

        _lastAnnouncedText = normalized;
        return true;
    }

    public void Reset() => _lastAnnouncedText = null;
}

/// <summary>
/// Reusable WPF attached behavior that configures <see cref="AutomationProperties.LiveSettingProperty"/>
/// and raises <see cref="AutomationEvents.LiveRegionChanged"/> when bound <see cref="TextBlock.Text"/>
/// or effective visibility changes, with deduplication, Background deferral, and optional debouncing.
/// </summary>
public static class LiveRegionBehavior
{
    public static readonly DependencyProperty SettingProperty =
        DependencyProperty.RegisterAttached(
            "Setting",
            typeof(AutomationLiveSetting),
            typeof(LiveRegionBehavior),
            new PropertyMetadata(AutomationLiveSetting.Off, OnSettingChanged));

    public static readonly DependencyProperty DebounceMillisecondsProperty =
        DependencyProperty.RegisterAttached(
            "DebounceMilliseconds",
            typeof(int),
            typeof(LiveRegionBehavior),
            new PropertyMetadata(0, OnDebounceMillisecondsChanged));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(LiveRegionState),
            typeof(LiveRegionBehavior),
            new PropertyMetadata(null));

    public static AutomationLiveSetting GetSetting(DependencyObject obj)
        => (AutomationLiveSetting)obj.GetValue(SettingProperty);

    public static void SetSetting(DependencyObject obj, AutomationLiveSetting value)
        => obj.SetValue(SettingProperty, value);

    public static int GetDebounceMilliseconds(DependencyObject obj)
        => (int)obj.GetValue(DebounceMillisecondsProperty);

    public static void SetDebounceMilliseconds(DependencyObject obj, int value)
        => obj.SetValue(DebounceMillisecondsProperty, value);

    private static void OnSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        var newSetting = (AutomationLiveSetting)e.NewValue;
        AutomationProperties.SetLiveSetting(element, newSetting);

        var state = (LiveRegionState?)element.GetValue(StateProperty);
        if (newSetting == AutomationLiveSetting.Off)
        {
            if (state is not null)
            {
                state.Dispose();
                element.ClearValue(StateProperty);
            }
            return;
        }

        if (state is null)
        {
            state = new LiveRegionState(element, GetDebounceMilliseconds(element));
            element.SetValue(StateProperty, state);
        }
        else
        {
            state.UpdateDebounce(GetDebounceMilliseconds(element));
            state.ScheduleAnnouncement();
        }
    }

    private static void OnDebounceMillisecondsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        if (element.GetValue(StateProperty) is LiveRegionState state)
            state.UpdateDebounce((int)e.NewValue);
    }

    private sealed class LiveRegionState : IDisposable
    {
        private static readonly DependencyPropertyDescriptor? TextDescriptor =
            DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        private static readonly DependencyPropertyDescriptor? VisibilityDescriptor =
            DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(UIElement));

        private readonly FrameworkElement _element;
        private readonly LiveRegionAnnouncementTracker _tracker = new();
        private DispatcherTimer? _debounceTimer;
        private int _debounceMilliseconds;
        private bool _isAttached;
        private bool _isDisposed;
        private bool _pendingDispatch;

        public LiveRegionState(FrameworkElement element, int debounceMilliseconds)
        {
            _element = element;
            _debounceMilliseconds = Math.Max(0, debounceMilliseconds);

            _element.Loaded += OnLoaded;
            _element.Unloaded += OnUnloaded;
            AttachWatchers();

            if (_element.IsLoaded && _element.IsVisible)
                ScheduleAnnouncement();
        }

        public void UpdateDebounce(int debounceMilliseconds)
        {
            _debounceMilliseconds = Math.Max(0, debounceMilliseconds);
            if (_debounceTimer is not null)
            {
                if (_debounceMilliseconds <= 0)
                {
                    _debounceTimer.Stop();
                    _debounceTimer = null;
                }
                else
                {
                    _debounceTimer.Interval = TimeSpan.FromMilliseconds(_debounceMilliseconds);
                }
            }
        }

        public void ScheduleAnnouncement()
        {
            if (_isDisposed)
                return;

            if (!_element.IsVisible)
            {
                _tracker.Reset();
                _debounceTimer?.Stop();
                return;
            }

            if (_debounceMilliseconds > 0)
            {
                _debounceTimer ??= CreateDebounceTimer();
                _debounceTimer.Stop();
                _debounceTimer.Interval = TimeSpan.FromMilliseconds(_debounceMilliseconds);
                _debounceTimer.Start();
                return;
            }

            QueueBackgroundRaise();
        }

        private DispatcherTimer CreateDebounceTimer()
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background, _element.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(_debounceMilliseconds)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                RaiseIfNeeded();
            };
            return timer;
        }

        private void QueueBackgroundRaise()
        {
            if (_pendingDispatch || _isDisposed)
                return;

            _pendingDispatch = true;
            _element.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _pendingDispatch = false;
                RaiseIfNeeded();
            }));
        }

        private void RaiseIfNeeded()
        {
            if (_isDisposed || !_element.IsLoaded)
                return;

            var text = ExtractAnnouncementText(_element);
            if (!_tracker.TryConsumeForAnnouncement(text, _element.IsVisible))
                return;

            var peer = UIElementAutomationPeer.FromElement(_element)
                       ?? UIElementAutomationPeer.CreatePeerForElement(_element);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private static string ExtractAnnouncementText(FrameworkElement element)
        {
            if (element is TextBlock tb)
                return tb.Text ?? "";

            var name = AutomationProperties.GetName(element);
            return name ?? "";
        }

        private void AttachWatchers()
        {
            if (_isAttached || _isDisposed)
                return;

            _isAttached = true;
            _element.IsVisibleChanged += OnIsVisibleChanged;
            VisibilityDescriptor?.AddValueChanged(_element, OnVisibilityChanged);
            if (_element is TextBlock)
                TextDescriptor?.AddValueChanged(_element, OnTextChanged);
        }

        private void DetachWatchers()
        {
            if (!_isAttached)
                return;

            _isAttached = false;
            _element.IsVisibleChanged -= OnIsVisibleChanged;
            VisibilityDescriptor?.RemoveValueChanged(_element, OnVisibilityChanged);
            if (_element is TextBlock)
                TextDescriptor?.RemoveValueChanged(_element, OnTextChanged);
            _debounceTimer?.Stop();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AttachWatchers();
            ScheduleAnnouncement();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _tracker.Reset();
            DetachWatchers();
        }

        private void OnTextChanged(object? sender, EventArgs e)
        {
            ScheduleAnnouncement();
        }

        private void OnVisibilityChanged(object? sender, EventArgs e)
        {
            ScheduleAnnouncement();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true)
                ScheduleAnnouncement();
            else
            {
                _tracker.Reset();
                _debounceTimer?.Stop();
            }
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            _element.Loaded -= OnLoaded;
            _element.Unloaded -= OnUnloaded;
            DetachWatchers();
            _debounceTimer = null;
            _tracker.Reset();
        }
    }
}
