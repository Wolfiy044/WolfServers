using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using WolfServers.ControlCenter.Models;
using WolfServers.ControlCenter.Services;

namespace WolfServers.ControlCenter;

public partial class InstallationWindow : Window
{
    private readonly ServerProfile _profile;
    private readonly ServerInstallerService _installer = new();
    private readonly JsonServerRepository _repository = new();
    private CancellationTokenSource? _cancellation;
    private bool _isRunning;
    private bool _allowClose;

    public InstallationWindow(ServerProfile profile)
    {
        _profile = profile;
        InitializeComponent();
        ServerTitleText.Text = profile.Name;
        ServerVersionText.Text = $"{profile.Platform} · Minecraft {profile.MinecraftVersion} · {profile.LoaderVersion}";
        Loaded += InstallationWindow_Loaded;
        Closing += InstallationWindow_Closing;
    }

    private async void InstallationWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= InstallationWindow_Loaded;
        await RunInstallationAsync();
    }

    private async Task RunInstallationAsync()
    {
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        _isRunning = true;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        RetryButton.Visibility = Visibility.Collapsed;
        FinishButton.Visibility = Visibility.Collapsed;
        InstallLogTextBox.Clear();
        FooterHintText.Text = "Das Fenster während der Installation geöffnet lassen.";
        _profile.SetupStatus = ServerSetupStatus.Installing;
        await _repository.SaveProfileSnapshotAsync(_profile);

        Progress<InstallationProgress> progress = new(UpdateProgress);
        try
        {
            // Keep the complete installation pipeline off the WPF dispatcher.
            // Forge and other installers can emit thousands of lines and perform
            // synchronous archive work; either would otherwise freeze the window.
            await Task.Run(
                () => _installer.InstallAsync(_profile, progress, _cancellation.Token),
                _cancellation.Token);
            await _repository.SaveProfileSnapshotAsync(_profile);
            StatusText.Text = "Installation erfolgreich abgeschlossen";
            DetailText.Text = "Java, Serverdateien, Konfiguration und Starttest sind bereit.";
            InstallProgressBar.IsIndeterminate = false;
            InstallProgressBar.Value = 100;
            PercentageText.Text = "100%";
            FooterHintText.Text = "Der Server kann jetzt über das Control Center gestartet werden.";
            CancelButton.Visibility = Visibility.Collapsed;
            FinishButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            await _repository.SaveProfileSnapshotAsync(_profile);
            StatusText.Text = "Installation abgebrochen";
            DetailText.Text = "Es wurden keine vorhandenen Serverdateien überschrieben.";
            FooterHintText.Text = "Du kannst die Installation erneut starten.";
            InstallProgressBar.IsIndeterminate = false;
            CancelButton.Visibility = Visibility.Collapsed;
            RetryButton.Visibility = Visibility.Visible;
            FinishButton.Content = "Schließen";
            FinishButton.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            await _repository.SaveProfileSnapshotAsync(_profile);
            AppendLog($"FEHLER: {exception.Message}");
            StatusText.Text = "Installation fehlgeschlagen";
            DetailText.Text = exception.Message;
            FooterHintText.Text = "Details stehen im Protokoll und im WolfServers-Logs-Ordner.";
            InstallProgressBar.IsIndeterminate = false;
            CancelButton.Visibility = Visibility.Collapsed;
            RetryButton.Visibility = Visibility.Visible;
            FinishButton.Content = "Schließen";
            FinishButton.Visibility = Visibility.Visible;
        }
        finally
        {
            _isRunning = false;
        }
    }

    private void UpdateProgress(InstallationProgress progress)
    {
        StatusText.Text = progress.Message;
        DetailText.Text = progress.Detail ?? string.Empty;
        InstallProgressBar.IsIndeterminate = progress.IsIndeterminate;
        if (!progress.IsIndeterminate)
        {
            InstallProgressBar.Value = Math.Clamp(progress.Percentage, 0, 100);
        }

        PercentageText.Text = $"{progress.Percentage:0}%";
        if (!string.IsNullOrWhiteSpace(progress.Detail))
        {
            AppendLog(progress.Detail);
        }

        Brush active = (Brush)FindResource("AccentBrush");
        switch (progress.Stage)
        {
            case InstallationStage.ResolvingJava:
            case InstallationStage.DownloadingJava:
            case InstallationStage.InstallingJava:
                JavaStage.Background = active;
                break;
            case InstallationStage.DownloadingServer:
                JavaStage.Background = active;
                DownloadStage.Background = active;
                break;
            case InstallationStage.InstallingServer:
            case InstallationStage.GeneratingConfiguration:
                JavaStage.Background = active;
                DownloadStage.Background = active;
                SetupStage.Background = active;
                break;
            case InstallationStage.Verifying:
                JavaStage.Background = active;
                DownloadStage.Background = active;
                SetupStage.Background = active;
                VerifyStage.Background = active;
                break;
            case InstallationStage.Finalizing:
            case InstallationStage.Completed:
                JavaStage.Background = active;
                DownloadStage.Background = active;
                SetupStage.Background = active;
                VerifyStage.Background = active;
                FinishStage.Background = active;
                break;
        }
    }

    private void AppendLog(string line)
    {
        InstallLogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        if (InstallLogTextBox.Text.Length > 120_000)
        {
            InstallLogTextBox.Text =
                "[WolfServers] Ältere UI-Logzeilen wurden ausgeblendet. Das vollständige Protokoll liegt im Logs-Ordner.\r\n" +
                InstallLogTextBox.Text[^80_000..];
        }
        InstallLogTextBox.ScrollToEnd();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "Installation wird abgebrochen …";
        _cancellation?.Cancel();
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        await RunInstallationAsync();
    }

    private void FinishButton_Click(object sender, RoutedEventArgs e)
    {
        _allowClose = true;
        DialogResult = _profile.SetupStatus == ServerSetupStatus.Ready;
    }

    private void InstallationWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isRunning || _allowClose)
        {
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            "Die Installation läuft noch. Wirklich abbrechen?",
            "Installation abbrechen",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _cancellation?.Cancel();
        e.Cancel = true;
    }
}
