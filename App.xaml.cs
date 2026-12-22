using System.Threading;
using System.Windows;

namespace PCMonitorLite;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, name: @"Local\PCMonitorLite", createdNew: out _ownsInstanceMutex);
        if (!_ownsInstanceMutex)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            MessageBox.Show(
                "PC Monitor Lite уже запущен.",
                "PC Monitor Lite",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsInstanceMutex && _instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // The mutex may already have been released by the operating system.
            }
        }

        _instanceMutex?.Dispose();
        _instanceMutex = null;
        _ownsInstanceMutex = false;
        base.OnExit(e);
    }
}
