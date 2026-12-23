using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Shared WPF accessibility attached properties for automatic string ToolTip -> AutomationProperties.Name fallback
/// and reusable LabeledBy wiring.
/// </summary>
public static class AccessibilityHelper
{
    public static readonly DependencyProperty AutoNameFromToolTipProperty =
        DependencyProperty.RegisterAttached(
            "AutoNameFromToolTip",
            typeof(bool),
            typeof(AccessibilityHelper),
            new PropertyMetadata(false, OnAutoNameFromToolTipChanged));

    public static bool GetAutoNameFromToolTip(DependencyObject obj)
        => (bool)obj.GetValue(AutoNameFromToolTipProperty);

    public static void SetAutoNameFromToolTip(DependencyObject obj, bool value)
        => obj.SetValue(AutoNameFromToolTipProperty, value);

    public static readonly DependencyProperty LabeledByElementProperty =
        DependencyProperty.RegisterAttached(
            "LabeledByElement",
            typeof(UIElement),
            typeof(AccessibilityHelper),
            new PropertyMetadata(null, OnLabeledByElementChanged));

    public static UIElement? GetLabeledByElement(DependencyObject obj)
        => (UIElement?)obj.GetValue(LabeledByElementProperty);

    public static void SetLabeledByElement(DependencyObject obj, UIElement? value)
        => obj.SetValue(LabeledByElementProperty, value);

    public static readonly DependencyProperty IsDecorativeProperty =
        DependencyProperty.RegisterAttached(
            "IsDecorative",
            typeof(bool),
            typeof(AccessibilityHelper),
            new PropertyMetadata(false, OnIsDecorativeChanged));

    public static bool GetIsDecorative(DependencyObject obj)
        => (bool)obj.GetValue(IsDecorativeProperty);

    public static void SetIsDecorative(DependencyObject obj, bool value)
        => obj.SetValue(IsDecorativeProperty, value);

    public static readonly DependencyProperty LandmarkRoleProperty =
        DependencyProperty.RegisterAttached(
            "LandmarkRole",
            typeof(string),
            typeof(AccessibilityHelper),
            new PropertyMetadata(string.Empty));

    public static string GetLandmarkRole(DependencyObject obj)
        => (string)obj.GetValue(LandmarkRoleProperty);

    public static void SetLandmarkRole(DependencyObject obj, string value)
        => obj.SetValue(LandmarkRoleProperty, value);

    private static void OnIsDecorativeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            AutomationProperties.SetName(d, string.Empty);
            if (d is UIElement element)
                element.IsHitTestVisible = false;
        }
    }

    private static void OnAutoNameFromToolTipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        var dpd = DependencyPropertyDescriptor.FromProperty(FrameworkElement.ToolTipProperty, typeof(FrameworkElement));
        if (e.NewValue is true)
        {
            SyncAutomationNameFromToolTip(element);
            element.Loaded -= OnElementLoaded;
            element.Loaded += OnElementLoaded;
            dpd?.AddValueChanged(element, OnToolTipPropertyChanged);
        }
        else
        {
            element.Loaded -= OnElementLoaded;
            dpd?.RemoveValueChanged(element, OnToolTipPropertyChanged);
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            SyncAutomationNameFromToolTip(element);
    }

    private static void OnToolTipPropertyChanged(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement element)
            SyncAutomationNameFromToolTip(element);
    }

    internal static void SyncAutomationNameFromToolTip(FrameworkElement element)
    {
        if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(element)))
            return;

        if (element.ToolTip is string tip && !string.IsNullOrWhiteSpace(tip))
        {
            AutomationProperties.SetName(element, tip.Trim());
        }
    }

    private static void OnLabeledByElementChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is UIElement label)
            AutomationProperties.SetLabeledBy(d, label);
        else
            d.ClearValue(AutomationProperties.LabeledByProperty);
    }
}

/// <summary>
/// Lightweight peer-backed ContentControl for UI Automation Landmark regions (e.g. Main)
/// with zero visual chrome or layout impact.
/// </summary>
public sealed class LandmarkHost : ContentControl
{
    public LandmarkHost()
    {
        Focusable = false;
        IsTabStop = false;
    }

    protected override AutomationPeer OnCreateAutomationPeer()
        => new LandmarkHostAutomationPeer(this);

    private sealed class LandmarkHostAutomationPeer(LandmarkHost owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore()
            => AutomationControlType.Pane;

        protected override string GetLocalizedControlTypeCore()
        {
            var role = AccessibilityHelper.GetLandmarkRole(owner);
            return role switch
            {
                "Main" => "主内容区域",
                "Navigation" => "导航区域",
                "Search" => "搜索区域",
                _ => base.GetLocalizedControlTypeCore()
            };
        }

        protected override string GetClassNameCore()
            => nameof(LandmarkHost);
    }
}
