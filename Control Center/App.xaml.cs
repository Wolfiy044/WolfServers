using System.IO;
using System.Windows;
using WolfServers.ControlCenter.Services;

namespace WolfServers.ControlCenter;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            AppPaths.EnsureDirectories();
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            base.OnStartup(e);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"WolfServers konnte nicht gestartet werden.\n\n{exception.Message}",
                "Startfehler",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(
        object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            AppPaths.EnsureDirectories();
            File.AppendAllText(
                AppPaths.ApplicationLogFile,
                $"[{DateTimeOffset.Now:O}] {e.Exception}\n\n");
        }
        catch
        {
            // Logging must never hide the original error dialog.
        }

        MessageBox.Show(
            "Ein unerwarteter Fehler ist aufgetreten. Details wurden im Logs-Ordner gespeichert.",
            "WolfServers-Fehler",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
