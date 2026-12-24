using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Views.Tools;

internal enum HeartpickFocusTargetKind
{
    HomeResumeDraft,
    HomeQuickTestMode,
    SelectPoolQuickPrimary,
    SelectPoolCustomSearch,
    QuestionFirstCandidate,
    QuestionFallbackAction,
    BoardStandingsList,
    BoardRefineAction,
    BoardBackToHomeAction
}

public partial class HeartpickToolView : UserControl
{
    private HeartpickToolViewModel? _subscribedViewModel;
    private bool _focusRestorePending;

    public HeartpickToolView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as HeartpickToolViewModel);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _focusRestorePending = false;
        DetachViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();
        if (IsLoaded)
            AttachViewModel(e.NewValue as HeartpickToolViewModel);
    }

    private void AttachViewModel(HeartpickToolViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribedViewModel, viewModel))
            return;

        DetachViewModel();
        if (viewModel is null)
            return;

        _subscribedViewModel = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.CurrentQuestionCards.CollectionChanged += OnCurrentQuestionCardsChanged;
    }

    private void DetachViewModel()
    {
        if (_subscribedViewModel is null)
            return;

        _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedViewModel.CurrentQuestionCards.CollectionChanged -= OnCurrentQuestionCardsChanged;
        _subscribedViewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HeartpickToolViewModel.CurrentStage)
            or nameof(HeartpickToolViewModel.PoolSetupMode))
        {
            ScheduleFocusRestore();
        }
    }

    private void OnCurrentQuestionCardsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedViewModel?.CurrentStage == HeartpickStage.Question)
            ScheduleFocusRestore();
    }

    private void ScheduleFocusRestore()
    {
        if (_focusRestorePending || !IsLoaded || !IsVisible)
            return;

        _focusRestorePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RestoreFocusForCurrentStage);
    }

    private void RestoreFocusForCurrentStage()
    {
        _focusRestorePending = false;

        var viewModel = _subscribedViewModel;
        if (viewModel is null || !CanRestoreFocusNow())
            return;

        var targetKind = ResolveStageFocusTarget(
            viewModel.CurrentStage,
            viewModel.PoolSetupMode,
            viewModel.HasDraft,
            viewModel.CurrentQuestionCards.Count,
            viewModel.BoardRows.Count,
            BoardRefineButton.IsEnabled);

        var target = ResolveTargetElement(targetKind);
        if (target is null)
            return;

        target.Focus();
        Keyboard.Focus(target);
    }

    private bool CanRestoreFocusNow()
    {
        var hostWindow = Window.GetWindow(this);
        var hostWindowActive = hostWindow is null || hostWindow.IsActive;
        var focusedElement = Keyboard.FocusedElement;
        var focusIsNullOrHostWindow = focusedElement is null || ReferenceEquals(focusedElement, hostWindow);
        var focusInsideThisView = focusedElement is DependencyObject dep && IsVisualDescendantOf(dep, this);

        return ShouldRestoreFocus(IsLoaded, IsVisible, hostWindowActive, focusIsNullOrHostWindow, focusInsideThisView);
    }

    internal static bool ShouldRestoreFocus(
        bool isLoaded,
        bool isVisible,
        bool isHostWindowActive,
        bool isFocusNullOrHostWindow,
        bool isFocusInsideView)
    {
        if (!isLoaded || !isVisible || !isHostWindowActive)
            return false;

        return isFocusNullOrHostWindow || isFocusInsideView;
    }

    internal static HeartpickFocusTargetKind ResolveStageFocusTarget(
        HeartpickStage stage,
        HeartpickPoolSetupMode poolSetupMode,
        bool hasDraft,
        int questionCardCount,
        int boardRowCount,
        bool canRefineBoard)
    {
        return stage switch
        {
            HeartpickStage.Home => hasDraft
                ? HeartpickFocusTargetKind.HomeResumeDraft
                : HeartpickFocusTargetKind.HomeQuickTestMode,
            HeartpickStage.SelectPool => poolSetupMode == HeartpickPoolSetupMode.Quick
                ? HeartpickFocusTargetKind.SelectPoolQuickPrimary
                : HeartpickFocusTargetKind.SelectPoolCustomSearch,
            HeartpickStage.Question => questionCardCount > 0
                ? HeartpickFocusTargetKind.QuestionFirstCandidate
                : HeartpickFocusTargetKind.QuestionFallbackAction,
            HeartpickStage.Board => boardRowCount > 0
                ? HeartpickFocusTargetKind.BoardStandingsList
                : (canRefineBoard
                    ? HeartpickFocusTargetKind.BoardRefineAction
                    : HeartpickFocusTargetKind.BoardBackToHomeAction),
            _ => HeartpickFocusTargetKind.HomeQuickTestMode
        };
    }

    private IInputElement? ResolveTargetElement(HeartpickFocusTargetKind targetKind)
    {
        return targetKind switch
        {
            HeartpickFocusTargetKind.HomeResumeDraft =>
                PickFocusable(ResumeDraftButton, QuickTestModeButton),
            HeartpickFocusTargetKind.HomeQuickTestMode =>
                PickFocusable(QuickTestModeButton),
            HeartpickFocusTargetKind.SelectPoolQuickPrimary =>
                PickFocusable(QuickStar5Toggle, StartQuickTestButton),
            HeartpickFocusTargetKind.SelectPoolCustomSearch =>
                PickFocusable(CustomSearchTextBox),
            HeartpickFocusTargetKind.QuestionFirstCandidate =>
                TryResolveFirstCandidateButton() ?? PickFocusable(SaveAndReturnHomeButton),
            HeartpickFocusTargetKind.QuestionFallbackAction =>
                PickFocusable(SaveAndReturnHomeButton),
            HeartpickFocusTargetKind.BoardStandingsList =>
                TryResolveFirstStandingsRow() ?? PickFocusable(StandingsListBox, BoardRefineButton, BoardBackToHomeButton),
            HeartpickFocusTargetKind.BoardRefineAction =>
                PickFocusable(BoardRefineButton, BoardBackToHomeButton),
            HeartpickFocusTargetKind.BoardBackToHomeAction =>
                PickFocusable(BoardBackToHomeButton),
            _ => null
        };
    }

    private Button? TryResolveFirstCandidateButton()
    {
        if (QuestionCardsItemsControl.Items.Count == 0)
            return null;

        if (QuestionCardsItemsControl.ItemContainerGenerator.ContainerFromIndex(0) is not FrameworkElement container)
        {
            QuestionCardsItemsControl.ApplyTemplate();
            QuestionCardsItemsControl.UpdateLayout();
            container = QuestionCardsItemsControl.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement ?? null!;
            if (container is null)
                return null;
        }

        if (container is Button directButton && IsElementFocusable(directButton))
            return directButton;

        var candidateButton = FindVisualChild<Button>(container, IsElementFocusable);
        return candidateButton;
    }

    private IInputElement? TryResolveFirstStandingsRow()
    {
        if (StandingsListBox.Items.Count == 0)
            return null;

        if (StandingsListBox.ItemContainerGenerator.ContainerFromIndex(0) is not ListBoxItem rowItem)
        {
            StandingsListBox.ApplyTemplate();
            StandingsListBox.UpdateLayout();
            rowItem = StandingsListBox.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem ?? null!;
        }

        return rowItem is not null && IsElementFocusable(rowItem) ? rowItem : null;
    }

    private static IInputElement? PickFocusable(params UIElement?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate is not null && IsElementFocusable(candidate))
                return candidate;
        }
        return null;
    }

    private static bool IsElementFocusable(UIElement element)
        => element.IsVisible && element.IsEnabled && element.Focusable;

    private static bool IsVisualDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        var current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
            current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private static T? FindVisualChild<T>(DependencyObject parent, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match && (predicate is null || predicate(match)))
                return match;
            var nested = FindVisualChild(child, predicate);
            if (nested is not null)
                return nested;
        }
        return null;
    }
}
