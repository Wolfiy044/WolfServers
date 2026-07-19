namespace WolfServers.ControlCenter.Models;

public enum ServerContentType
{
    Mod,
    Plugin
}

public enum MarketplaceProvider
{
    Modrinth,
    CurseForge,
    Local
}

public sealed record ContentCapability(
    ServerContentType Type,
    string DisplayName,
    string Loader,
    string RelativeDirectory)
{
    public override string ToString() => DisplayName;
}

public sealed record MarketplaceProject(
    MarketplaceProvider Provider,
    string Id,
    string Slug,
    string Title,
    string Summary,
    string Author,
    long Downloads,
    string? IconUrl,
    string? WebsiteUrl,
    IReadOnlyList<string> GalleryUrls,
    DateTimeOffset? UpdatedAt,
    ServerContentType ContentType)
{
    public string ProviderDisplay => Provider == MarketplaceProvider.Modrinth ? "Modrinth" : "CurseForge";
    public string DownloadsDisplay => Downloads switch
    {
        >= 1_000_000 => $"{Downloads / 1_000_000d:0.0} Mio. Downloads",
        >= 1_000 => $"{Downloads / 1_000d:0.0} Tsd. Downloads",
        _ => $"{Downloads} Downloads"
    };
}

public sealed record MarketplaceDependency(
    string? ProjectId,
    string? VersionId,
    string Type)
{
    public string DisplayText => $"{Type}: {ProjectId ?? VersionId ?? "externe Datei"}";
}

public sealed record MarketplaceVersion(
    MarketplaceProvider Provider,
    string ProjectId,
    string VersionId,
    string Name,
    string VersionNumber,
    IReadOnlyList<string> GameVersions,
    IReadOnlyList<string> Loaders,
    string ReleaseType,
    DateTimeOffset PublishedAt,
    long Downloads,
    string? Changelog,
    IReadOnlyList<MarketplaceDependency> Dependencies,
    string FileName,
    Uri? DownloadUrl,
    string? Sha1,
    long FileSize)
{
    public string DisplayName => $"{VersionNumber} · {ReleaseType} · {PublishedAt:dd.MM.yyyy}";
    public string CompatibilityDisplay =>
        $"Minecraft {string.Join(", ", GameVersions.Take(4))} · {string.Join(", ", Loaders)}";
}

public sealed record MarketplaceProjectDetails(
    MarketplaceProject Project,
    string Description,
    IReadOnlyList<string> GalleryUrls);

public sealed record MarketplaceSearchResult(
    IReadOnlyList<MarketplaceProject> Projects,
    bool FromCache,
    long TotalResults);

public sealed record MarketplaceInstallItem(string ProjectTitle, MarketplaceVersion Version);

public sealed class InstalledContentEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public MarketplaceProvider Provider { get; init; }
    public string ProjectId { get; init; } = string.Empty;
    public string ProjectTitle { get; init; } = string.Empty;
    public string VersionId { get; set; } = string.Empty;
    public string VersionNumber { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public ServerContentType ContentType { get; init; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.Now;
    public string? Sha1 { get; set; }
    public string? SourceUrl { get; set; }

    public string ProviderDisplay => Provider switch
    {
        MarketplaceProvider.Modrinth => "Modrinth",
        MarketplaceProvider.CurseForge => "CurseForge",
        _ => "Lokaler Import"
    };

    public string StatusDisplay => Enabled ? "Aktiv" : "Deaktiviert";
    public string Details => $"{VersionNumber} · {ProviderDisplay} · {StatusDisplay}";
}

public sealed record ContentOperationResult(string Message, string? RecoveryPath = null);
