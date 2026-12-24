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

    private static readonly DependencyProperty LastAutoAppliedNameProperty =
        DependencyProperty.RegisterAttached(
            "LastAutoAppliedName",
            typeof(string),
            typeof(AccessibilityHelper),
            new PropertyMetadata(null));

    private static readonly DependencyProperty IsToolTipSubscribedProperty =
        DependencyProperty.RegisterAttached(
            "IsToolTipSubscribed",
            typeof(bool),
            typeof(AccessibilityHelper),
            new PropertyMetadata(false));

    private static void OnIsDecorativeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            AutomationProperties.SetIsOffscreenBehavior(d, IsOffscreenBehavior.Offscreen);
            AutomationProperties.SetName(d, string.Empty);
            AutomationProperties.SetHelpText(d, string.Empty);
            if (d is UIElement element)
            {
                element.IsHitTestVisible = false;
                element.Focusable = false;
            }
        }
        else
        {
            d.ClearValue(AutomationProperties.IsOffscreenBehaviorProperty);
            d.ClearValue(AutomationProperties.NameProperty);
            d.ClearValue(AutomationProperties.HelpTextProperty);
            if (d is UIElement element)
            {
                element.ClearValue(UIElement.IsHitTestVisibleProperty);
                element.ClearValue(UIElement.FocusableProperty);
            }
        }
    }

    private static void OnAutoNameFromToolTipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        if (e.NewValue is true)
        {
            element.Loaded -= OnElementLoaded;
            element.Loaded += OnElementLoaded;
            element.Unloaded -= OnElementUnloaded;
            element.Unloaded += OnElementUnloaded;
            AttachToolTipDescriptor(element);
            SyncAutomationNameFromToolTip(element);
        }
        else
        {
            element.Loaded -= OnElementLoaded;
            element.Unloaded -= OnElementUnloaded;
            DetachToolTipDescriptor(element);
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && GetAutoNameFromToolTip(element))
        {
            AttachToolTipDescriptor(element);
            SyncAutomationNameFromToolTip(element);
        }
    }

    private static void OnElementUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            DetachToolTipDescriptor(element);
    }

    private static void AttachToolTipDescriptor(FrameworkElement element)
    {
        if ((bool)element.GetValue(IsToolTipSubscribedProperty))
            return;

        var dpd = DependencyPropertyDescriptor.FromProperty(FrameworkElement.ToolTipProperty, typeof(FrameworkElement));
        if (dpd is null)
            return;

        dpd.RemoveValueChanged(element, OnToolTipPropertyChanged);
        dpd.AddValueChanged(element, OnToolTipPropertyChanged);
        element.SetValue(IsToolTipSubscribedProperty, true);
    }

    private static void DetachToolTipDescriptor(FrameworkElement element)
    {
        if (!(bool)element.GetValue(IsToolTipSubscribedProperty))
            return;

        var dpd = DependencyPropertyDescriptor.FromProperty(FrameworkElement.ToolTipProperty, typeof(FrameworkElement));
        dpd?.RemoveValueChanged(element, OnToolTipPropertyChanged);
        element.ClearValue(IsToolTipSubscribedProperty);
    }

    private static void OnToolTipPropertyChanged(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement element)
            SyncAutomationNameFromToolTip(element);
    }

    internal static void SyncAutomationNameFromToolTip(FrameworkElement element)
    {
        var currentName = AutomationProperties.GetName(element);
        var lastAutoName = (string?)element.GetValue(LastAutoAppliedNameProperty);
        var hasCurrentName = !string.IsNullOrWhiteSpace(currentName);
        var matchesLastAuto = lastAutoName is not null &&
                              string.Equals(currentName, lastAutoName, StringComparison.Ordinal);

        if (hasCurrentName && !matchesLastAuto)
            return;

        if (element.ToolTip is string tip && !string.IsNullOrWhiteSpace(tip))
        {
            var trimmed = tip.Trim();
            if (!string.Equals(currentName, trimmed, StringComparison.Ordinal))
                AutomationProperties.SetName(element, trimmed);
            element.SetValue(LastAutoAppliedNameProperty, trimmed);
        }
        else if (matchesLastAuto || lastAutoName is not null)
        {
            if (matchesLastAuto)
                element.ClearValue(AutomationProperties.NameProperty);
            element.ClearValue(LastAutoAppliedNameProperty);
        }
    }

    private static void OnLabeledByElementChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is UIElement label)
            AutomationProperties.SetLabeledBy(d, label);
        else
            d.ClearValue(AutomationProperties.LabeledByProperty);
    }

    public static readonly DependencyProperty DeleteHighlightedItemCommandProperty =
        DependencyProperty.RegisterAttached(
            "DeleteHighlightedItemCommand",
            typeof(System.Windows.Input.ICommand),
            typeof(AccessibilityHelper),
            new PropertyMetadata(null, OnDeleteHighlightedItemCommandChanged));

    public static System.Windows.Input.ICommand? GetDeleteHighlightedItemCommand(DependencyObject obj)
        => (System.Windows.Input.ICommand?)obj.GetValue(DeleteHighlightedItemCommandProperty);

    public static void SetDeleteHighlightedItemCommand(DependencyObject obj, System.Windows.Input.ICommand? value)
        => obj.SetValue(DeleteHighlightedItemCommandProperty, value);

    private static void OnDeleteHighlightedItemCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox comboBox)
            return;

        comboBox.PreviewKeyDown -= OnComboBoxPreviewKeyDown;
        if (e.NewValue is System.Windows.Input.ICommand)
            comboBox.PreviewKeyDown += OnComboBoxPreviewKeyDown;
    }

    private static void OnComboBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not ComboBox comboBox)
            return;

        var command = GetDeleteHighlightedItemCommand(comboBox);
        if (command is null)
            return;

        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        var isComboBoxItemFocused = IsComboBoxItemFocused(e.OriginalSource as DependencyObject);
        if (!ShouldDeleteHighlightedComboBoxItem(
                comboBox.IsDropDownOpen,
                key,
                System.Windows.Input.Keyboard.Modifiers,
                isComboBoxItemFocused))
        {
            return;
        }

        object? highlightedItem = null;
        for (int i = 0; i < comboBox.Items.Count; i++)
        {
            if (comboBox.ItemContainerGenerator.ContainerFromIndex(i) is ComboBoxItem { IsHighlighted: true })
            {
                highlightedItem = comboBox.Items[i];
                break;
            }
        }

        var target = ResolveHighlightedComboBoxItem(highlightedItem, comboBox.SelectedItem);
        if (target is not null && command.CanExecute(target))
        {
            command.Execute(target);
            e.Handled = true;
        }
    }

    private static bool IsComboBoxItemFocused(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ComboBoxItem)
                return true;
            if (current is System.Windows.Controls.Primitives.TextBoxBase)
                return false;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current)
                      ?? LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    internal static bool ShouldDeleteHighlightedComboBoxItem(
        bool isDropDownOpen,
        System.Windows.Input.Key key,
        System.Windows.Input.ModifierKeys modifiers,
        bool isComboBoxItemFocused)
    {
        if (!isDropDownOpen || key != System.Windows.Input.Key.Delete)
            return false;

        if ((modifiers & System.Windows.Input.ModifierKeys.Shift) != 0)
            return true;

        return modifiers == System.Windows.Input.ModifierKeys.None && isComboBoxItemFocused;
    }

    internal static object? ResolveHighlightedComboBoxItem(object? highlightedItem, object? selectedItem)
        => highlightedItem ?? selectedItem;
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
