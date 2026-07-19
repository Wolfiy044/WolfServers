using System.IO;
using System.Text.Json;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class ServerContentManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly SecureDownloadService _downloadService = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<InstalledContentEntry>> LoadAsync(
        ServerProfile profile,
        ContentCapability capability,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<InstalledContentEntry> entries = await ReadManifestAsync(profile, cancellationToken);
            string directory = ResolveContentDirectory(profile, capability);
            Directory.CreateDirectory(directory);
            bool changed = false;
            HashSet<string> trackedFiles = entries.Select(item => item.FileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string path in Directory.EnumerateFiles(directory, "*.jar", SearchOption.TopDirectoryOnly)
                         .Concat(Directory.EnumerateFiles(directory, "*.jar.disabled", SearchOption.TopDirectoryOnly)))
            {
                string physicalName = Path.GetFileName(path);
                string logicalName = physicalName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                    ? physicalName[..^".disabled".Length]
                    : physicalName;
                if (trackedFiles.Contains(logicalName)) continue;
                entries.Add(new InstalledContentEntry
                {
                    Provider = MarketplaceProvider.Local,
                    ProjectId = "local:" + logicalName,
                    ProjectTitle = Path.GetFileNameWithoutExtension(logicalName),
                    VersionId = "local",
                    VersionNumber = "Lokal",
                    FileName = logicalName,
                    ContentType = capability.Type,
                    Enabled = !physicalName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase),
                    InstalledAt = File.GetCreationTime(path)
                });
                trackedFiles.Add(logicalName);
                changed = true;
            }

            if (changed) await SaveManifestAsync(profile, entries, cancellationToken);
            return entries.Where(item => item.ContentType == capability.Type)
                .OrderBy(item => item.ProjectTitle).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ContentOperationResult> InstallAsync(
        ServerProfile profile,
        ContentCapability capability,
        string projectTitle,
        MarketplaceVersion version,
        IProgress<DownloadTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (version.DownloadUrl is null)
            throw new InvalidDataException("Für diese Version ist keine Downloadadresse verfügbar.");
        if (!ServerContentCompatibility.IsCompatible(version, profile, capability))
            throw new InvalidDataException("Die gewählte Version passt nicht zu Minecraft-Version oder Loader.");
        ValidateJarFileName(version.FileName);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<InstalledContentEntry> entries = await ReadManifestAsync(profile, cancellationToken);
            InstalledContentEntry? previous = entries.FirstOrDefault(item =>
                item.Provider == version.Provider && item.ProjectId.Equals(version.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                item.ContentType == capability.Type);
            string directory = ResolveContentDirectory(profile, capability);
            Directory.CreateDirectory(directory);
            string fileName = GetAvailableFileName(directory, version.FileName, previous?.FileName);
            string temporary = Path.Combine(directory, ".wolfservers-" + Guid.NewGuid().ToString("N") + ".jar");
            try
            {
                await _downloadService.DownloadAsync(
                    version.DownloadUrl, temporary, progress, version.Sha1, "SHA1", cancellationToken);
                SecureDownloadService.ValidateJar(temporary);
            }
            catch
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                throw;
            }

            string? recovery = null;
            if (previous is not null)
            {
                string previousPath = ResolveEntryPath(profile, capability, previous);
                if (File.Exists(previousPath)) recovery = MoveToRecovery(profile, previousPath, "Updates");
                entries.Remove(previous);
            }

            string target = Path.Combine(directory, fileName);
            if (File.Exists(target))
            {
                recovery ??= MoveToRecovery(profile, target, "Ersetzt");
            }
            File.Move(temporary, target);
            entries.Add(new InstalledContentEntry
            {
                Provider = version.Provider,
                ProjectId = version.ProjectId,
                ProjectTitle = projectTitle,
                VersionId = version.VersionId,
                VersionNumber = version.VersionNumber,
                FileName = fileName,
                ContentType = capability.Type,
                Enabled = true,
                InstalledAt = DateTimeOffset.Now,
                Sha1 = version.Sha1,
                SourceUrl = version.DownloadUrl.AbsoluteUri
            });
            await SaveManifestAsync(profile, entries, cancellationToken);
            return new ContentOperationResult($"{projectTitle} {version.VersionNumber} wurde installiert.", recovery);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ContentOperationResult> ImportLocalAsync(
        ServerProfile profile,
        ContentCapability capability,
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Die lokale Datei wurde nicht gefunden.", sourcePath);
        ValidateJarFileName(Path.GetFileName(sourcePath));
        SecureDownloadService.ValidateJar(sourcePath);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<InstalledContentEntry> entries = await ReadManifestAsync(profile, cancellationToken);
            string directory = ResolveContentDirectory(profile, capability);
            Directory.CreateDirectory(directory);
            string fileName = GetAvailableFileName(directory, Path.GetFileName(sourcePath), null);
            string target = Path.Combine(directory, fileName);
            File.Copy(sourcePath, target, overwrite: false);
            entries.Add(new InstalledContentEntry
            {
                Provider = MarketplaceProvider.Local,
                ProjectId = "local:" + Guid.NewGuid().ToString("N"),
                ProjectTitle = Path.GetFileNameWithoutExtension(fileName),
                VersionId = "local",
                VersionNumber = "Lokal",
                FileName = fileName,
                ContentType = capability.Type,
                Enabled = true,
                InstalledAt = DateTimeOffset.Now,
                SourceUrl = sourcePath
            });
            await SaveManifestAsync(profile, entries, cancellationToken);
            return new ContentOperationResult($"{fileName} wurde lokal importiert.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ContentOperationResult> SetEnabledAsync(
        ServerProfile profile,
        ContentCapability capability,
        InstalledContentEntry entry,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<InstalledContentEntry> entries = await ReadManifestAsync(profile, cancellationToken);
            InstalledContentEntry stored = entries.FirstOrDefault(item => item.Id == entry.Id)
                ?? throw new InvalidOperationException("Der Inhalt ist nicht mehr im Manifest vorhanden.");
            if (stored.Enabled == enabled) return new ContentOperationResult("Der Zustand wurde nicht geändert.");

            string current = ResolveEntryPath(profile, capability, stored);
            string destination = enabled ? current[..^".disabled".Length] : current + ".disabled";
            if (!File.Exists(current)) throw new FileNotFoundException("Die Inhaltsdatei wurde nicht gefunden.", current);
            if (File.Exists(destination)) throw new IOException("Am Ziel existiert bereits eine Datei mit diesem Namen.");
            File.Move(current, destination);
            stored.Enabled = enabled;
            await SaveManifestAsync(profile, entries, cancellationToken);
            return new ContentOperationResult(enabled ? "Inhalt wurde aktiviert." : "Inhalt wurde deaktiviert.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ContentOperationResult> RemoveAsync(
        ServerProfile profile,
        ContentCapability capability,
        InstalledContentEntry entry,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<InstalledContentEntry> entries = await ReadManifestAsync(profile, cancellationToken);
            InstalledContentEntry stored = entries.FirstOrDefault(item => item.Id == entry.Id)
                ?? throw new InvalidOperationException("Der Inhalt ist nicht mehr im Manifest vorhanden.");
            string path = ResolveEntryPath(profile, capability, stored);
            string? recovery = File.Exists(path) ? MoveToRecovery(profile, path, "Entfernt") : null;
            entries.Remove(stored);
            await SaveManifestAsync(profile, entries, cancellationToken);
            return new ContentOperationResult("Inhalt wurde entfernt und kann aus der Sicherung wiederhergestellt werden.", recovery);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<List<InstalledContentEntry>> ReadManifestAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string path = ManifestPath(profile);
        if (!File.Exists(path)) return [];
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return await JsonSerializer.DeserializeAsync<List<InstalledContentEntry>>(stream, JsonOptions, cancellationToken) ?? [];
    }

    private static async Task SaveManifestAsync(
        ServerProfile profile,
        IReadOnlyList<InstalledContentEntry> entries,
        CancellationToken cancellationToken)
    {
        string path = ManifestPath(profile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        await using (FileStream stream = File.Create(temporary))
        {
            await JsonSerializer.SerializeAsync(stream, entries, JsonOptions, cancellationToken);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static string ResolveContentDirectory(ServerProfile profile, ContentCapability capability)
    {
        string root = Path.GetFullPath(profile.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(root, capability.RelativeDirectory));
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Der Inhaltsordner liegt außerhalb des Serverordners.");
        return path;
    }

    private static string ResolveEntryPath(
        ServerProfile profile,
        ContentCapability capability,
        InstalledContentEntry entry)
    {
        ValidateJarFileName(entry.FileName);
        string fileName = entry.Enabled ? entry.FileName : entry.FileName + ".disabled";
        return Path.Combine(ResolveContentDirectory(profile, capability), fileName);
    }

    private static string ManifestPath(ServerProfile profile) =>
        Path.Combine(Path.GetFullPath(profile.DirectoryPath), "wolfservers-content.json");

    private static void ValidateJarFileName(string fileName)
    {
        if (!Path.GetFileName(fileName).Equals(fileName, StringComparison.Ordinal) ||
            !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("Mods und Plugins müssen sichere JAR-Dateien sein.");
        }
    }

    private static string GetAvailableFileName(string directory, string preferred, string? replaceable)
    {
        if (preferred.Equals(replaceable, StringComparison.OrdinalIgnoreCase) ||
            (!File.Exists(Path.Combine(directory, preferred)) && !File.Exists(Path.Combine(directory, preferred + ".disabled"))))
            return preferred;
        string stem = Path.GetFileNameWithoutExtension(preferred);
        for (int number = 2; number < 10_000; number++)
        {
            string candidate = $"{stem}-{number}.jar";
            if (!File.Exists(Path.Combine(directory, candidate)) &&
                !File.Exists(Path.Combine(directory, candidate + ".disabled"))) return candidate;
        }
        throw new IOException("Es konnte kein freier Dateiname erzeugt werden.");
    }

    private static string MoveToRecovery(ServerProfile profile, string path, string operation)
    {
        string directory = Path.Combine(
            AppPaths.BackupsDirectory,
            "Content",
            profile.Id.ToString("N"),
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),
            operation);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, Path.GetFileName(path));
        File.Move(path, destination, overwrite: false);
        return destination;
    }
}
