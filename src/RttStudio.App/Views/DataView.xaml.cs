using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RttStudio.App.ViewModels;

namespace RttStudio.App.Views;

public partial class DataView : UserControl
{
    private ChannelViewModel? _vm;
    private bool _scrollQueued;

    public DataView()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach(DataContext as ChannelViewModel);
        Unloaded += (_, _) => Attach(null);
        DataContextChanged += (_, e) => Attach(e.NewValue as ChannelViewModel);
        MessagesList.PreviewMouseWheel += (_, _) =>
        {
            // Reading history should not fight the incoming stream. Scrolling up pauses following
            // and flips the visible toggle to "closed"; the user can re-enable it with one click.
            if (_vm == null || !_vm.DataAutoScroll) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var scroll = FindDescendant<ScrollViewer>(MessagesList);
                if (scroll != null && scroll.ScrollableHeight > 1 && scroll.VerticalOffset < scroll.ScrollableHeight - 1)
                    _vm.DataAutoScroll = false;
            }));
        };
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void Attach(ChannelViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm != null)
        {
            _vm.Messages.CollectionChanged -= OnMessagesChanged;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        _vm = vm;
        if (_vm != null)
        {
            _vm.Messages.CollectionChanged += OnMessagesChanged;
            _vm.PropertyChanged += OnVmPropertyChanged;
            if (_vm.DataAutoScroll) QueueScrollToEnd();
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChannelViewModel.IsActivePage) && _vm?.IsActivePage == true && _vm.IsDataView)
            QueueScrollToEnd();
        else if (e.PropertyName == nameof(ChannelViewModel.DataAutoScroll) && _vm?.DataAutoScroll == true)
            QueueScrollToEnd();
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_vm == null || !_vm.DataAutoScroll) return;
        QueueScrollToEnd();
    }

    private void QueueScrollToEnd()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollQueued = false;
            var vm = _vm;
            if (vm == null || !vm.DataAutoScroll || !vm.IsDataView) return;
            var last = vm.MessagesView.Cast<object>().LastOrDefault();
            if (last != null) MessagesList.ScrollIntoView(last);
        }));
    }

    private void DraftBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Enter sends; Shift+Enter falls through to TextBox.AcceptsReturn (newline).
        if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
        if (_vm == null) return;
        e.Handled = true;
        if (_vm.SendDraftCommand.CanExecute(null)) _vm.SendDraftCommand.Execute(null);
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm != null)
        {
            _vm.ClearSearchCommand.Execute(null);
            e.Handled = true;
        }
    }
}
