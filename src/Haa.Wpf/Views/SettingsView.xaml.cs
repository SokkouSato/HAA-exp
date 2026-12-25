using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _boundVm;
    private string? _pendingScrollSectionKey;
    private DispatcherOperation? _pendingScrollOp;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.ScrollToSectionRequested -= OnScrollToSectionRequested;

        _pendingScrollSectionKey = null;
        _pendingScrollOp?.Abort();
        _pendingScrollOp = null;
        _boundVm = DataContext as SettingsViewModel;
        if (_boundVm is not null)
            _boundVm.ScrollToSectionRequested += OnScrollToSectionRequested;
    }

    private FrameworkElement? ResolveSectionElement(string? sectionKey) => sectionKey switch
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

    private void OnScrollToSectionRequested(string sectionKey)
    {
        var target = ResolveSectionElement(sectionKey);
        if (target is null || target.Visibility != Visibility.Visible)
            return;

        _pendingScrollSectionKey = sectionKey;
        if (target is Expander exp && !exp.IsExpanded)
        {
            exp.IsExpanded = true;
            _pendingScrollOp?.Abort();
            _pendingScrollOp = Dispatcher.BeginInvoke(ExecutePendingScroll, DispatcherPriority.Loaded);
            return;
        }

        if (_pendingScrollOp is null || _pendingScrollOp.Status != DispatcherOperationStatus.Pending)
            _pendingScrollOp = Dispatcher.BeginInvoke(ExecutePendingScroll, DispatcherPriority.Loaded);
    }

    private void ExecutePendingScroll()
    {
        _pendingScrollOp = null;
        var resolved = ResolveSectionElement(_pendingScrollSectionKey);
        if (resolved is not null && resolved.Visibility == Visibility.Visible)
            TransitionHelper.SmoothBringIntoView(SettingsScrollViewer, resolved);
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
