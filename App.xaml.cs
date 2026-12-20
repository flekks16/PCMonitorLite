using System.Threading;
using System.Windows;

namespace PCMonitorLite;

public partial class App : Application
{
    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, name: @"Local\PCMonitorLite.SingleInstance", createdNew: out bool createdNew);

        if (!createdNew)
        {
            MessageBox.Show(
                "PC Monitor Lite уже запущен. Второй экземпляр не будет открыт.",
                "PC Monitor Lite",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        base.OnExit(e);
    }
}
