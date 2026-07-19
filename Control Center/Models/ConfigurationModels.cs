namespace WolfServers.ControlCenter.Models;

public sealed record ServerConfigurationFile(
    string Name,
    string RelativePath,
    string Category,
    long Size,
    DateTimeOffset LastModified)
{
    public string Details => $"{Category} · {FormatSize(Size)}";

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / 1024d / 1024d:0.0} MB"
        : bytes >= 1024 ? $"{bytes / 1024d:0.0} KB" : $"{bytes} B";
}

public sealed record ServerAdministrationEntry(
    string Type,
    string Subject,
    string Detail)
{
    public string DisplayText => string.IsNullOrWhiteSpace(Detail)
        ? $"{Type} · {Subject}"
        : $"{Type} · {Subject} · {Detail}";
}

public sealed record ConfigurationSaveResult(
    string TargetPath,
    string? BackupPath,
    DateTimeOffset SavedAt);
