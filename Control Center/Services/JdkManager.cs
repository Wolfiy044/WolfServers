using System.IO;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class JdkManager
{
    private readonly SecureDownloadService _downloadService = new();

    public async Task<string> EnsureJdkAsync(
        int javaMajorVersion,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken = default)
    {
        string targetDirectory = Path.Combine(AppPaths.JdksDirectory, $"Temurin-{javaMajorVersion}");
        string javaExecutable = Path.Combine(targetDirectory, "bin", "java.exe");
        if (File.Exists(javaExecutable))
        {
            progress.Report(new InstallationProgress(
                InstallationStage.ResolvingJava,
                15,
                $"Java {javaMajorVersion} ist bereits installiert.",
                javaExecutable));
            return javaExecutable;
        }

        if (Directory.Exists(targetDirectory))
        {
            throw new InvalidDataException(
                $"Der JDK-Ordner {targetDirectory} existiert, enthält aber keine gültige Java-Installation.");
        }

        string archivePath = Path.Combine(
            AppPaths.TemporaryDirectory,
            $"Temurin-{javaMajorVersion}-{Guid.NewGuid():N}.zip");
        string extractionDirectory = Path.Combine(
            AppPaths.TemporaryDirectory,
            $"JdkExtract-{javaMajorVersion}-{Guid.NewGuid():N}");
        Uri downloadUrl = new(
            $"https://api.adoptium.net/v3/binary/latest/{javaMajorVersion}/ga/windows/x64/jdk/hotspot/normal/eclipse");

        progress.Report(new InstallationProgress(
            InstallationStage.DownloadingJava,
            15,
            $"Temurin JDK {javaMajorVersion} wird heruntergeladen …"));

        Progress<DownloadTransferProgress> downloadProgress = new(value => progress.Report(new InstallationProgress(
            InstallationStage.DownloadingJava,
            15 + value.Percentage * 0.15,
            $"Temurin JDK {javaMajorVersion} wird heruntergeladen …",
            FormatTransfer(value))));

        try
        {
            await _downloadService.DownloadAsync(
                downloadUrl,
                archivePath,
                downloadProgress,
                cancellationToken: cancellationToken);

            progress.Report(new InstallationProgress(
                InstallationStage.InstallingJava,
                31,
                $"Temurin JDK {javaMajorVersion} wird sicher entpackt …",
                IsIndeterminate: true));
            SecureDownloadService.ExtractZipSafely(archivePath, extractionDirectory);

            string? extractedJava = Directory.EnumerateFiles(
                    extractionDirectory,
                    "java.exe",
                    SearchOption.AllDirectories)
                .FirstOrDefault(path => string.Equals(
                    Path.GetFileName(Path.GetDirectoryName(path)),
                    "bin",
                    StringComparison.OrdinalIgnoreCase));
            if (extractedJava is null)
            {
                throw new InvalidDataException("Das JDK-Archiv enthält keine bin\\java.exe.");
            }

            string extractedRoot = Directory.GetParent(Path.GetDirectoryName(extractedJava)!)!.FullName;
            Directory.Move(extractedRoot, targetDirectory);

            if (!File.Exists(javaExecutable))
            {
                throw new InvalidDataException("Java wurde entpackt, aber java.exe wurde nicht gefunden.");
            }

            progress.Report(new InstallationProgress(
                InstallationStage.InstallingJava,
                35,
                $"Temurin JDK {javaMajorVersion} wurde installiert.",
                javaExecutable));
            return javaExecutable;
        }
        finally
        {
            try
            {
                if (File.Exists(archivePath)) File.Delete(archivePath);
            }
            catch { }

            try
            {
                if (Directory.Exists(extractionDirectory))
                    Directory.Delete(extractionDirectory, recursive: true);
            }
            catch { }
        }
    }

    private static string FormatTransfer(DownloadTransferProgress progress) =>
        $"{progress.Percentage:0}% · {FormatBytes(progress.BytesPerSecond)}/s · " +
        $"{FormatBytes(progress.BytesReceived)} / {FormatBytes(progress.TotalBytes ?? 0)}";

    private static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        int unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }

        return $"{bytes:0.0} {units[unit]}";
    }
}
