using System.Diagnostics;
using System.IO;
using System.Text.Json;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class GitManager
{
    private readonly SecureDownloadService _downloadService = new();
    private readonly ProcessRunner _processRunner = new();

    public async Task<string> EnsureGitDirectoryAsync(
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken = default)
    {
        string? installedGit = FindOnPath("git.exe");
        if (installedGit is not null)
        {
            return Path.GetDirectoryName(installedGit)!;
        }

        string targetDirectory = Path.Combine(AppPaths.ToolsDirectory, "MinGit");
        string portableGit = Path.Combine(targetDirectory, "cmd", "git.exe");
        if (File.Exists(portableGit))
        {
            return Path.GetDirectoryName(portableGit)!;
        }

        progress.Report(new InstallationProgress(
            InstallationStage.DownloadingServer,
            45,
            "MinGit wird für BuildTools heruntergeladen …",
            IsIndeterminate: true));

        string releaseJson = await _downloadService.GetStringAsync(
            new Uri("https://api.github.com/repos/git-for-windows/git/releases/latest"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(releaseJson);
        JsonElement? asset = document.RootElement.GetProperty("assets")
            .EnumerateArray()
            .FirstOrDefault(item =>
            {
                string name = item.GetProperty("name").GetString() ?? string.Empty;
                return name.StartsWith("MinGit-", StringComparison.OrdinalIgnoreCase)
                       && name.EndsWith("-64-bit.zip", StringComparison.OrdinalIgnoreCase);
            });
        if (asset is null || asset.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException("In der aktuellen Git-for-Windows-Version wurde kein MinGit-Archiv gefunden.");
        }

        Uri url = new(asset.Value.GetProperty("browser_download_url").GetString()
                      ?? throw new InvalidOperationException("MinGit besitzt keine Download-URL."));
        string archivePath = Path.Combine(AppPaths.TemporaryDirectory, $"MinGit-{Guid.NewGuid():N}.zip");
        string extractionDirectory = Path.Combine(AppPaths.TemporaryDirectory, $"MinGit-{Guid.NewGuid():N}");

        try
        {
            await _downloadService.DownloadAsync(url, archivePath, cancellationToken: cancellationToken);
            SecureDownloadService.ExtractZipSafely(archivePath, extractionDirectory);
            if (!File.Exists(Path.Combine(extractionDirectory, "cmd", "git.exe")))
            {
                throw new InvalidDataException("Das MinGit-Archiv enthält keine cmd\\git.exe.");
            }

            if (Directory.Exists(targetDirectory))
            {
                throw new InvalidDataException("Der MinGit-Zielordner existiert, ist aber unvollständig.");
            }

            Directory.Move(extractionDirectory, targetDirectory);
            return Path.GetDirectoryName(portableGit)!;
        }
        finally
        {
            try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            try
            {
                if (Directory.Exists(extractionDirectory)) Directory.Delete(extractionDirectory, recursive: true);
            }
            catch { }
        }
    }

    private static string? FindOnPath(string executable)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return null;

        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), executable))
            .FirstOrDefault(File.Exists);
    }
}
