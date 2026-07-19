using System.ComponentModel;
using System.Windows;
using WolfServers.ControlCenter.Models;
using WolfServers.ControlCenter.Services;

namespace WolfServers.ControlCenter;

public partial class MainWindow : Window
{
    private readonly JsonServerRepository _serverRepository = new();
    private readonly ServerRuntimeManager _runtimeManager = ServerRuntimeManager.Instance;
    private readonly Dictionary<Guid, ServerPanelWindow> _panelWindows = [];
    private IReadOnlyList<ServerProfile> _servers = Array.Empty<ServerProfile>();
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
        _runtimeManager.ActiveCountChanged += RuntimeManager_ActiveCountChanged;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _servers = await _serverRepository.LoadAsync();
            RefreshServerList();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"Die gespeicherten Server konnten nicht geladen werden.\n\n{exception.Message}",
                "Datenfehler",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RefreshServerList()
    {
        ServerCountText.Text = _servers.Count.ToString();
        ActiveServerCountText.Text = _runtimeManager.ActiveCount.ToString();
        ServerList.ItemsSource = _servers;
        EmptyServerState.Visibility = _servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ServerList.Visibility = _servers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DashboardButton_Click(object sender, RoutedEventArgs e) => ShowDashboard();

    private void ServersButton_Click(object sender, RoutedEventArgs e)
    {
        ShowDashboard();
        PageTitle.Text = "Meine Server";
        PageSubtitle.Text = "Alle eingerichteten Minecraft-Server.";
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        ShowInformation(
            "Einstellungen",
            "⚙",
            "Globale Einstellungen für Downloads, Java, Sprache, Darstellung und Updates werden in einer späteren Phase ergänzt.");
    }

    private async void CreateServerButton_Click(object sender, RoutedEventArgs e)
    {
        CreateServerWindow wizard = new() { Owner = this };
        if (wizard.ShowDialog() != true || wizard.CreatedProfile is null)
        {
            return;
        }

        try
        {
            List<ServerProfile> updatedServers = _servers.Append(wizard.CreatedProfile).ToList();
            await _serverRepository.SaveProfileSnapshotAsync(wizard.CreatedProfile);
            await _serverRepository.SaveAsync(updatedServers);
            _servers = updatedServers;
            RefreshServerList();
            await OpenInstallationAsync(wizard.CreatedProfile);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"Das Serverprofil konnte nicht gespeichert werden.\n\n{exception.Message}",
                "Speicherfehler",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async void ServerActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: ServerProfile profile })
        {
            if (profile.SetupStatus == ServerSetupStatus.Ready)
            {
                OpenServerPanel(profile);
            }
            else
            {
                await OpenInstallationAsync(profile);
            }
        }
    }

    private async Task OpenInstallationAsync(ServerProfile profile)
    {
        if (profile.SetupStatus == ServerSetupStatus.Ready)
        {
            OpenServerPanel(profile);
            return;
        }

        InstallationWindow installationWindow = new(profile) { Owner = this };
        installationWindow.ShowDialog();

        await _serverRepository.SaveProfileSnapshotAsync(profile);
        await _serverRepository.SaveAsync(_servers);
        ServerList.Items.Refresh();
        RefreshServerList();
        ShowDashboard();
        if (profile.SetupStatus == ServerSetupStatus.Ready)
        {
            OpenServerPanel(profile);
        }
    }

    private void OpenServerPanel(ServerProfile profile)
    {
        if (_panelWindows.TryGetValue(profile.Id, out ServerPanelWindow? existing))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }
            existing.Activate();
            return;
        }

        ServerPanelWindow panel = new(profile) { Owner = this };
        _panelWindows[profile.Id] = panel;
        panel.Closed += (_, _) => _panelWindows.Remove(profile.Id);
        panel.Show();
    }

    private void RuntimeManager_ActiveCountChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            ActiveServerCountText.Text = _runtimeManager.ActiveCount.ToString();
            ServerList.Items.Refresh();
            try { await _serverRepository.SaveAsync(_servers); } catch { }
        });
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || _runtimeManager.ActiveCount == 0)
        {
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            this,
            $"Es laufen noch {_runtimeManager.ActiveCount} Server.\n\n" +
            "Ja: Alle Server sauber stoppen und WolfServers schließen.\n" +
            "Nein: WolfServers schließen und Server weiterlaufen lassen.\n" +
            "Abbrechen: Zurück zum Control Center.",
            "Laufende Server",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);
        if (result == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }
        if (result == MessageBoxResult.No)
        {
            _allowClose = true;
            return;
        }

        e.Cancel = true;
        IsEnabled = false;
        try
        {
            await _runtimeManager.StopAllAsync();
            _allowClose = true;
            Close();
        }
        catch (Exception exception)
        {
            IsEnabled = true;
            MessageBox.Show(this,
                $"Mindestens ein Server konnte nicht beendet werden.\n\n{exception.Message}",
                "Server stoppen", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e) =>
        _runtimeManager.ActiveCountChanged -= RuntimeManager_ActiveCountChanged;

    private void ShowDashboard()
    {
        PageTitle.Text = "Übersicht";
        PageSubtitle.Text = "Verwalte deine Minecraft-Server an einem Ort.";
        DashboardView.Visibility = Visibility.Visible;
        InformationView.Visibility = Visibility.Collapsed;
    }

    private void ShowInformation(string title, string icon, string text)
    {
        PageTitle.Text = title;
        PageSubtitle.Text = "WolfServers Control Center";
        InformationIcon.Text = icon;
        InformationTitle.Text = title;
        InformationText.Text = text;
        DashboardView.Visibility = Visibility.Collapsed;
        InformationView.Visibility = Visibility.Visible;
    }
}
