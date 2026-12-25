using System.ComponentModel;
using System.Windows;
using RttStudio.App.ViewModels;

namespace RttStudio.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        StateChanged += OnWindowStateChanged;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        try { _vm.PersistSettings(); }
        catch { /* saving preferences must never block closing the app */ }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        StateChanged -= OnWindowStateChanged;
        Closing -= OnClosing;
        Closed -= OnClosed;
        _vm.Dispose();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
