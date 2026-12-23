namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Pure timing policy and pause/resume state machine for in-app floating toast notifications.
/// Supports WCAG 2.2 SC 2.2.1 (Timing Adjustable): pause on pointer hover or keyboard focus,
/// persistent error toasts by default, disable auto-dismiss, and up to 10x info duration scaling.
/// </summary>
public sealed class ToastTimingController
{
    public const double DefaultInfoDurationSeconds = 3.0;
    public const double MinInfoDurationSeconds = 3.0;
    public const double MaxInfoDurationSeconds = 30.0;

    private static readonly TimeSpan MinResumeInterval = TimeSpan.FromMilliseconds(250);

    private readonly Func<DateTime> _utcNow;
    private readonly Action<TimeSpan> _startTimer;
    private readonly Action _stopTimer;

    private DateTime? _timerStartedUtc;
    private TimeSpan _remainingDuration = TimeSpan.Zero;

    public bool IsVisible { get; private set; }
    public bool IsPointerOver { get; private set; }
    public bool IsKeyboardFocusWithin { get; private set; }
    public bool IsPaused => IsPointerOver || IsKeyboardFocusWithin;
    public bool IsTimerRunning { get; private set; }
    public TimeSpan RemainingDuration => _remainingDuration;

    public ToastTimingController(
        Action<TimeSpan> startTimer,
        Action stopTimer,
        Func<DateTime>? utcNow = null)
    {
        _startTimer = startTimer ?? throw new ArgumentNullException(nameof(startTimer));
        _stopTimer = stopTimer ?? throw new ArgumentNullException(nameof(stopTimer));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static double ClampInfoDurationSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            return DefaultInfoDurationSeconds;

        return Math.Clamp(seconds, MinInfoDurationSeconds, MaxInfoDurationSeconds);
    }

    /// <summary>
    /// Resolves effective auto-dismiss duration in seconds (0 means persistent until dismissed).
    /// </summary>
    public static double ResolveDurationSeconds(
        bool isError,
        double? callerDurationOverride,
        bool disableAutoDismiss,
        double configuredInfoDurationSeconds)
    {
        if (callerDurationOverride.HasValue)
        {
            var overrideVal = callerDurationOverride.Value;
            if (double.IsNaN(overrideVal) || double.IsInfinity(overrideVal) || overrideVal <= 0)
                return 0;
            return overrideVal;
        }

        if (isError)
            return 0;

        if (disableAutoDismiss)
            return 0;

        return ClampInfoDurationSeconds(configuredInfoDurationSeconds);
    }

    public void Show(double effectiveDurationSeconds)
    {
        StopTimerInternal();
        IsVisible = true;
        _remainingDuration = effectiveDurationSeconds > 0
            ? TimeSpan.FromSeconds(effectiveDurationSeconds)
            : TimeSpan.Zero;

        if (_remainingDuration > TimeSpan.Zero && !IsPaused)
            StartTimerInternal(_remainingDuration);
    }

    public void SetPointerOver(bool isPointerOver)
    {
        if (IsPointerOver == isPointerOver)
            return;

        IsPointerOver = isPointerOver;
        UpdatePauseState();
    }

    public void SetKeyboardFocusWithin(bool isKeyboardFocusWithin)
    {
        if (IsKeyboardFocusWithin == isKeyboardFocusWithin)
            return;

        IsKeyboardFocusWithin = isKeyboardFocusWithin;
        UpdatePauseState();
    }

    public void Dismiss()
    {
        StopTimerInternal();
        IsVisible = false;
        _remainingDuration = TimeSpan.Zero;
    }

    public void OnTimerTick()
    {
        StopTimerInternal();
        IsVisible = false;
        _remainingDuration = TimeSpan.Zero;
    }

    private void UpdatePauseState()
    {
        if (!IsVisible || _remainingDuration <= TimeSpan.Zero)
            return;

        if (IsPaused)
        {
            if (IsTimerRunning && _timerStartedUtc.HasValue)
            {
                var elapsed = _utcNow() - _timerStartedUtc.Value;
                if (elapsed < TimeSpan.Zero)
                    elapsed = TimeSpan.Zero;

                var remaining = _remainingDuration - elapsed;
                _remainingDuration = remaining > MinResumeInterval ? remaining : MinResumeInterval;
                StopTimerInternal();
            }
        }
        else if (!IsTimerRunning)
        {
            StartTimerInternal(_remainingDuration);
        }
    }

    private void StartTimerInternal(TimeSpan interval)
    {
        _timerStartedUtc = _utcNow();
        IsTimerRunning = true;
        _startTimer(interval);
    }

    private void StopTimerInternal()
    {
        _timerStartedUtc = null;
        if (IsTimerRunning)
        {
            IsTimerRunning = false;
            _stopTimer();
        }
    }
}
