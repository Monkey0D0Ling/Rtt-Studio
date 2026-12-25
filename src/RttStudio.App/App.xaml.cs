using System.Windows;
using System.Windows.Threading;
using RttStudio.App.ViewModels;

namespace RttStudio.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var viewModel = new MainViewModel();
        var window = new MainWindow(viewModel);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // A malformed device reply must never terminate the UI without explanation.
        MessageBox.Show(MainWindow, "RTT Studio 遇到未处理的界面错误：\n\n" + e.Exception.Message +
                                    "\n\n会话仍会尽量保持运行；如问题持续，请断开连接后重试。",
            "RTT Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
        System.Diagnostics.Debug.WriteLine(e.Exception);
        e.Handled = true;
    }
}
