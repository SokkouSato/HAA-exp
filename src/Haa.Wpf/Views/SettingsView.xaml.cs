using System.Windows;
using System.Windows.Controls;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _boundVm;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.ScrollToSectionRequested -= OnScrollToSectionRequested;

        _boundVm = DataContext as SettingsViewModel;
        if (_boundVm is not null)
            _boundVm.ScrollToSectionRequested += OnScrollToSectionRequested;
    }

    private void OnScrollToSectionRequested(string sectionKey)
    {
        FrameworkElement? target = sectionKey switch
        {
            "Connection" => SectionConnection,
            "Startup" => SectionStartup,
            "Resource" => SectionResource,
            "Schedule" => SectionSchedule,
            "UiAndLog" => SectionUiAndLog,
            "Update" => SectionUpdate,
            "Feedback" => SectionFeedback,
            "About" => SectionAbout,
            "Profiles" => SectionProfiles,
            "Performance" => SectionPerformance,
            _ => null
        };

        if (target is not null && target.Visibility == Visibility.Visible)
        {
            if (target is Expander exp && !exp.IsExpanded)
                exp.IsExpanded = true;
            TransitionHelper.SmoothBringIntoView(SettingsScrollViewer, target);
        }
    }

    internal static bool ShouldAllowBringIntoView(object? originalSource, object? keyboardFocusedElement)
    {
        if (originalSource is null || keyboardFocusedElement is null)
            return false;

        if (originalSource is ScrollViewer)
            return false;

        return ReferenceEquals(originalSource, keyboardFocusedElement);
    }

    private void OnSettingsContentRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // Allow keyboard-driven focus navigation (Tab / Shift+Tab / Arrow keys) to scroll the focused control
        // into view, while suppressing unexpected focus-recovery jumps (e.g. when clicking "测试连接" / "截图测试"
        // disables the button and triggers a container-level BringIntoView).
        if (!ShouldAllowBringIntoView(e.OriginalSource, System.Windows.Input.Keyboard.FocusedElement))
            e.Handled = true;
    }
}
