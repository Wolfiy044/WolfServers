using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed record ProviderArtifact(
    string Id,
    string MinecraftVersion,
    string DisplayVersion,
    string FileName,
    Uri DownloadUrl,
    string? Checksum = null,
    string? ChecksumAlgorithm = null,
    bool IsRecommended = false);

public sealed class ProviderArtifactCatalogService
{
    private static readonly Dictionary<ServerPlatform, IReadOnlyList<ProviderArtifact>> MemoryCache = [];
    private static readonly SemaphoreSlim CacheGate = new(1, 1);
    private readonly SecureDownloadService _downloads = new();

    public async Task<IReadOnlyList<ProviderArtifact>> GetArtifactsAsync(
        ServerPlatform platform,
        CancellationToken cancellationToken = default)
    {
        lock (MemoryCache)
        {
            if (MemoryCache.TryGetValue(platform, out IReadOnlyList<ProviderArtifact>? cached))
            {
                return cached;
            }
        }

        GitHubProviderSpec spec = platform switch
        {
            ServerPlatform.Arclight => new("IzzelAliz", "Arclight"),
            ServerPlatform.CatServer => new("Luohuayu", "CatServer"),
            ServerPlatform.Glowstone => new("GlowstoneMC", "Glowstone"),
            ServerPlatform.Crucible => new("CrucibleMC", "Crucible", IncludePrereleases: true),
            ServerPlatform.Thermos => new("CyberdyneCC", "Thermos"),
            ServerPlatform.Yatopia => new("YatopiaMC", "Yatopia"),
            _ => throw new NotSupportedException($"{platform} besitzt keinen GitHub-Artefaktkatalog.")
        };

        AppPaths.EnsureDirectories();
        string cachePath = Path.Combine(
            AppPaths.CacheDirectory,
            $"github-releases-{platform.ToString().ToLowerInvariant()}.json");
        string json = string.Empty;
        IReadOnlyList<ProviderArtifact>? pageFallback = null;
        await CacheGate.WaitAsync(cancellationToken);
        try
        {
            bool cacheIsFresh = File.Exists(cachePath) &&
                                DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath) < TimeSpan.FromHours(6);
            if (cacheIsFresh)
            {
                json = await File.ReadAllTextAsync(cachePath, cancellationToken);
            }
            else
            {
                try
                {
                    json = await _downloads.GetStringAsync(
                        new Uri($"https://api.github.com/repos/{spec.Owner}/{spec.Repository}/releases?per_page=100"),
                        cancellationToken);
                    string partialPath = cachePath + ".new";
                    await File.WriteAllTextAsync(partialPath, json, cancellationToken);
                    File.Move(partialPath, cachePath, overwrite: true);
                }
                catch
                {
                    if (File.Exists(cachePath))
                    {
                        json = await File.ReadAllTextAsync(cachePath, cancellationToken);
                    }
                    else
                    {
                        pageFallback = await GetArtifactsFromReleasePagesAsync(
                            platform,
                            spec,
                            cancellationToken);
                    }
                }
            }
        }
        finally
        {
            CacheGate.Release();
        }

        if (pageFallback is not null)
        {
            lock (MemoryCache)
            {
                MemoryCache[platform] = pageFallback;
            }
            return pageFallback;
        }
        using JsonDocument document = JsonDocument.Parse(json);
        List<ProviderArtifact> artifacts = [];
        HashSet<string> recommendedVersions = new(StringComparer.OrdinalIgnoreCase);

        foreach (JsonElement release in document.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() ||
                release.GetProperty("prerelease").GetBoolean() && !spec.IncludePrereleases)
            {
                continue;
            }

            string tag = release.GetProperty("tag_name").GetString() ?? "Release";
            foreach (JsonElement asset in release.GetProperty("assets").EnumerateArray())
            {
                string fileName = asset.GetProperty("name").GetString() ?? string.Empty;
                string? minecraftVersion = GetMinecraftVersion(platform, tag, fileName);
                if (minecraftVersion is null || !IsUsableAsset(platform, fileName))
                {
                    continue;
                }

                string? digest = asset.TryGetProperty("digest", out JsonElement digestElement)
                    ? digestElement.GetString()
                    : null;
                string? checksum = digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true
                    ? digest[7..]
                    : null;
                bool recommended = recommendedVersions.Add(minecraftVersion);
                artifacts.Add(new ProviderArtifact(
                    asset.GetProperty("id").ToString(),
                    minecraftVersion,
                    tag,
                    fileName,
                    new Uri(asset.GetProperty("browser_download_url").GetString()!),
                    checksum,
                    checksum is null ? null : "SHA256",
                    recommended));
            }
        }

        lock (MemoryCache)
        {
            MemoryCache[platform] = artifacts;
        }
        return artifacts;
    }

    private async Task<IReadOnlyList<ProviderArtifact>> GetArtifactsFromReleasePagesAsync(
        ServerPlatform platform,
        GitHubProviderSpec spec,
        CancellationToken cancellationToken)
    {
        string atom = await _downloads.GetStringAsync(
            new Uri($"https://github.com/{spec.Owner}/{spec.Repository}/releases.atom"),
            cancellationToken);
        XDocument document = XDocument.Parse(atom);
        XNamespace ns = "http://www.w3.org/2005/Atom";
        List<ProviderArtifact> artifacts = [];
        HashSet<string> recommendedVersions = new(StringComparer.OrdinalIgnoreCase);

        foreach (XElement entry in document.Root?.Elements(ns + "entry") ?? [])
        {
            string title = entry.Element(ns + "title")?.Value ?? "Release";
            string content = entry.Element(ns + "content")?.Value ?? string.Empty;
            if (!spec.IncludePrereleases &&
                (title.Contains("pre-release", StringComparison.OrdinalIgnoreCase) ||
                 content.Contains("pre-release", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string? releaseUrl = entry.Elements(ns + "link")
                .Select(link => link.Attribute("href")?.Value)
                .FirstOrDefault(href => href?.Contains("/releases/tag/", StringComparison.OrdinalIgnoreCase) == true);
            if (releaseUrl is null)
            {
                continue;
            }
            string tag = Uri.UnescapeDataString(releaseUrl.Split("/releases/tag/", 2)[1]);
            string assetsHtml = await _downloads.GetStringAsync(
                new Uri(
                    $"https://github.com/{spec.Owner}/{spec.Repository}/releases/expanded_assets/{Uri.EscapeDataString(tag)}"),
                cancellationToken);
            foreach (Match match in Regex.Matches(
                         assetsHtml,
                         "href=\"(?<path>/[^\"]+/releases/download/[^\"]+)\"",
                         RegexOptions.IgnoreCase))
            {
                string relativeUrl = WebUtility.HtmlDecode(match.Groups["path"].Value);
                Uri downloadUrl = new(new Uri("https://github.com"), relativeUrl);
                string fileName = Uri.UnescapeDataString(
                    downloadUrl.AbsolutePath.Split('/').Last());
                string? minecraftVersion = GetMinecraftVersion(platform, tag, fileName);
                if (minecraftVersion is null || !IsUsableAsset(platform, fileName))
                {
                    continue;
                }

                string id = Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(downloadUrl.AbsoluteUri)))
                    .ToLowerInvariant();
                artifacts.Add(new ProviderArtifact(
                    id,
                    minecraftVersion,
                    title,
                    fileName,
                    downloadUrl,
                    IsRecommended: recommendedVersions.Add(minecraftVersion)));
            }
        }

        if (artifacts.Count == 0)
        {
            throw new InvalidOperationException(
                $"{platform} meldet derzeit keine verwendbaren Release-Dateien.");
        }
        return artifacts;
    }

    public async Task<ProviderArtifact> ResolveAsync(
        ServerPlatform platform,
        string artifactId,
        CancellationToken cancellationToken = default) =>
        (await GetArtifactsAsync(platform, cancellationToken))
        .FirstOrDefault(artifact => artifact.Id == artifactId)
        ?? throw new InvalidOperationException(
            $"Das ausgewählte {platform}-Artefakt ist nicht mehr verfügbar.");

    private static bool IsUsableAsset(ServerPlatform platform, string fileName)
    {
        if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return platform switch
        {
            ServerPlatform.Arclight => fileName.StartsWith("arclight-", StringComparison.OrdinalIgnoreCase),
            ServerPlatform.CatServer => fileName.StartsWith("CatServer-", StringComparison.OrdinalIgnoreCase),
            ServerPlatform.Glowstone => fileName.Equals("glowstone.jar", StringComparison.OrdinalIgnoreCase),
            ServerPlatform.Crucible => fileName.Contains("server", StringComparison.OrdinalIgnoreCase),
            ServerPlatform.Thermos => fileName.Contains("server", StringComparison.OrdinalIgnoreCase),
            ServerPlatform.Yatopia => fileName.Contains("JDK8", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static string? GetMinecraftVersion(
        ServerPlatform platform,
        string releaseTag,
        string fileName)
    {
        if (platform is ServerPlatform.Glowstone)
        {
            return "1.12.2";
        }

        if (platform is ServerPlatform.Crucible or ServerPlatform.Thermos)
        {
            return "1.7.10";
        }

        Match match = Regex.Match(fileName, @"(?<!\d)(?:1\.\d+(?:\.\d+)?|\d{2}\.\d+(?:\.\d+)?)(?!\d)");
        if (match.Success)
        {
            return match.Value;
        }

        if (platform == ServerPlatform.CatServer)
        {
            // The current universal CatServer release is the project's 1.12.2 line.
            return "1.12.2";
        }

        match = Regex.Match(releaseTag, @"(?<!\d)(?:1\.\d+(?:\.\d+)?|\d{2}\.\d+(?:\.\d+)?)(?!\d)");
        return match.Success ? match.Value : null;
    }

    private sealed record GitHubProviderSpec(
        string Owner,
        string Repository,
        bool IncludePrereleases = false);
}
