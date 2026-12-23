using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Views;

public partial class TaskQueueView : UserControl
{
    private TaskQueueViewModel? _boundVm;
    private bool _isPinnedToBottom = true;
    private bool _scrollPending;
    private bool _isProgrammaticScroll;

    public TaskQueueView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private ListBox GetActiveLogListBox()
        => _boundVm?.UseCardLogStyle == false ? PlainLogsListBox : LogCardsListBox;

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is null)
            return null;

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T matched)
                return matched;

            var descendant = FindVisualChild<T>(child);
            if (descendant is not null)
                return descendant;
        }
        return null;
    }

    private ScrollViewer? GetActiveLogScrollViewer()
        => FindVisualChild<ScrollViewer>(GetActiveLogListBox());

    private void SetPinnedToBottom(bool pinned)
    {
        if (_isPinnedToBottom == pinned)
            return;
        _isPinnedToBottom = pinned;
        if (_boundVm is not null)
            _boundVm.IsLogViewPinnedToBottom = pinned;
    }

    private void OnLogPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0)
        {
            // Immediate unpin on upward wheel tick so incoming detailed INFO logs never pull back down
            SetPinnedToBottom(false);
        }
    }

    private void OnLogPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleLogPreviewKey(e.Key))
            e.Handled = true;
    }

    internal bool HandleLogPreviewKey(Key key)
        => HandleLogPreviewKey(key, GetActiveLogScrollViewer(), SetPinnedToBottom);

    internal static bool HandleLogPreviewKey(Key key, ScrollViewer? scrollViewer, Action<bool> setPinnedToBottom)
    {
        if (scrollViewer is null)
            return false;

        switch (key)
        {
            case Key.Up:
                setPinnedToBottom(false);
                scrollViewer.LineUp();
                return true;
            case Key.Down:
                scrollViewer.LineDown();
                return true;
            case Key.PageUp:
                setPinnedToBottom(false);
                scrollViewer.PageUp();
                return true;
            case Key.PageDown:
                scrollViewer.PageDown();
                return true;
            case Key.Home:
                setPinnedToBottom(false);
                scrollViewer.ScrollToTop();
                return true;
            case Key.End:
                setPinnedToBottom(true);
                scrollViewer.ScrollToBottom();
                return true;
            default:
                return false;
        }
    }

    private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isProgrammaticScroll)
            return;

        var activeListBox = GetActiveLogListBox();
        if (sender is ListBox lb && !ReferenceEquals(lb, activeListBox))
            return;

        var sv = e.OriginalSource as ScrollViewer ?? sender as ScrollViewer;
        if (sv is null)
            return;

        var activeSv = FindVisualChild<ScrollViewer>(activeListBox);
        if (activeSv is not null && !ReferenceEquals(sv, activeSv))
            return;

        // If user explicitly scrolled up, unpin even if new logs arrived in the same frame
        if (e.VerticalChange < -0.5 && Math.Abs(e.ExtentHeightChange) < 0.5)
        {
            SetPinnedToBottom(false);
            return;
        }

        // Only update pin state from pure user viewport movement (ExtentHeight changes from appending logs must never re-pin)
        if (Math.Abs(e.ExtentHeightChange) < 0.5 && Math.Abs(e.VerticalChange) > 0.5)
        {
            var atBottom = sv.ScrollableHeight <= 2.0 || (sv.ScrollableHeight - sv.VerticalOffset) <= 20.0;
            SetPinnedToBottom(atBottom);
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm.VisibleLogs.CollectionChanged -= OnLogsCollectionChanged;
        }

        _boundVm = DataContext as TaskQueueViewModel;
        if (_boundVm is not null)
        {
            _boundVm.IsLogViewPinnedToBottom = _isPinnedToBottom;
            _boundVm.PropertyChanged += OnVmPropertyChanged;
            _boundVm.VisibleLogs.CollectionChanged += OnLogsCollectionChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TaskQueueViewModel.MiddleMode) or nameof(TaskQueueViewModel.SelectedTask))
        {
            TransitionHelper.AnimateEntrance(MiddleScrollHost, offsetY: 6);
        }
        else if (e.PropertyName == nameof(TaskQueueViewModel.UseCardLogStyle) && _isPinnedToBottom)
        {
            ScheduleScrollToEnd();
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            if (_boundVm?.VisibleLogs.Count == 0)
                SetPinnedToBottom(true);
            return;
        }

        // Never mutate layout synchronously inside CollectionChanged
        if (e.Action != NotifyCollectionChangedAction.Add || _scrollPending)
            return;

        // Respect user reading scroll position: only auto-scroll if already pinned near bottom
        if (!_isPinnedToBottom)
            return;

        ScheduleScrollToEnd();
    }

    private void ScheduleScrollToEnd()
    {
        if (_scrollPending)
            return;

        _scrollPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _scrollPending = false;
            if (!_isPinnedToBottom)
                return;

            var sv = GetActiveLogScrollViewer();
            if (sv is null)
                return;

            _isProgrammaticScroll = true;
            try
            {
                sv.ScrollToEnd();
            }
            finally
            {
                _isProgrammaticScroll = false;
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnTaskRowClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TaskItemViewModel item && DataContext is TaskQueueViewModel vm)
        {
            vm.SelectTask(item);
        }
    }

    private void OnTaskRowRightClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TaskItemViewModel item && DataContext is TaskQueueViewModel vm)
        {
            if (vm.InvertTaskRightClick && !vm.IsRunning)
            {
                item.IsEnabled = !item.IsEnabled;
                e.Handled = true;
            }
        }
    }

    private void OnPostActionRowClicked(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is TaskQueueViewModel vm)
            vm.SelectPostAction();
    }

    private void OnAddTaskButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
        {
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void OnTaskListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not TaskQueueViewModel vm || vm.IsRunning)
            return;

        if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key != Key.Up && key != Key.Down)
            return;

        var item = (Keyboard.FocusedElement as FrameworkElement)?.DataContext as TaskItemViewModel
                   ?? TaskListBox.SelectedItem as TaskItemViewModel
                   ?? vm.SelectedTask;
        if (item is null)
            return;

        if (key == Key.Up && vm.MoveTaskUpCommand.CanExecute(item))
        {
            vm.MoveTaskUpCommand.Execute(item);
            e.Handled = true;
        }
        else if (key == Key.Down && vm.MoveTaskDownCommand.CanExecute(item))
        {
            vm.MoveTaskDownCommand.Execute(item);
            e.Handled = true;
        }
    }
}
