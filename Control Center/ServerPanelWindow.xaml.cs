using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WolfServers.ControlCenter.Models;
using WolfServers.ControlCenter.Services;

namespace WolfServers.ControlCenter;

public partial class ServerPanelWindow : Window
{
    private const string CurseForgeCredentialTarget = "WolfServers/CurseForgeApiKey";
    private readonly ServerProfile _profile;
    private readonly ManagedServerRuntime _runtime;
    private readonly JsonServerRepository _repository = new();
    private readonly ServerConfigurationService _configurationService = new();
    private readonly MarketplaceService _marketplaceService = new();
    private readonly ServerContentManager _contentManager = new();
    private readonly WindowsCredentialService _credentialService = new();
    private readonly ConcurrentQueue<ServerConsoleLine> _pendingLines = new();
    private readonly DispatcherTimer _consoleTimer;
    private bool _operationRunning;
    private ServerConfigurationFile? _selectedConfiguration;
    private bool _loadingConfigurationText;
    private bool _configurationDirty;
    private IReadOnlyList<ContentCapability> _contentCapabilities = [];
    private MarketplaceProject? _selectedMarketplaceProject;
    private CancellationTokenSource? _marketplaceCancellation;
    private int _marketplaceSelectionVersion;
    private bool _contentOperationRunning;

    private static readonly Regex PlayerNamePattern = new(
        "^[A-Za-z0-9_]{1,16}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public ServerPanelWindow(ServerProfile profile)
    {
        _profile = profile;
        _runtime = ServerRuntimeManager.Instance.GetOrCreate(profile);
        InitializeComponent();

        Title = $"{profile.Name} – WolfServers";
        ServerNameText.Text = profile.Name;
        ServerDetailsText.Text = $"{profile.Platform} · Minecraft {profile.MinecraftVersion} · Port {profile.Port}";
        MemoryLimitText.Text = $"Maximal {FormatBytes(profile.MaximumMemoryMb * 1024L * 1024L)} konfiguriert";
        DirectoryText.Text = profile.DirectoryPath;
        LaunchTargetText.Text = profile.LaunchTarget ?? "Nicht festgelegt";
        JavaText.Text = profile.Platform == ServerPlatform.Cuberite
            ? "Nicht erforderlich (native Anwendung)"
            : profile.JavaExecutablePath ?? "Nicht festgelegt";
        LastErrorText.Text = string.IsNullOrWhiteSpace(profile.LastInstallationError)
            ? "Kein Installationsfehler gespeichert."
            : profile.LastInstallationError;

        _consoleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100),
            DispatcherPriority.Background, FlushConsoleQueue, Dispatcher);
        Loaded += ServerPanelWindow_Loaded;
        Closing += ServerPanelWindow_Closing;
        Closed += ServerPanelWindow_Closed;
    }

    private void ServerPanelWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_configurationDirty) return;
        e.Cancel = MessageBox.Show(this,
            "Im Konfigurationseditor gibt es ungespeicherte Änderungen. Trotzdem schließen?",
            "Ungespeicherte Änderungen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes;
    }

    private async void ServerPanelWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _runtime.OutputReceived += Runtime_OutputReceived;
        _runtime.StateChanged += Runtime_StateChanged;
        _runtime.MetricsUpdated += Runtime_MetricsUpdated;
        foreach (ServerConsoleLine line in _runtime.GetHistory())
        {
            _pendingLines.Enqueue(line);
        }
        _consoleTimer.Start();
        ApplyRuntimeState(_runtime.State, null);
        RuntimeLogText.Text = _runtime.CurrentLogPath ?? "Noch kein Laufzeitprotokoll";
        LoadLogFiles();
        await LoadPropertiesFormAsync();
        LoadConfigurationFiles();
        RefreshAdministration();
        await InitializeContentManagerAsync();
    }

    private void ServerPanelWindow_Closed(object? sender, EventArgs e)
    {
        _marketplaceCancellation?.Cancel();
        _marketplaceCancellation?.Dispose();
        _consoleTimer.Stop();
        _runtime.OutputReceived -= Runtime_OutputReceived;
        _runtime.StateChanged -= Runtime_StateChanged;
        _runtime.MetricsUpdated -= Runtime_MetricsUpdated;
    }

    private void Runtime_OutputReceived(object? sender, ServerConsoleLine line) =>
        _pendingLines.Enqueue(line);

    private void Runtime_StateChanged(object? sender, ServerRuntimeStateChanged change)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            ApplyRuntimeState(change.Current, change.Detail);
            RuntimeLogText.Text = _runtime.CurrentLogPath ?? "Noch kein Laufzeitprotokoll";
            LoadLogFiles();
            RefreshAdministration();
            try { await _repository.SaveProfileSnapshotAsync(_profile); } catch { }
        });
    }

    private void Runtime_MetricsUpdated(object? sender, ServerRuntimeMetrics metrics)
    {
        Dispatcher.BeginInvoke(() =>
        {
            CpuText.Text = $"{metrics.CpuPercentage:0.0} %";
            CpuBar.Value = metrics.CpuPercentage;
            MemoryText.Text = FormatBytes(metrics.WorkingSetBytes);
            UptimeText.Text = FormatUptime(metrics.Uptime);
            StartedText.Text = _profile.LastStartedAt is null
                ? "Nicht gestartet"
                : $"Seit {_profile.LastStartedAt:HH:mm:ss}";
            ProcessText.Text = $"PID {metrics.ProcessId}";
            ThreadsText.Text = $"{metrics.ThreadCount} Threads";
        });
    }

    private void FlushConsoleQueue(object? sender, EventArgs e)
    {
        int drained = 0;
        while (drained < 250 && _pendingLines.TryDequeue(out ServerConsoleLine? line))
        {
            string prefix = line.IsError ? "[ERR] " : string.Empty;
            ConsoleTextBox.AppendText($"[{line.Timestamp:HH:mm:ss}] {prefix}{line.Text}{Environment.NewLine}");
            drained++;
        }
        if (drained == 0) return;

        if (ConsoleTextBox.Text.Length > 300_000)
        {
            ConsoleTextBox.Text =
                "[WolfServers] Ältere Zeilen wurden in der Ansicht ausgeblendet. Das vollständige Protokoll liegt im Logs-Ordner.\r\n" +
                ConsoleTextBox.Text[^220_000..];
        }
        ConsoleTextBox.ScrollToEnd();
    }

    private void ApplyRuntimeState(ServerRuntimeState state, string? detail)
    {
        (string label, string color) = state switch
        {
            ServerRuntimeState.Starting => ("STARTET", "#F59E0B"),
            ServerRuntimeState.Running => ("ONLINE", "#22C55E"),
            ServerRuntimeState.Stopping => ("STOPPT", "#F59E0B"),
            ServerRuntimeState.Crashed => ("CRASH", "#EF4444"),
            _ => ("GESTOPPT", "#64748B")
        };
        StatusText.Text = label;
        StatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));

        bool idle = !_operationRunning;
        StartButton.IsEnabled = idle && state is ServerRuntimeState.Stopped or ServerRuntimeState.Crashed;
        RestartButton.IsEnabled = idle && state == ServerRuntimeState.Running;
        StopButton.IsEnabled = idle && state is ServerRuntimeState.Starting or ServerRuntimeState.Running;
        ForceButton.IsEnabled = idle && state is ServerRuntimeState.Starting or ServerRuntimeState.Running or ServerRuntimeState.Stopping;
        CommandTextBox.IsEnabled = state == ServerRuntimeState.Running;

        if (state is ServerRuntimeState.Stopped or ServerRuntimeState.Crashed)
        {
            CpuText.Text = "0,0 %";
            CpuBar.Value = 0;
            MemoryText.Text = "0 MB";
            ProcessText.Text = "–";
            ThreadsText.Text = detail ?? (state == ServerRuntimeState.Crashed ? "Unerwartet beendet" : "Keine Prozess-ID");
        }
    }

    private async Task RunOperationAsync(Func<Task> operation)
    {
        if (_operationRunning) return;
        _operationRunning = true;
        ApplyRuntimeState(_runtime.State, null);
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Serversteuerung",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _operationRunning = false;
            ApplyRuntimeState(_runtime.State, null);
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(() => _runtime.StartAsync());

    private async void StopButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(() => _runtime.StopAsync());

    private async void RestartButton_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync(() => _runtime.RestartAsync());

    private async void ForceButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "Der Prozess wird sofort beendet. Nicht gespeicherte Weltdaten können verloren gehen. Fortfahren?",
                "Sofort beenden", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
        {
            await RunOperationAsync(() => _runtime.ForceKillAsync());
        }
    }

    private async Task SendCommandAsync(string command)
    {
        try
        {
            await _runtime.SendCommandAsync(command);
            CommandTextBox.Clear();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Konsolenbefehl",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SendCommandButton_Click(object sender, RoutedEventArgs e) =>
        await SendCommandAsync(CommandTextBox.Text);

    private async void CommandTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SendCommandAsync(CommandTextBox.Text);
    }

    private async void QuickCommandButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string command }) await SendCommandAsync(command);
    }

    private async void BroadcastButton_Click(object sender, RoutedEventArgs e)
    {
        string message = BroadcastTextBox.Text.Trim();
        if (message.Length == 0) return;
        await SendCommandAsync("say " + message.Replace("\r", " ").Replace("\n", " "));
        BroadcastTextBox.Clear();
    }

    private void ClearConsoleButton_Click(object sender, RoutedEventArgs e) => ConsoleTextBox.Clear();

    private void CopyConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ConsoleTextBox.Text)) Clipboard.SetText(ConsoleTextBox.Text);
    }

    private void OpenServerFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenFolder(_profile.DirectoryPath);

    private void OpenLogsFolderButton_Click(object sender, RoutedEventArgs e) =>
        OpenFolder(AppPaths.LogsDirectory);

    private async Task LoadPropertiesFormAsync()
    {
        try
        {
            IReadOnlyDictionary<string, string> values = await _configurationService.LoadPropertiesAsync(_profile);
            MotdTextBox.Text = GetProperty(values, "motd", "A Minecraft Server");
            ServerPortTextBox.Text = GetProperty(values, "server-port", _profile.Port.ToString());
            MaxPlayersTextBox.Text = GetProperty(values, "max-players", "20");
            LevelNameConfigTextBox.Text = GetProperty(values, "level-name", _profile.LevelName);
            ViewDistanceTextBox.Text = GetProperty(values, "view-distance", "10");
            SimulationDistanceTextBox.Text = GetProperty(values, "simulation-distance", "10");
            SpawnProtectionTextBox.Text = GetProperty(values, "spawn-protection", "16");
            SelectComboValue(GamemodeComboBox, GetProperty(values, "gamemode", "survival"));
            SelectComboValue(DifficultyComboBox, GetProperty(values, "difficulty", "easy"));
            OnlineModeCheckBox.IsChecked = GetBoolean(values, "online-mode", true);
            WhitelistCheckBox.IsChecked = GetBoolean(values, "white-list", false);
            PvpCheckBox.IsChecked = GetBoolean(values, "pvp", true);
            CommandBlocksCheckBox.IsChecked = GetBoolean(values, "enable-command-block", false);
            SavePropertiesButton.IsEnabled = true;
            PropertiesStatusText.Text = "Geladen";
        }
        catch (Exception exception)
        {
            SavePropertiesButton.IsEnabled = false;
            PropertiesStatusText.Text = $"Nicht verfügbar: {exception.Message}";
        }
    }

    private async void SavePropertiesButton_Click(object sender, RoutedEventArgs e)
    {
        SavePropertiesButton.IsEnabled = false;
        PropertiesStatusText.Text = "Wird gespeichert …";
        try
        {
            IReadOnlyDictionary<string, string> current = await _configurationService.LoadPropertiesAsync(_profile);
            Dictionary<string, string> values = new(current, StringComparer.OrdinalIgnoreCase)
            {
                ["motd"] = MotdTextBox.Text.Trim(),
                ["server-port"] = ServerPortTextBox.Text.Trim(),
                ["max-players"] = MaxPlayersTextBox.Text.Trim(),
                ["level-name"] = LevelNameConfigTextBox.Text.Trim(),
                ["gamemode"] = SelectedComboValue(GamemodeComboBox),
                ["difficulty"] = SelectedComboValue(DifficultyComboBox),
                ["view-distance"] = ViewDistanceTextBox.Text.Trim(),
                ["simulation-distance"] = SimulationDistanceTextBox.Text.Trim(),
                ["spawn-protection"] = SpawnProtectionTextBox.Text.Trim(),
                ["online-mode"] = (OnlineModeCheckBox.IsChecked == true).ToString().ToLowerInvariant(),
                ["white-list"] = (WhitelistCheckBox.IsChecked == true).ToString().ToLowerInvariant(),
                ["pvp"] = (PvpCheckBox.IsChecked == true).ToString().ToLowerInvariant(),
                ["enable-command-block"] = (CommandBlocksCheckBox.IsChecked == true).ToString().ToLowerInvariant()
            };

            ConfigurationSaveResult result = await _configurationService.SavePropertiesAsync(_profile, values);
            _profile.Port = int.Parse(values["server-port"]);
            _profile.LevelName = values["level-name"];
            await _repository.UpsertAsync(_profile);
            ServerDetailsText.Text = $"{_profile.Platform} · Minecraft {_profile.MinecraftVersion} · Port {_profile.Port}";
            if (!_configurationDirty &&
                _selectedConfiguration?.Name.Equals("server.properties", StringComparison.OrdinalIgnoreCase) == true)
            {
                await LoadSelectedConfigurationAsync(_selectedConfiguration);
            }
            string restart = _runtime.State == ServerRuntimeState.Running ? " · Neustart erforderlich" : string.Empty;
            PropertiesStatusText.Text = $"Gespeichert um {result.SavedAt:HH:mm:ss}{restart}";
        }
        catch (Exception exception)
        {
            PropertiesStatusText.Text = $"Fehler: {exception.Message}";
            MessageBox.Show(this, exception.Message, "Eigenschaften speichern",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SavePropertiesButton.IsEnabled = true;
        }
    }

    private async void ReloadPropertiesButton_Click(object sender, RoutedEventArgs e) =>
        await LoadPropertiesFormAsync();

    private void LoadConfigurationFiles(string? selectRelativePath = null)
    {
        try
        {
            string? wanted = selectRelativePath ?? _selectedConfiguration?.RelativePath;
            IReadOnlyList<ServerConfigurationFile> files = _configurationService.Discover(_profile);
            _loadingConfigurationText = true;
            ConfigurationFilesList.ItemsSource = files;
            ConfigurationFilesList.SelectedItem = files.FirstOrDefault(file =>
                file.RelativePath.Equals(wanted, StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
            _loadingConfigurationText = false;
            ConfigurationCountText.Text = $"{files.Count} bearbeitbare Konfiguration(en)";
            if (ConfigurationFilesList.SelectedItem is ServerConfigurationFile selected)
            {
                _ = LoadSelectedConfigurationAsync(selected);
            }
            else
            {
                ClearConfigurationEditor();
            }
        }
        catch (Exception exception)
        {
            _loadingConfigurationText = false;
            ConfigurationStatusText.Text = exception.Message;
            ClearConfigurationEditor();
        }
    }

    private async Task LoadSelectedConfigurationAsync(ServerConfigurationFile selected)
    {
        _selectedConfiguration = selected;
        _loadingConfigurationText = true;
        try
        {
            ConfigurationEditorTextBox.Text = await _configurationService.ReadTextAsync(
                _profile, selected.RelativePath);
            ConfigurationEditorTitle.Text = selected.RelativePath;
            ConfigurationEditorTextBox.IsEnabled = true;
            SaveConfigurationButton.IsEnabled = true;
            ReloadConfigurationButton.IsEnabled = true;
            ConfigurationStatusText.Text = $"{selected.Category} · {FormatBytes(selected.Size)}";
            SetConfigurationDirty(false);
        }
        catch (Exception exception)
        {
            ClearConfigurationEditor();
            ConfigurationStatusText.Text = exception.Message;
        }
        finally
        {
            _loadingConfigurationText = false;
        }
    }

    private async void ConfigurationFilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingConfigurationText || ConfigurationFilesList.SelectedItem is not ServerConfigurationFile selected) return;
        if (_configurationDirty && _selectedConfiguration is not null)
        {
            MessageBoxResult decision = MessageBox.Show(this,
                $"Änderungen an {_selectedConfiguration.Name} vor dem Wechsel speichern?",
                "Ungespeicherte Änderungen", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (decision == MessageBoxResult.Yes && !await SaveSelectedConfigurationAsync()) return;
        }
        await LoadSelectedConfigurationAsync(selected);
    }

    private void ConfigurationEditorTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingConfigurationText && _selectedConfiguration is not null) SetConfigurationDirty(true);
    }

    private async void ConfigurationEditorTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.S || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        e.Handled = true;
        await SaveSelectedConfigurationAsync();
    }

    private async Task<bool> SaveSelectedConfigurationAsync()
    {
        if (_selectedConfiguration is null) return false;
        SaveConfigurationButton.IsEnabled = false;
        ConfigurationStatusText.Text = "Wird geprüft und gespeichert …";
        try
        {
            ConfigurationSaveResult result = await _configurationService.SaveTextAsync(
                _profile, _selectedConfiguration.RelativePath, ConfigurationEditorTextBox.Text);
            SetConfigurationDirty(false);
            string backup = result.BackupPath is null ? "" : " · Sicherung erstellt";
            string restart = _runtime.State == ServerRuntimeState.Running ? " · Neustart erforderlich" : string.Empty;
            ConfigurationStatusText.Text = $"Gespeichert um {result.SavedAt:HH:mm:ss}{backup}{restart}";
            if (_selectedConfiguration.Name.Equals("server.properties", StringComparison.OrdinalIgnoreCase))
            {
                await LoadPropertiesFormAsync();
            }
            return true;
        }
        catch (Exception exception)
        {
            ConfigurationStatusText.Text = $"Fehler: {exception.Message}";
            MessageBox.Show(this, exception.Message, "Konfiguration speichern",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            SaveConfigurationButton.IsEnabled = _selectedConfiguration is not null;
        }
    }

    private async void SaveConfigurationButton_Click(object sender, RoutedEventArgs e) =>
        await SaveSelectedConfigurationAsync();

    private async void ReloadConfigurationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedConfiguration is not null) await LoadSelectedConfigurationAsync(_selectedConfiguration);
    }

    private async void RefreshConfigurationsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_configurationDirty)
        {
            MessageBoxResult decision = MessageBox.Show(this,
                "Änderungen vor dem Aktualisieren speichern?",
                "Ungespeicherte Änderungen", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (decision == MessageBoxResult.Yes && !await SaveSelectedConfigurationAsync()) return;
        }
        LoadConfigurationFiles();
    }

    private void SetConfigurationDirty(bool dirty)
    {
        _configurationDirty = dirty;
        ConfigurationDirtyText.Text = dirty ? "Ungespeicherte Änderungen" : string.Empty;
    }

    private void ClearConfigurationEditor()
    {
        _selectedConfiguration = null;
        _loadingConfigurationText = true;
        ConfigurationEditorTextBox.Clear();
        _loadingConfigurationText = false;
        ConfigurationEditorTextBox.IsEnabled = false;
        SaveConfigurationButton.IsEnabled = false;
        ReloadConfigurationButton.IsEnabled = false;
        ConfigurationEditorTitle.Text = "Datei auswählen";
        SetConfigurationDirty(false);
    }

    private void RefreshAdministration()
    {
        try
        {
            IReadOnlyList<ServerAdministrationEntry> entries = _configurationService.LoadAdministration(_profile);
            AdministrationEntriesList.ItemsSource = entries;
            AdministrationStatusText.Text = entries.Count == 0
                ? "Noch keine Einträge gefunden."
                : $"{entries.Count} Eintrag/Einträge geladen.";
        }
        catch (Exception exception)
        {
            AdministrationStatusText.Text = exception.Message;
        }
    }

    private void RefreshAdministrationButton_Click(object sender, RoutedEventArgs e) => RefreshAdministration();

    private async void AdministrationButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;
        if (_runtime.State != ServerRuntimeState.Running)
        {
            AdministrationStatusText.Text = "Der Server muss für Verwaltungsbefehle laufen.";
            return;
        }

        try
        {
            string command = BuildAdministrationCommand(action);
            await _runtime.SendCommandAsync(command);
            AdministrationStatusText.Text = $"Gesendet: {command}";
            await Task.Delay(700);
            RefreshAdministration();
        }
        catch (Exception exception)
        {
            AdministrationStatusText.Text = $"Fehler: {exception.Message}";
        }
    }

    private string BuildAdministrationCommand(string action)
    {
        if (action is "whitelist-on" or "whitelist-off")
        {
            return action == "whitelist-on" ? "whitelist on" : "whitelist off";
        }

        string target = AccessTargetTextBox.Text.Trim();
        bool ipAction = action is "ban-ip" or "pardon-ip";
        if (ipAction)
        {
            if (!IPAddress.TryParse(target, out _))
                throw new InvalidOperationException("Bitte eine gültige IPv4- oder IPv6-Adresse eingeben.");
        }
        else if (!PlayerNamePattern.IsMatch(target))
        {
            throw new InvalidOperationException("Spielernamen dürfen 1–16 Zeichen aus Buchstaben, Zahlen und _ enthalten.");
        }

        string reason = Regex.Replace(BanReasonTextBox.Text, "[\\r\\n\\t]+", " ").Trim();
        return action switch
        {
            "whitelist-add" => $"whitelist add {target}",
            "whitelist-remove" => $"whitelist remove {target}",
            "op" => $"op {target}",
            "deop" => $"deop {target}",
            "ban" => $"ban {target}{ReasonSuffix(reason)}",
            "pardon" => $"pardon {target}",
            "ban-ip" => $"ban-ip {target}{ReasonSuffix(reason)}",
            "pardon-ip" => $"pardon-ip {target}",
            "kick" => $"kick {target}{ReasonSuffix(reason)}",
            _ => throw new InvalidOperationException("Unbekannte Verwaltungsaktion.")
        };
    }

    private static string ReasonSuffix(string reason) =>
        string.IsNullOrWhiteSpace(reason) ? string.Empty : " " + reason;

    private static string GetProperty(IReadOnlyDictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out string? value) ? value : fallback;

    private static bool GetBoolean(IReadOnlyDictionary<string, string> values, string key, bool fallback) =>
        values.TryGetValue(key, out string? value) && bool.TryParse(value, out bool parsed) ? parsed : fallback;

    private static string SelectedComboValue(ComboBox comboBox) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? string.Empty;

    private static void SelectComboValue(ComboBox comboBox, string value)
    {
        comboBox.SelectedItem = comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
            string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            ?? comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    private async Task InitializeContentManagerAsync()
    {
        _contentCapabilities = ServerContentCompatibility.GetCapabilities(_profile);
        ContentTypeComboBox.ItemsSource = _contentCapabilities;
        ContentTypeComboBox.DisplayMemberPath = nameof(ContentCapability.DisplayName);
        LoadCurseForgeCredential();

        if (_contentCapabilities.Count == 0)
        {
            ContentCompatibilityText.Text = "Nicht unterstützt";
            ContentUnavailablePanel.Visibility = Visibility.Visible;
            ContentManagerTabs.Visibility = Visibility.Collapsed;
            return;
        }

        ContentCompatibilityText.Text = string.Join(" + ", _contentCapabilities.Select(item => item.DisplayName));
        ContentUnavailablePanel.Visibility = Visibility.Collapsed;
        ContentManagerTabs.Visibility = Visibility.Visible;
        ContentTypeComboBox.SelectedIndex = 0;
        await RefreshInstalledContentAsync();
    }

    private ContentCapability? SelectedContentCapability => ContentTypeComboBox.SelectedItem as ContentCapability;

    private void LoadCurseForgeCredential()
    {
        string? environmentKey = Environment.GetEnvironmentVariable("WOLFSERVERS_CURSEFORGE_API_KEY");
        if (!string.IsNullOrWhiteSpace(environmentKey))
        {
            CurseForgeApiKeyBox.Password = environmentKey;
            CurseForgeCredentialStatusText.Text = "Schlüssel aus der Umgebungsvariable geladen.";
            return;
        }
        try
        {
            string? saved = _credentialService.Read(CurseForgeCredentialTarget);
            CurseForgeApiKeyBox.Password = saved ?? string.Empty;
            CurseForgeCredentialStatusText.Text = string.IsNullOrWhiteSpace(saved)
                ? "Noch kein CurseForge-Schlüssel gespeichert."
                : "Gespeicherter Schlüssel wurde aus dem Windows-Anmeldespeicher geladen.";
        }
        catch (Exception exception)
        {
            CurseForgeCredentialStatusText.Text = "Windows-Anmeldespeicher nicht verfügbar: " + exception.Message;
        }
    }

    private async void SaveCurseForgeKeyButton_Click(object sender, RoutedEventArgs e)
    {
        SaveCurseForgeKeyButton.IsEnabled = false;
        CurseForgeCredentialStatusText.Text = "Schlüssel wird bei CurseForge geprüft …";
        try
        {
            string key = CurseForgeApiKeyBox.Password.Trim();
            await _marketplaceService.TestCurseForgeApiKeyAsync(key);
            _credentialService.Save(CurseForgeCredentialTarget, key);
            CurseForgeCredentialStatusText.Text =
                "Schlüssel ist gültig und wurde sicher im Windows-Anmeldespeicher gespeichert.";
            ContentGlobalStatusText.Text = "CurseForge ist bereit.";
        }
        catch (Exception exception)
        {
            CurseForgeCredentialStatusText.Text = "Nicht gespeichert: " + exception.Message;
        }
        finally
        {
            SaveCurseForgeKeyButton.IsEnabled = true;
        }
    }

    private void DeleteCurseForgeKeyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _credentialService.Delete(CurseForgeCredentialTarget);
            CurseForgeApiKeyBox.Clear();
            CurseForgeCredentialStatusText.Text = "Gespeicherter CurseForge-Schlüssel wurde entfernt.";
        }
        catch (Exception exception)
        {
            CurseForgeCredentialStatusText.Text = "Schlüssel konnte nicht entfernt werden: " + exception.Message;
        }
    }

    private MarketplaceProvider SelectedMarketplaceProvider =>
        MarketplaceProviderComboBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
        Enum.TryParse(tag, out MarketplaceProvider provider)
            ? provider
            : MarketplaceProvider.Modrinth;

    private string SelectedMarketplaceSort =>
        (MarketplaceSortComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Relevanz";

    private async void MarketplaceSearchButton_Click(object sender, RoutedEventArgs e) => await SearchMarketplaceAsync();

    private async void MarketplaceSearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchMarketplaceAsync();
    }

    private async Task SearchMarketplaceAsync()
    {
        ContentCapability? capability = SelectedContentCapability;
        if (capability is null || _contentOperationRunning) return;

        _marketplaceCancellation?.Cancel();
        _marketplaceCancellation?.Dispose();
        _marketplaceCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = _marketplaceCancellation.Token;
        SetContentBusy(true, "Marktplatz wird durchsucht …");
        try
        {
            MarketplaceSearchResult result = await _marketplaceService.SearchAsync(
                SelectedMarketplaceProvider,
                MarketplaceSearchTextBox.Text.Trim(),
                _profile,
                capability,
                SelectedMarketplaceSort,
                CurseForgeApiKeyBox.Password,
                cancellationToken);
            MarketplaceResultsList.ItemsSource = result.Projects;
            MarketplaceResultCountText.Text = $"{result.TotalResults:N0} Treffer · {result.Projects.Count} angezeigt";
            MarketplaceCacheText.Text = result.FromCache ? "Offline-Cache" : string.Empty;
            MarketplaceResultsList.SelectedItem = result.Projects.FirstOrDefault();
            if (result.Projects.Count == 0) ClearMarketplaceDetails("Keine kompatiblen Ergebnisse gefunden.");
            ContentGlobalStatusText.Text = result.FromCache
                ? "Netzwerk nicht verfügbar – letzter Cache-Stand"
                : "Suche abgeschlossen";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ClearMarketplaceDetails("Suche fehlgeschlagen.");
            ContentGlobalStatusText.Text = exception.Message;
        }
        finally
        {
            SetContentBusy(false);
        }
    }

    private async void MarketplaceResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MarketplaceResultsList.SelectedItem is not MarketplaceProject project)
        {
            ClearMarketplaceDetails("Projekt auswählen");
            return;
        }
        ContentCapability? capability = SelectedContentCapability;
        if (capability is null) return;
        _selectedMarketplaceProject = project;
        int requestVersion = ++_marketplaceSelectionVersion;
        MarketplaceProjectTitle.Text = project.Title;
        MarketplaceProjectMeta.Text = $"{project.ProviderDisplay} · {project.Author} · {project.DownloadsDisplay}";
        MarketplaceProjectDescription.Text = project.Summary;
        OpenMarketplacePageButton.IsEnabled = project.WebsiteUrl is not null;
        MarketplaceVersionsComboBox.IsEnabled = false;
        InstallMarketplaceButton.IsEnabled = false;
        ContentGlobalStatusText.Text = "Details und Versionen werden geladen …";
        SetGalleryImage(project.GalleryUrls.FirstOrDefault());

        try
        {
            Task<MarketplaceProjectDetails> detailTask = _marketplaceService.GetProjectDetailsAsync(
                project, CurseForgeApiKeyBox.Password);
            Task<IReadOnlyList<MarketplaceVersion>> versionTask = _marketplaceService.GetVersionsAsync(
                project.Provider, project.Id, _profile, capability, CurseForgeApiKeyBox.Password);
            await Task.WhenAll(detailTask, versionTask);
            if (requestVersion != _marketplaceSelectionVersion) return;

            MarketplaceProjectDetails details = await detailTask;
            IReadOnlyList<MarketplaceVersion> versions = (await versionTask)
                .Where(version => ServerContentCompatibility.IsCompatible(version, _profile, capability))
                .OrderBy(version => version.ReleaseType == "release" ? 0 : version.ReleaseType == "beta" ? 1 : 2)
                .ThenByDescending(version => version.PublishedAt)
                .ToList();
            MarketplaceProjectDescription.Text = PlainTextPreview(details.Description, 3000);
            SetGalleryImage(details.GalleryUrls.FirstOrDefault());
            MarketplaceVersionsComboBox.ItemsSource = versions;
            MarketplaceVersionsComboBox.IsEnabled = versions.Count > 0;
            MarketplaceVersionsComboBox.SelectedItem = versions.FirstOrDefault();
            ContentGlobalStatusText.Text = versions.Count > 0
                ? $"{versions.Count} kompatible Version(en)"
                : "Keine kompatible Serverversion gefunden";
        }
        catch (Exception exception)
        {
            if (requestVersion != _marketplaceSelectionVersion) return;
            MarketplaceVersionsComboBox.ItemsSource = null;
            MarketplaceVersionsComboBox.IsEnabled = false;
            MarketplaceChangelogTextBox.Text = exception.Message;
            ContentGlobalStatusText.Text = "Details konnten nicht geladen werden";
        }
    }

    private async void MarketplaceVersionsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MarketplaceVersionsComboBox.SelectedItem is not MarketplaceVersion version)
        {
            InstallMarketplaceButton.IsEnabled = false;
            MarketplaceChangelogTextBox.Clear();
            MarketplaceDependenciesText.Text = string.Empty;
            return;
        }
        InstallMarketplaceButton.IsEnabled = !_contentOperationRunning;
        MarketplaceVersionCompatibilityText.Text = version.CompatibilityDisplay;
        MarketplaceDependenciesText.Text = version.Dependencies.Count == 0
            ? "Keine gemeldeten Abhängigkeiten."
            : "Abhängigkeiten: " + string.Join(" · ", version.Dependencies.Select(item => item.DisplayText));
        MarketplaceChangelogTextBox.Text = "Changelog wird geladen …";
        try
        {
            MarketplaceChangelogTextBox.Text = PlainTextPreview(
                await _marketplaceService.GetChangelogAsync(version, CurseForgeApiKeyBox.Password), 20_000);
        }
        catch (Exception exception)
        {
            MarketplaceChangelogTextBox.Text = "Changelog nicht verfügbar: " + exception.Message;
        }
    }

    private async void InstallMarketplaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMarketplaceProject is null ||
            MarketplaceVersionsComboBox.SelectedItem is not MarketplaceVersion version) return;
        await InstallMarketplaceVersionAsync(_selectedMarketplaceProject.Title, version);
    }

    private async Task<bool> InstallMarketplaceVersionAsync(string projectTitle, MarketplaceVersion version)
    {
        ContentCapability? capability = SelectedContentCapability;
        if (capability is null || _contentOperationRunning) return false;
        SetContentBusy(true, "Abhängigkeiten werden geprüft …");
        try
        {
            IReadOnlyList<MarketplaceInstallItem> plan = await _marketplaceService.ResolveInstallPlanAsync(
                projectTitle, version, _profile, capability, CurseForgeApiKeyBox.Password);
            if (plan.Count > 1 && MessageBox.Show(this,
                    $"Zusätzlich werden {plan.Count - 1} erforderliche Abhängigkeit(en) installiert. Fortfahren?",
                    "Abhängigkeiten", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return false;

            ContentDownloadProgress.Visibility = Visibility.Visible;
            ContentDownloadProgress.Value = 0;
            int completed = 0;
            foreach (MarketplaceInstallItem item in plan)
            {
                ContentGlobalStatusText.Text = $"Installiere {item.ProjectTitle} ({completed + 1}/{plan.Count}) …";
                MarketplaceVersion downloadable = await _marketplaceService.ResolveDownloadUrlAsync(
                    item.Version, CurseForgeApiKeyBox.Password);
                Progress<DownloadTransferProgress> progress = new(value =>
                    ContentDownloadProgress.Value = (completed + value.Percentage / 100d) * 100d / plan.Count);
                await _contentManager.InstallAsync(
                    _profile, capability, item.ProjectTitle, downloadable, progress);
                completed++;
            }
            string restart = _runtime.State == ServerRuntimeState.Running ? " Serverneustart erforderlich." : string.Empty;
            ContentGlobalStatusText.Text = $"{projectTitle} wurde installiert.{restart}";
            await RefreshInstalledContentAsync();
            return true;
        }
        catch (Exception exception)
        {
            ContentGlobalStatusText.Text = "Installation fehlgeschlagen: " + exception.Message;
            MessageBox.Show(this, exception.Message, "Inhalt installieren",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            ContentDownloadProgress.Visibility = Visibility.Collapsed;
            SetContentBusy(false);
        }
    }

    private async Task RefreshInstalledContentAsync()
    {
        ContentCapability? capability = SelectedContentCapability;
        if (capability is null) return;
        try
        {
            IReadOnlyList<InstalledContentEntry> entries = await _contentManager.LoadAsync(_profile, capability);
            InstalledContentList.ItemsSource = entries;
            InstalledContentStatusText.Text = $"{entries.Count} {capability.DisplayName.ToLowerInvariant()} erkannt";
            InstalledContentList.SelectedItem = entries.FirstOrDefault();
        }
        catch (Exception exception)
        {
            InstalledContentStatusText.Text = exception.Message;
        }
    }

    private async void RefreshInstalledContentButton_Click(object sender, RoutedEventArgs e) =>
        await RefreshInstalledContentAsync();

    private async void ContentTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearMarketplaceDetails("Suche starten");
        MarketplaceResultsList.ItemsSource = null;
        await RefreshInstalledContentAsync();
    }

    private void MarketplaceProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ContentGlobalStatusText.Text = SelectedMarketplaceProvider == MarketplaceProvider.CurseForge &&
                                       string.IsNullOrWhiteSpace(CurseForgeApiKeyBox.Password)
            ? "CurseForge-Schlüssel im Zugang-Tab eintragen"
            : string.Empty;
        ClearMarketplaceDetails("Suche starten");
        MarketplaceResultsList.ItemsSource = null;
    }

    private void InstalledContentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ApplyInstalledSelectionState();

    private void ApplyInstalledSelectionState()
    {
        bool selected = InstalledContentList.SelectedItem is InstalledContentEntry;
        ToggleInstalledContentButton.IsEnabled = selected && !_contentOperationRunning;
        UpdateInstalledContentButton.IsEnabled = selected &&
            InstalledContentList.SelectedItem is InstalledContentEntry { Provider: not MarketplaceProvider.Local } &&
            !_contentOperationRunning;
        RemoveInstalledContentButton.IsEnabled = selected && !_contentOperationRunning;
        if (InstalledContentList.SelectedItem is InstalledContentEntry entry)
            ToggleInstalledContentButton.Content = entry.Enabled ? "Deaktivieren" : "Aktivieren";
    }

    private async void ToggleInstalledContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (InstalledContentList.SelectedItem is not InstalledContentEntry entry ||
            SelectedContentCapability is not ContentCapability capability) return;
        SetContentBusy(true, "Inhalt wird umgeschaltet …");
        try
        {
            ContentOperationResult result = await _contentManager.SetEnabledAsync(
                _profile, capability, entry, !entry.Enabled);
            InstalledContentStatusText.Text = result.Message + RestartNote();
            await RefreshInstalledContentAsync();
        }
        catch (Exception exception) { InstalledContentStatusText.Text = exception.Message; }
        finally { SetContentBusy(false); }
    }

    private async void RemoveInstalledContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (InstalledContentList.SelectedItem is not InstalledContentEntry entry ||
            SelectedContentCapability is not ContentCapability capability) return;
        if (MessageBox.Show(this,
                $"{entry.ProjectTitle} entfernen? Die Datei wird in den WolfServers-Sicherungsordner verschoben.",
                "Inhalt entfernen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        SetContentBusy(true, "Inhalt wird gesichert und entfernt …");
        try
        {
            ContentOperationResult result = await _contentManager.RemoveAsync(_profile, capability, entry);
            InstalledContentStatusText.Text = result.Message + RestartNote();
            await RefreshInstalledContentAsync();
        }
        catch (Exception exception) { InstalledContentStatusText.Text = exception.Message; }
        finally { SetContentBusy(false); }
    }

    private async void UpdateInstalledContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (InstalledContentList.SelectedItem is not InstalledContentEntry entry ||
            entry.Provider == MarketplaceProvider.Local ||
            SelectedContentCapability is not ContentCapability capability) return;
        SetContentBusy(true, "Update wird gesucht …");
        try
        {
            IReadOnlyList<MarketplaceVersion> versions = await _marketplaceService.GetVersionsAsync(
                entry.Provider, entry.ProjectId, _profile, capability, CurseForgeApiKeyBox.Password);
            MarketplaceVersion? latest = versions
                .Where(version => ServerContentCompatibility.IsCompatible(version, _profile, capability))
                .OrderBy(version => version.ReleaseType == "release" ? 0 : 1)
                .ThenByDescending(version => version.PublishedAt)
                .FirstOrDefault();
            if (latest is null) InstalledContentStatusText.Text = "Keine kompatible Update-Version gefunden.";
            else if (latest.VersionId == entry.VersionId) InstalledContentStatusText.Text = "Bereits aktuell.";
            else
            {
                SetContentBusy(false);
                await InstallMarketplaceVersionAsync(entry.ProjectTitle, latest);
            }
        }
        catch (Exception exception) { InstalledContentStatusText.Text = exception.Message; }
        finally { SetContentBusy(false); }
    }

    private async void ImportLocalContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedContentCapability is not ContentCapability capability) return;
        OpenFileDialog dialog = new()
        {
            Title = $"Lokale {capability.DisplayName}-JAR auswählen",
            Filter = "Java-Archive (*.jar)|*.jar",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        SetContentBusy(true, "Lokale JAR wird geprüft …");
        try
        {
            ContentOperationResult result = await _contentManager.ImportLocalAsync(
                _profile, capability, dialog.FileName);
            InstalledContentStatusText.Text = result.Message + RestartNote();
            await RefreshInstalledContentAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Lokaler Import",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { SetContentBusy(false); }
    }

    private void OpenContentFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedContentCapability is not ContentCapability capability) return;
        string path = Path.Combine(_profile.DirectoryPath, capability.RelativeDirectory);
        Directory.CreateDirectory(path);
        OpenFolder(path);
    }

    private void OpenMarketplacePageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMarketplaceProject?.WebsiteUrl is not string url) return;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void SetContentBusy(bool busy, string? status = null)
    {
        _contentOperationRunning = busy;
        MarketplaceSearchButton.IsEnabled = !busy;
        InstallMarketplaceButton.IsEnabled = !busy && MarketplaceVersionsComboBox.SelectedItem is MarketplaceVersion;
        if (status is not null) ContentGlobalStatusText.Text = status;
        ApplyInstalledSelectionState();
    }

    private void ClearMarketplaceDetails(string title)
    {
        _selectedMarketplaceProject = null;
        _marketplaceSelectionVersion++;
        MarketplaceProjectTitle.Text = title;
        MarketplaceProjectMeta.Text = string.Empty;
        MarketplaceProjectDescription.Text = string.Empty;
        MarketplaceVersionsComboBox.ItemsSource = null;
        MarketplaceVersionsComboBox.IsEnabled = false;
        MarketplaceChangelogTextBox.Clear();
        MarketplaceDependenciesText.Text = string.Empty;
        MarketplaceVersionCompatibilityText.Text = string.Empty;
        InstallMarketplaceButton.IsEnabled = false;
        OpenMarketplacePageButton.IsEnabled = false;
        SetGalleryImage(null);
    }

    private void SetGalleryImage(string? url)
    {
        MarketplaceGalleryImage.Source = null;
        MarketplaceGalleryBorder.Visibility = Visibility.Collapsed;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return;
        try
        {
            BitmapImage image = new();
            image.BeginInit();
            image.UriSource = uri;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.CacheOption = BitmapCacheOption.OnDemand;
            image.EndInit();
            MarketplaceGalleryImage.Source = image;
            MarketplaceGalleryBorder.Visibility = Visibility.Visible;
        }
        catch
        {
            MarketplaceGalleryBorder.Visibility = Visibility.Collapsed;
        }
    }

    private string RestartNote() =>
        _runtime.State == ServerRuntimeState.Running ? " Serverneustart erforderlich." : string.Empty;

    private static string PlainTextPreview(string value, int maximumLength)
        => RichTextSanitizer.ToPlainText(value, maximumLength);

    private void LoadLogFiles()
    {
        try
        {
            IEnumerable<string> serverLogs = Directory.Exists(_profile.DirectoryPath)
                ? Directory.EnumerateFiles(_profile.DirectoryPath, "*.log", SearchOption.AllDirectories)
                : [];
            string crashDirectory = Path.Combine(_profile.DirectoryPath, "crash-reports");
            IEnumerable<string> crashReports = Directory.Exists(crashDirectory)
                ? Directory.EnumerateFiles(crashDirectory, "*.txt", SearchOption.TopDirectoryOnly)
                : [];
            IEnumerable<string> runtimeLogs = Directory.Exists(AppPaths.LogsDirectory)
                ? Directory.EnumerateFiles(
                    AppPaths.LogsDirectory,
                    $"runtime-{_profile.Id:N}-*.log",
                    SearchOption.TopDirectoryOnly)
                : [];
            IEnumerable<string> javaCrashes = Directory.Exists(_profile.DirectoryPath)
                ? Directory.EnumerateFiles(_profile.DirectoryPath, "hs_err_pid*.log", SearchOption.TopDirectoryOnly)
                : [];

            LogFileEntry[] entries = serverLogs.Concat(crashReports)
                .Concat(runtimeLogs)
                .Concat(javaCrashes)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(100)
                .Select(file => new LogFileEntry(
                    file.Name,
                    file.FullName,
                    $"{file.LastWriteTime:g} · {FormatBytes(file.Length)}"))
                .ToArray();
            string? selectedPath = (LogFilesList.SelectedItem as LogFileEntry)?.Path;
            LogFilesList.ItemsSource = entries;
            LogFilesList.SelectedItem = entries.FirstOrDefault(entry =>
                entry.Path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase))
                ?? entries.FirstOrDefault();
        }
        catch (Exception exception)
        {
            LogPreviewTextBox.Text = $"Protokolle konnten nicht aufgelistet werden.\r\n\r\n{exception.Message}";
        }
    }

    private void RefreshLogsButton_Click(object sender, RoutedEventArgs e) => LoadLogFiles();

    private async void LogFilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogFilesList.SelectedItem is not LogFileEntry entry)
        {
            LogPreviewTitle.Text = "Vorschau";
            LogPreviewTextBox.Clear();
            return;
        }

        LogPreviewTitle.Text = entry.Name;
        try
        {
            LogPreviewTextBox.Text = await ReadFileTailAsync(entry.Path, 250_000);
            LogPreviewTextBox.ScrollToEnd();
        }
        catch (Exception exception)
        {
            LogPreviewTextBox.Text = $"Datei konnte nicht gelesen werden.\r\n\r\n{exception.Message}";
        }
    }

    private void LogFilesList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedLog();

    private void OpenSelectedLogButton_Click(object sender, RoutedEventArgs e) => OpenSelectedLog();

    private void OpenSelectedLogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (LogFilesList.SelectedItem is LogFileEntry entry && Path.GetDirectoryName(entry.Path) is { } folder)
        {
            OpenFolder(folder);
        }
    }

    private void OpenSelectedLog()
    {
        if (LogFilesList.SelectedItem is not LogFileEntry entry || !File.Exists(entry.Path)) return;
        Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true });
    }

    private static async Task<string> ReadFileTailAsync(string path, int maximumBytes)
    {
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            useAsync: true);
        bool truncated = stream.Length > maximumBytes;
        if (truncated)
        {
            stream.Seek(-maximumBytes, SeekOrigin.End);
        }
        using StreamReader reader = new(stream, detectEncodingFromByteOrderMarks: true);
        if (truncated)
        {
            await reader.ReadLineAsync();
        }
        string content = await reader.ReadToEndAsync();
        return truncated
            ? "[WolfServers] Es werden nur die letzten 250 KB angezeigt.\r\n\r\n" + content
            : content;
    }

    private static void OpenFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        ProcessStartInfo startInfo = new("explorer.exe") { UseShellExecute = true };
        startInfo.ArgumentList.Add(path);
        Process.Start(startInfo);
    }

    private static string FormatUptime(TimeSpan uptime) =>
        uptime.TotalDays >= 1
            ? $"{(int)uptime.TotalDays}d {uptime:hh\\:mm\\:ss}"
            : uptime.ToString(@"hh\:mm\:ss");

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.0} {units[unit]}";
    }

    private sealed record LogFileEntry(string Name, string Path, string Details);
}
