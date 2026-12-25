using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RttStudio.App.ViewModels;

namespace RttStudio.App.Views;

public partial class TerminalView : UserControl
{
    private ChannelViewModel? _vm;
    private bool _scrollQueued;

    public TerminalView()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach(DataContext as ChannelViewModel);
        Unloaded += (_, _) => Attach(null);
        DataContextChanged += (_, e) => Attach(e.NewValue as ChannelViewModel);
        TerminalBox.PreviewMouseWheel += (_, _) =>
        {
            // If the user scrolls away while following, pause following until they return to the bottom.
            if (_vm != null && _vm.TerminalAutoScroll)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    var scroll = FindDescendant<ScrollViewer>(TerminalBox);
                    if (scroll != null && scroll.VerticalOffset > 0 && scroll.VerticalOffset < scroll.ScrollableHeight - 1)
                        _vm.TerminalAutoScroll = false;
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
        if (_vm != null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = vm;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            if (_vm.TerminalAutoScroll) QueueScrollToEnd();
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null) return;
        if (e.PropertyName == nameof(ChannelViewModel.TerminalText) && _vm.TerminalAutoScroll) QueueScrollToEnd();
        else if (e.PropertyName == nameof(ChannelViewModel.TerminalAutoScroll) && _vm.TerminalAutoScroll) QueueScrollToEnd();
        else if (e.PropertyName == nameof(ChannelViewModel.IsActivePage) && _vm.IsActivePage && _vm.IsTerminalView && _vm.TerminalAutoScroll) QueueScrollToEnd();
    }

    private void QueueScrollToEnd()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollQueued = false;
            if (_vm == null || !_vm.TerminalAutoScroll || !_vm.IsTerminalView) return;
            TerminalBox.ScrollToEnd();
        }));
    }
}
