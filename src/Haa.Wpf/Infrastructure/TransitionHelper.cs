using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Centralized UI motion controller respecting Settings -> 过渡动画 ("Normal" / "Fast" / "None").
/// </summary>
public static class TransitionHelper
{
    private const int MaxAnimationFrameRate = 60;
    private static readonly CubicEase SharedEaseOut = CreateFrozenEaseOut();
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollOffsetProxy> ActiveScrollProxies = new();

    private static CubicEase CreateFrozenEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    public static string CurrentSpeed { get; private set; } = "Normal";

    public static void SetSpeed(string? speed)
    {
        CurrentSpeed = speed switch
        {
            "Fast" or "快速" => "Fast",
            "None" or "关闭" => "None",
            _ => "Normal"
        };
    }

    public static TimeSpan Duration => CurrentSpeed switch
    {
        "Fast" => TimeSpan.FromMilliseconds(150),
        "None" => TimeSpan.Zero,
        _ => TimeSpan.FromMilliseconds(280)
    };

    public static void AnimateEntrance(UIElement element, double offsetY = 6, double offsetX = 0, bool animateOpacity = true)
    {
        var dur = Duration;
        if (dur <= TimeSpan.Zero)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            {
                existing.BeginAnimation(TranslateTransform.XProperty, null);
                existing.BeginAnimation(TranslateTransform.YProperty, null);
            }
            element.RenderTransform = Transform.Identity;
            return;
        }

        var transform = element.RenderTransform as TranslateTransform;
        if (transform is null || transform.IsFrozen)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }

        if (animateOpacity)
        {
            element.Opacity = 0;
            var opacityAnim = new DoubleAnimation(0, 1, new Duration(dur)) { EasingFunction = SharedEaseOut };
            Timeline.SetDesiredFrameRate(opacityAnim, MaxAnimationFrameRate);
            element.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        }
        else
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        }

        var slideDur = animateOpacity ? dur : TimeSpan.FromMilliseconds(Math.Min(dur.TotalMilliseconds, 140));
        if (Math.Abs(offsetX) > 0.1)
        {
            var animX = new DoubleAnimation(offsetX, 0, new Duration(slideDur)) { EasingFunction = SharedEaseOut };
            Timeline.SetDesiredFrameRate(animX, MaxAnimationFrameRate);
            transform.BeginAnimation(TranslateTransform.XProperty, animX);
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        if (Math.Abs(offsetY) > 0.1)
        {
            var animY = new DoubleAnimation(offsetY, 0, new Duration(slideDur)) { EasingFunction = SharedEaseOut };
            Timeline.SetDesiredFrameRate(animY, MaxAnimationFrameRate);
            transform.BeginAnimation(TranslateTransform.YProperty, animY);
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        }
    }

    public static void SmoothBringIntoView(ScrollViewer? viewer, FrameworkElement? target)
    {
        if (viewer is null || target is null)
            return;

        if (!target.IsLoaded || viewer.ScrollableHeight <= 0)
        {
            viewer.UpdateLayout();
            if (!target.IsLoaded || viewer.ScrollableHeight <= 0)
                return;
        }

        try
        {
            var pt = target.TranslatePoint(new Point(0, 0), viewer);
            var desiredOffset = Math.Clamp(viewer.VerticalOffset + pt.Y - 8, 0, viewer.ScrollableHeight);
            var currentOffset = viewer.VerticalOffset;

            var proxy = ActiveScrollProxies.GetValue(viewer, static v => new ScrollOffsetProxy(v));
            proxy.Cancel();

            if (Math.Abs(desiredOffset - currentOffset) < 1)
                return;

            // Single-pass offset update avoids per-frame Arrange/Render thrashing over large non-virtualized forms.
            proxy.JumpTo(desiredOffset);
        }
        catch
        {
        }
    }

    private sealed class ScrollOffsetProxy(ScrollViewer viewer) : FrameworkElement
    {
        public void Cancel()
        {
        }

        public void JumpTo(double targetOffset) => viewer.ScrollToVerticalOffset(targetOffset);
    }
}
