using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using WolfServers.ControlCenter.Models;
using WolfServers.ControlCenter.Services;

namespace WolfServers.ControlCenter;

public partial class CreateServerWindow : Window
{
    private readonly VersionCatalogService _versionCatalog = new();
    private CancellationTokenSource? _versionLoadCancellation;
    private int _currentStep = 1;
    private bool _isLoadingVersions;

    public ServerProfile? CreatedProfile { get; private set; }

    private PlatformInfo? SelectedPlatform => PlatformList.SelectedItem as PlatformInfo;
    private MinecraftVersionInfo? SelectedMinecraftVersion =>
        MinecraftVersionCombo.SelectedItem as MinecraftVersionInfo;
    private LoaderVersionInfo? SelectedLoaderVersion =>
        LoaderVersionCombo.SelectedItem as LoaderVersionInfo;

    public CreateServerWindow()
    {
        InitializeComponent();
        PlatformCategoryCombo.ItemsSource = new[]
        {
            "Alle Kategorien", "Vanilla", "Modloader", "Plugin-Server",
            "Hybrid", "Alternative", "Legacy"
        };
        PlatformVersionFilterCombo.ItemsSource = new[]
        {
            "Alle Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x",
            "1.19.x", "1.18.x", "1.16.5", "1.12.2", "1.7.10", "Legacy"
        };
        PlatformSortCombo.ItemsSource = new[]
        {
            "Beliebteste", "Installierbar zuerst", "Name A–Z"
        };
        PlatformCategoryCombo.SelectedIndex = 0;
        PlatformVersionFilterCombo.SelectedIndex = 0;
        PlatformSortCombo.SelectedIndex = 0;
        ApplyPlatformFilters();
        UpdateDirectoryPreview();
    }

    private void PlatformList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ValidationText.Text = SelectedPlatform is { IsInstallable: false } platform
            ? $"{platform.DisplayName} ist im Katalog erfasst, besitzt aber kein eigenständiges Serverpaket."
            : string.Empty;
        if (LocalPackageCard is not null)
        {
            LocalPackageCard.Visibility = SelectedPlatform?.RequiresLocalPackage == true
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void SelectLocalPackageButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "Serverpaket auswählen",
            Filter = "Serverpakete (*.jar;*.zip)|*.jar;*.zip|Java-Archive (*.jar)|*.jar|ZIP-Archive (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            LocalPackagePathText.Text = dialog.FileName;
            LocalPackagePathText.Tag = dialog.FileName;
            ValidationText.Text = string.Empty;
        }
    }

    private void PlatformFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (PlatformList is not null)
        {
            ApplyPlatformFilters();
        }
    }

    private void ApplyPlatformFilters()
    {
        ServerPlatform? selected = SelectedPlatform?.Platform;
        string search = PlatformSearchTextBox?.Text.Trim() ?? string.Empty;
        string category = PlatformCategoryCombo?.SelectedItem as string ?? "Alle Kategorien";
        string version = PlatformVersionFilterCombo?.SelectedItem as string ?? "Alle Versionen";
        string sort = PlatformSortCombo?.SelectedItem as string ?? "Beliebteste";

        IEnumerable<PlatformInfo> filtered = PlatformInfo.All;
        if (!string.IsNullOrWhiteSpace(search))
        {
            filtered = filtered.Where(platform =>
                platform.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                platform.Description.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                platform.Category.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        if (category != "Alle Kategorien")
        {
            filtered = filtered.Where(platform => platform.Category == category);
        }

        if (version != "Alle Versionen")
        {
            filtered = filtered.Where(platform =>
                platform.VersionTags.Contains(version, StringComparer.OrdinalIgnoreCase));
        }

        filtered = sort switch
        {
            "Name A–Z" => filtered.OrderBy(platform => platform.DisplayName),
            "Installierbar zuerst" => filtered
                .OrderByDescending(platform => platform.IsInstallable)
                .ThenByDescending(platform => platform.Popularity),
            _ => filtered.OrderByDescending(platform => platform.Popularity)
        };

        List<PlatformInfo> results = filtered.ToList();
        PlatformList.ItemsSource = results;
        PlatformList.SelectedItem = selected is not null
            ? results.FirstOrDefault(platform => platform.Platform == selected)
            : results.FirstOrDefault(platform => platform.IsInstallable);
        PlatformResultCountText.Text = results.Count == 1
            ? "1 Serverplattform"
            : $"{results.Count} Serverplattformen";
    }

    private async void SnapshotsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _currentStep == 2)
        {
            await LoadMinecraftVersionsAsync();
        }
    }

    private async void MinecraftVersionCombo_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (!_isLoadingVersions && IsLoaded && SelectedMinecraftVersion is not null)
        {
            await LoadLoaderVersionsAsync();
        }
    }

    private void ServerNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DirectoryPreviewText is not null)
        {
            UpdateDirectoryPreview();
        }
    }

    private void EulaCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (FinishButton is not null)
        {
            FinishButton.IsEnabled = EulaCheckBox.IsChecked == true;
            ValidationText.Text = string.Empty;
        }
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        ValidationText.Text = string.Empty;

        if (_currentStep == 1)
        {
            if (SelectedPlatform is null)
            {
                ValidationText.Text = "Bitte wähle eine Serverplattform aus.";
                return;
            }

            if (!SelectedPlatform.IsInstallable)
            {
                ValidationText.Text =
                    $"{SelectedPlatform.DisplayName} ist kein eigenständig installierbarer Server. " +
                    "Wähle eine grün oder violett markierte Plattform.";
                return;
            }

            ShowStep(2);
            await LoadMinecraftVersionsAsync();
            return;
        }

        if (_currentStep == 2)
        {
            if (_isLoadingVersions)
            {
                ValidationText.Text = "Die Versionsdaten werden noch geladen.";
                return;
            }

            if (SelectedMinecraftVersion is null)
            {
                ValidationText.Text = "Bitte wähle eine Minecraft-Version aus.";
                return;
            }

            if (SelectedLoaderVersion is null)
            {
                ValidationText.Text = "Für diese Kombination wurde keine kompatible Loader-/Build-Version gefunden.";
                return;
            }

            if (SelectedPlatform?.RequiresLocalPackage == true &&
                (LocalPackagePathText.Tag is not string localPath || !File.Exists(localPath)))
            {
                ValidationText.Text = "Bitte wähle die lokale Server-JAR oder das Server-ZIP aus.";
                return;
            }

            ShowStep(3);
            return;
        }

        if (_currentStep == 3)
        {
            if (!TryValidateSettings(out string error))
            {
                ValidationText.Text = error;
                return;
            }

            UpdateSummary();
            ShowStep(4);
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentStep <= 1)
        {
            return;
        }

        _versionLoadCancellation?.Cancel();
        ShowStep(_currentStep - 1);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _versionLoadCancellation?.Cancel();
        DialogResult = false;
    }

    private void FinishButton_Click(object sender, RoutedEventArgs e)
    {
        if (EulaCheckBox.IsChecked != true)
        {
            ValidationText.Text = "Zum Fortfahren musst du die Minecraft EULA ausdrücklich akzeptieren.";
            return;
        }

        if (!TryValidateSettings(out string error) ||
            SelectedPlatform is null ||
            SelectedMinecraftVersion is null ||
            SelectedLoaderVersion is null)
        {
            ValidationText.Text = string.IsNullOrWhiteSpace(error)
                ? "Die Serverdaten sind nicht vollständig."
                : error;
            return;
        }

        string directoryPath = GetUniqueServerDirectory(ServerNameTextBox.Text);
        Directory.CreateDirectory(directoryPath);

        CreatedProfile = new ServerProfile
        {
            Name = ServerNameTextBox.Text.Trim(),
            Platform = SelectedPlatform.Platform,
            MinecraftVersion = SelectedMinecraftVersion.Id,
            LoaderVersion = SelectedLoaderVersion.Version,
            InstallationSourcePath = SelectedPlatform.RequiresLocalPackage
                ? LocalPackagePathText.Tag as string
                : null,
            DirectoryPath = directoryPath,
            MinimumMemoryMb = int.Parse(MinimumMemoryTextBox.Text),
            MaximumMemoryMb = int.Parse(MaximumMemoryTextBox.Text),
            Port = int.Parse(PortTextBox.Text),
            LevelName = LevelNameTextBox.Text.Trim(),
            EulaAccepted = true,
            EulaAcceptedAt = DateTimeOffset.Now,
            SetupStatus = ServerSetupStatus.PendingInstallation
        };

        DialogResult = true;
    }

    private async Task LoadMinecraftVersionsAsync()
    {
        if (SelectedPlatform is null)
        {
            return;
        }

        _versionLoadCancellation?.Cancel();
        _versionLoadCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = _versionLoadCancellation.Token;

        _isLoadingVersions = true;
        SetVersionLoadingState(true, "Minecraft-Versionen werden aus den offiziellen Quellen geladen …");
        MinecraftVersionCombo.ItemsSource = null;
        LoaderVersionCombo.ItemsSource = null;

        try
        {
            IReadOnlyList<MinecraftVersionInfo> versions = await _versionCatalog.GetMinecraftVersionsAsync(
                SelectedPlatform.Platform,
                SnapshotsCheckBox.IsChecked == true,
                cancellationToken);

            MinecraftVersionCombo.ItemsSource = versions;
            MinecraftVersionCombo.SelectedIndex = versions.Count > 0 ? 0 : -1;
            MinecraftVersionHint.Text = versions.Count == 1
                ? "1 kompatible Minecraft-Version gefunden."
                : $"{versions.Count} kompatible Minecraft-Versionen gefunden.";

            if (versions.Count == 0)
            {
                LoaderStatusText.Text = "Für diese Plattform wurden keine Versionen gemeldet.";
                return;
            }

            await LoadLoaderVersionsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A newer selection has replaced this request.
        }
        catch (Exception exception)
        {
            MinecraftVersionHint.Text = "Versionsdaten konnten weder online noch aus dem Cache geladen werden.";
            LoaderStatusText.Text = exception.Message;
        }
        finally
        {
            _isLoadingVersions = false;
            SetVersionLoadingState(false, LoaderStatusText.Text);
        }
    }

    private async Task LoadLoaderVersionsAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedPlatform is null || SelectedMinecraftVersion is null)
        {
            return;
        }

        bool ownsLoadingState = !_isLoadingVersions;
        if (ownsLoadingState)
        {
            _isLoadingVersions = true;
            SetVersionLoadingState(true, "Kompatible Loader-/Build-Versionen werden geladen …");
        }

        try
        {
            IReadOnlyList<LoaderVersionInfo> loaders = await _versionCatalog.GetLoaderVersionsAsync(
                SelectedPlatform.Platform,
                SelectedMinecraftVersion.Id,
                cancellationToken);
            LoaderVersionCombo.ItemsSource = loaders;
            LoaderVersionCombo.SelectedItem = loaders.FirstOrDefault(item => item.IsRecommended)
                                              ?? loaders.FirstOrDefault();
            LoaderLabel.Text = SelectedPlatform.HasSelectableBuild
                ? "Loader-/Build-Version"
                : "Installationsmethode";
            LoaderStatusText.Text = loaders.Count == 0
                ? "Keine kompatible Version gefunden. Wähle eine andere Minecraft-Version."
                : $"{loaders.Count} Auswahlmöglichkeiten – die empfohlene Version ist vorausgewählt.";
        }
        catch (OperationCanceledException)
        {
            // A newer request replaces this one.
        }
        catch (Exception exception)
        {
            LoaderVersionCombo.ItemsSource = null;
            LoaderStatusText.Text = $"Loader-Versionen konnten nicht geladen werden: {exception.Message}";
        }
        finally
        {
            if (ownsLoadingState)
            {
                _isLoadingVersions = false;
                SetVersionLoadingState(false, LoaderStatusText.Text);
            }
        }
    }

    private void SetVersionLoadingState(bool isLoading, string status)
    {
        VersionLoadingBar.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        LoaderStatusText.Text = status;
        NextButton.IsEnabled = !isLoading;
    }

    private bool TryValidateSettings(out string error)
    {
        string name = ServerNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Bitte gib dem Server einen Namen.";
            return false;
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "Der Servername enthält Zeichen, die Windows nicht in Ordnernamen erlaubt.";
            return false;
        }

        if (!int.TryParse(MinimumMemoryTextBox.Text, out int minimumMemory) || minimumMemory < 512)
        {
            error = "Der minimale RAM muss mindestens 512 MB betragen.";
            return false;
        }

        if (!int.TryParse(MaximumMemoryTextBox.Text, out int maximumMemory) || maximumMemory < minimumMemory)
        {
            error = "Der maximale RAM muss mindestens so groß wie der minimale RAM sein.";
            return false;
        }

        if (!int.TryParse(PortTextBox.Text, out int port) || port is < 1 or > 65535)
        {
            error = "Der Port muss zwischen 1 und 65535 liegen.";
            return false;
        }

        string levelName = LevelNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(levelName) || levelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "Bitte gib einen gültigen Weltnamen ein.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private void UpdateDirectoryPreview()
    {
        string safeName = MakeSafeDirectoryName(ServerNameTextBox?.Text ?? "Neuer Server");
        DirectoryPreviewText.Text = Path.Combine(AppPaths.ServersDirectory, safeName);
    }

    private static string GetUniqueServerDirectory(string serverName)
    {
        string safeName = MakeSafeDirectoryName(serverName);
        string path = Path.Combine(AppPaths.ServersDirectory, safeName);
        int suffix = 2;

        while (Directory.Exists(path))
        {
            path = Path.Combine(AppPaths.ServersDirectory, $"{safeName} ({suffix++})");
        }

        return path;
    }

    private static string MakeSafeDirectoryName(string value)
    {
        string trimmed = value.Trim().TrimEnd('.', ' ');
        string safe = string.Concat(trimmed.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        return string.IsNullOrWhiteSpace(safe) ? "Neuer Server" : safe;
    }

    private void UpdateSummary()
    {
        SummaryName.Text = ServerNameTextBox.Text.Trim();
        SummaryPlatform.Text = SelectedPlatform?.DisplayName ?? "–";
        SummaryMinecraft.Text = SelectedMinecraftVersion?.DisplayName ?? "–";
        SummaryLoader.Text = SelectedPlatform?.RequiresLocalPackage == true &&
                             LocalPackagePathText.Tag is string localPath
            ? $"Lokaler Import · {Path.GetFileName(localPath)}"
            : SelectedLoaderVersion?.DisplayName ?? "–";
        SummaryMemory.Text = $"{MinimumMemoryTextBox.Text}–{MaximumMemoryTextBox.Text} MB";
        SummaryNetwork.Text = $"Port {PortTextBox.Text} · Welt {LevelNameTextBox.Text.Trim()}";
    }

    private void ShowStep(int step)
    {
        _currentStep = step;
        StepOneView.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        StepTwoView.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        StepThreeView.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        StepFourView.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;

        BackButton.IsEnabled = step > 1;
        NextButton.Visibility = step < 4 ? Visibility.Visible : Visibility.Collapsed;
        FinishButton.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;
        FinishButton.IsEnabled = step == 4 && EulaCheckBox.IsChecked == true;
        ValidationText.Text = string.Empty;

        Brush active = (Brush)FindResource("AccentBrush");
        Brush inactive = new SolidColorBrush(Color.FromRgb(38, 50, 67));
        StepOneCircle.Background = step == 1 ? active : inactive;
        StepTwoCircle.Background = step == 2 ? active : inactive;
        StepThreeCircle.Background = step == 3 ? active : inactive;
        StepFourCircle.Background = step == 4 ? active : inactive;

        (WizardTitle.Text, WizardSubtitle.Text) = step switch
        {
            1 => ("Welche Plattform möchtest du nutzen?", "Wähle Vanilla, Mods, Plugins oder eine Hybridplattform."),
            2 => ("Welche Version soll installiert werden?", "Die Listen stammen live aus den offiziellen Projektquellen."),
            3 => ("Wie soll dein Server eingerichtet werden?", "Diese Werte können später im Server-Panel geändert werden."),
            4 => ("Alles richtig?", "Prüfe die Angaben und bestätige die Minecraft EULA."),
            _ => ("Server erstellen", string.Empty)
        };
    }
}
