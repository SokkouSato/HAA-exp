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
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollOffsetProxy> ActiveScrollProxies = new();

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

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (animateOpacity)
        {
            element.Opacity = 0;
            var opacityAnim = new DoubleAnimation(0, 1, new Duration(dur)) { EasingFunction = ease };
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
            transform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(offsetX, 0, new Duration(slideDur)) { EasingFunction = ease });
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        if (Math.Abs(offsetY) > 0.1)
        {
            transform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(offsetY, 0, new Duration(slideDur)) { EasingFunction = ease });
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

            if (ActiveScrollProxies.TryGetValue(viewer, out var previousProxy))
                previousProxy.Cancel();

            if (Math.Abs(desiredOffset - currentOffset) < 1)
                return;

            if (Duration <= TimeSpan.Zero)
            {
                viewer.ScrollToVerticalOffset(desiredOffset);
                return;
            }

            var scrollDur = TimeSpan.FromMilliseconds(
                Math.Clamp(Duration.TotalMilliseconds * 0.55, 60, 140));
            var proxy = previousProxy ?? new ScrollOffsetProxy(viewer);
            if (previousProxy is null)
                ActiveScrollProxies.Add(viewer, proxy);

            proxy.AnimateTo(currentOffset, desiredOffset, scrollDur);
        }
        catch
        {
        }
    }

    private sealed class ScrollOffsetProxy(ScrollViewer viewer) : FrameworkElement
    {
        private int _generation;

        public static readonly DependencyProperty OffsetProperty = DependencyProperty.Register(
            nameof(Offset),
            typeof(double),
            typeof(ScrollOffsetProxy),
            new PropertyMetadata(0.0, (d, e) => ((ScrollOffsetProxy)d).OnOffsetChanged((double)e.NewValue)));

        public double Offset
        {
            get => (double)GetValue(OffsetProperty);
            set => SetValue(OffsetProperty, value);
        }

        public void Cancel()
        {
            _generation++;
            BeginAnimation(OffsetProperty, null);
        }

        public void AnimateTo(double from, double to, TimeSpan duration)
        {
            var gen = ++_generation;
            var anim = new DoubleAnimation(from, to, new Duration(duration))
            {
                EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
            };
            anim.Completed += (_, _) =>
            {
                if (_generation == gen)
                    viewer.ScrollToVerticalOffset(to);
            };
            BeginAnimation(OffsetProperty, anim);
        }

        private void OnOffsetChanged(double val) => viewer.ScrollToVerticalOffset(val);
    }
}
