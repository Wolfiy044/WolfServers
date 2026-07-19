using System.IO;
using System.Text;
using System.Text.Json;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class ServerConfigurationService
{
    private static readonly HashSet<string> RootConfigurationNames = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "server.properties", "bukkit.yml", "spigot.yml", "paper.yml", "purpur.yml",
        "pufferfish.yml", "commands.yml", "permissions.yml", "help.yml", "settings.ini",
        "webadmin.ini", "whitelist.json", "ops.json", "banned-players.json", "banned-ips.json"
    };

    private static readonly HashSet<string> SupportedExtensions = new(
        StringComparer.OrdinalIgnoreCase)
    {
        ".properties", ".yml", ".yaml", ".toml", ".conf", ".json", ".ini"
    };

    public IReadOnlyList<ServerConfigurationFile> Discover(ServerProfile profile)
    {
        string root = GetServerRoot(profile);
        Dictionary<string, ServerConfigurationFile> result = new(StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
        {
            if (RootConfigurationNames.Contains(Path.GetFileName(file)))
            {
                AddFile(root, file, "Server", result);
            }
        }

        AddDirectory(root, Path.Combine(root, "config"), "Modloader", result, recursive: true);
        AddDirectory(root, Path.Combine(root, "mohist-config"), "Mohist", result, recursive: true);
        AddDirectory(root, Path.Combine(root, "magma-config"), "Magma", result, recursive: true);
        AddDirectory(root, Path.Combine(root, "arclight-config"), "Arclight", result, recursive: true);
        AddDirectory(root, Path.Combine(root, "banner-config"), "Banner", result, recursive: true);

        string levelName = string.IsNullOrWhiteSpace(profile.LevelName) ? "world" : profile.LevelName;
        AddDirectory(
            root,
            Path.Combine(root, levelName, "serverconfig"),
            "Welt / Modloader",
            result,
            recursive: false);

        return result.Values
            .OrderBy(file => file.Name.Equals("server.properties", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(file => file.Category)
            .ThenBy(file => file.RelativePath)
            .ToList();
    }

    public async Task<string> ReadTextAsync(
        ServerProfile profile,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        string path = ResolveConfigurationPath(profile, relativePath);
        FileInfo info = new(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Die Konfigurationsdatei wurde nicht gefunden.", path);
        }
        if (info.Length > 5 * 1024 * 1024)
        {
            throw new InvalidDataException("Konfigurationsdateien über 5 MB werden nicht im Editor geöffnet.");
        }

        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            useAsync: true);
        using StreamReader reader = new(stream, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    public async Task<ConfigurationSaveResult> SaveTextAsync(
        ServerProfile profile,
        string relativePath,
        string content,
        CancellationToken cancellationToken = default)
    {
        string path = ResolveConfigurationPath(profile, relativePath);
        ValidateText(path, content);
        string? backup = File.Exists(path) ? await BackupAsync(profile, path, cancellationToken) : null;
        string temporaryPath = path + ".wolfservers.tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(
            temporaryPath,
            content.Replace("\r\n", "\n").Replace("\n", Environment.NewLine),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);
        File.Move(temporaryPath, path, overwrite: true);
        return new ConfigurationSaveResult(path, backup, DateTimeOffset.Now);
    }

    public async Task<IReadOnlyDictionary<string, string>> LoadPropertiesAsync(
        ServerProfile profile,
        CancellationToken cancellationToken = default)
    {
        string content = await ReadTextAsync(profile, "server.properties", cancellationToken);
        return ParseProperties(content);
    }

    public async Task<ConfigurationSaveResult> SavePropertiesAsync(
        ServerProfile profile,
        IReadOnlyDictionary<string, string> updatedValues,
        CancellationToken cancellationToken = default)
    {
        ValidateProperties(updatedValues);
        string existing = await ReadTextAsync(profile, "server.properties", cancellationToken);
        string merged = MergeProperties(existing, updatedValues);
        return await SaveTextAsync(profile, "server.properties", merged, cancellationToken);
    }

    public IReadOnlyList<ServerAdministrationEntry> LoadAdministration(ServerProfile profile)
    {
        string root = GetServerRoot(profile);
        List<ServerAdministrationEntry> entries = [];
        ReadJsonEntries(Path.Combine(root, "whitelist.json"), "Whitelist", entries, "name", "uuid");
        ReadJsonEntries(Path.Combine(root, "ops.json"), "Operator", entries, "name", "level");
        ReadJsonEntries(Path.Combine(root, "banned-players.json"), "Spielerbann", entries, "name", "reason");
        ReadJsonEntries(Path.Combine(root, "banned-ips.json"), "IP-Bann", entries, "ip", "reason");
        return entries.OrderBy(entry => entry.Type).ThenBy(entry => entry.Subject).ToList();
    }

    private static IReadOnlyDictionary<string, string> ParseProperties(string content)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in content.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('!')) continue;
            int separator = line.IndexOf('=');
            if (separator < 0) separator = line.IndexOf(':');
            if (separator <= 0) continue;
            result[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return result;
    }

    private static string MergeProperties(
        string existing,
        IReadOnlyDictionary<string, string> updatedValues)
    {
        HashSet<string> written = new(StringComparer.OrdinalIgnoreCase);
        List<string> output = [];
        foreach (string line in existing.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith('#') || trimmed.StartsWith('!') || !line.Contains('='))
            {
                output.Add(line);
                continue;
            }
            int separator = line.IndexOf('=');
            string key = line[..separator].Trim();
            if (updatedValues.TryGetValue(key, out string? value))
            {
                output.Add($"{key}={EscapeProperty(value)}");
                written.Add(key);
            }
            else
            {
                output.Add(line);
            }
        }

        foreach ((string key, string value) in updatedValues)
        {
            if (!written.Contains(key)) output.Add($"{key}={EscapeProperty(value)}");
        }
        return string.Join(Environment.NewLine, output).TrimEnd() + Environment.NewLine;
    }

    private static void ValidateProperties(IReadOnlyDictionary<string, string> values)
    {
        ValidateInteger(values, "server-port", 1, 65535);
        ValidateInteger(values, "max-players", 1, 100_000);
        ValidateInteger(values, "view-distance", 2, 64);
        ValidateInteger(values, "simulation-distance", 2, 64);
        ValidateInteger(values, "spawn-protection", 0, 1_000_000);
        foreach (string key in new[] { "online-mode", "white-list", "pvp", "enable-command-block" })
        {
            if (values.TryGetValue(key, out string? value) && !bool.TryParse(value, out _))
            {
                throw new InvalidDataException($"{key} muss true oder false sein.");
            }
        }
        ValidateChoice(values, "difficulty", "peaceful", "easy", "normal", "hard");
        ValidateChoice(values, "gamemode", "survival", "creative", "adventure", "spectator");
        if (values.TryGetValue("level-name", out string? levelName) &&
            (string.IsNullOrWhiteSpace(levelName) ||
             levelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
             levelName.Contains(Path.DirectorySeparatorChar) ||
             levelName.Contains(Path.AltDirectorySeparatorChar)))
        {
            throw new InvalidDataException("level-name enthält einen ungültigen Weltnamen.");
        }
        if (values.TryGetValue("motd", out string? motd) && (motd.Contains('\r') || motd.Contains('\n')))
        {
            throw new InvalidDataException("motd darf keinen Zeilenumbruch enthalten.");
        }
    }

    private static void ValidateInteger(
        IReadOnlyDictionary<string, string> values,
        string key,
        int minimum,
        int maximum)
    {
        if (values.TryGetValue(key, out string? value) &&
            (!int.TryParse(value, out int parsed) || parsed < minimum || parsed > maximum))
        {
            throw new InvalidDataException($"{key} muss zwischen {minimum} und {maximum} liegen.");
        }
    }

    private static void ValidateChoice(
        IReadOnlyDictionary<string, string> values,
        string key,
        params string[] choices)
    {
        if (values.TryGetValue(key, out string? value) &&
            !choices.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{key} muss einer dieser Werte sein: {string.Join(", ", choices)}.");
        }
    }

    private static void ValidateText(string path, string content)
    {
        if (content.Length > 5 * 1024 * 1024)
        {
            throw new InvalidDataException("Konfigurationstext darf maximal 5 MB groß sein.");
        }
        if (content.Contains('\0'))
        {
            throw new InvalidDataException("Konfiguration enthält ein ungültiges Nullzeichen.");
        }
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            try { using JsonDocument _ = JsonDocument.Parse(content); }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"JSON ist ungültig: {exception.Message}", exception);
            }
        }
        if (Path.GetFileName(path).Equals("server.properties", StringComparison.OrdinalIgnoreCase))
        {
            ValidateProperties(ParseProperties(content));
        }
    }

    private static async Task<string> BackupAsync(
        ServerProfile profile,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        string relative = Path.GetRelativePath(GetServerRoot(profile), sourcePath);
        string backupPath = Path.Combine(
            AppPaths.BackupsDirectory,
            "Configurations",
            profile.Id.ToString("N"),
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),
            relative);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        await using FileStream source = new(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, useAsync: true);
        await using FileStream destination = new(
            backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, useAsync: true);
        await source.CopyToAsync(destination, cancellationToken);
        return backupPath;
    }

    private static string ResolveConfigurationPath(ServerProfile profile, string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException("Konfigurationspfade müssen relativ zum Serverordner sein.");
        }
        string root = GetServerRoot(profile);
        string path = Path.GetFullPath(Path.Combine(root, relativePath));
        EnsureInside(root, path);
        string extension = Path.GetExtension(path);
        if (!SupportedExtensions.Contains(extension))
        {
            throw new InvalidOperationException($"{extension} wird nicht als Konfigurationsformat unterstützt.");
        }
        return path;
    }

    private static string GetServerRoot(ServerProfile profile)
    {
        string root = Path.GetFullPath(profile.DirectoryPath);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("Der Serverordner wurde nicht gefunden.");
        }
        return root;
    }

    private static void EnsureInside(string root, string path)
    {
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Konfigurationspfad liegt außerhalb des Serverordners.");
        }
    }

    private static void AddDirectory(
        string root,
        string directory,
        string category,
        Dictionary<string, ServerConfigurationFile> result,
        bool recursive)
    {
        if (!Directory.Exists(directory)) return;
        foreach (string file in Directory.EnumerateFiles(
                     directory,
                     "*",
                     recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
        {
            if (SupportedExtensions.Contains(Path.GetExtension(file))) AddFile(root, file, category, result);
        }
    }

    private static void AddFile(
        string root,
        string path,
        string category,
        Dictionary<string, ServerConfigurationFile> result)
    {
        EnsureInside(root, path);
        FileInfo info = new(path);
        if (info.Length > 5 * 1024 * 1024) return;
        string relative = Path.GetRelativePath(root, path);
        result[relative] = new ServerConfigurationFile(
            info.Name,
            relative,
            category,
            info.Length,
            info.LastWriteTimeUtc);
    }

    private static void ReadJsonEntries(
        string path,
        string type,
        List<ServerAdministrationEntry> output,
        string subjectProperty,
        string detailProperty)
    {
        if (!File.Exists(path)) return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                string subject = item.TryGetProperty(subjectProperty, out JsonElement subjectValue)
                    ? subjectValue.ToString()
                    : "Unbekannt";
                string detail = item.TryGetProperty(detailProperty, out JsonElement detailValue)
                    ? detailValue.ToString()
                    : string.Empty;
                output.Add(new ServerAdministrationEntry(type, subject, detail));
            }
        }
        catch
        {
            output.Add(new ServerAdministrationEntry(type, "Dateifehler", Path.GetFileName(path)));
        }
    }

    private static string EscapeProperty(string value) =>
        value.Replace("\r", string.Empty).Replace("\n", "\\n");
}
