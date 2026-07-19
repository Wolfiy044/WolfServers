using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class MarketplaceService
{
    private const string ModrinthBase = "https://api.modrinth.com/v2/";
    private const string CurseForgeBase = "https://api.curseforge.com/v1/";
    private static readonly HttpClient HttpClient = CreateHttpClient();

    public async Task<MarketplaceSearchResult> SearchAsync(
        MarketplaceProvider provider,
        string query,
        ServerProfile profile,
        ContentCapability capability,
        string sort,
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        return provider switch
        {
            MarketplaceProvider.Modrinth => await SearchModrinthAsync(
                query, profile, capability, sort, cancellationToken),
            MarketplaceProvider.CurseForge => await SearchCurseForgeAsync(
                query, profile, capability, sort, RequireCurseForgeKey(curseForgeApiKey), cancellationToken),
            _ => throw new NotSupportedException("Der lokale Import besitzt keine Online-Suche.")
        };
    }

    public async Task<MarketplaceProjectDetails> GetProjectDetailsAsync(
        MarketplaceProject project,
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        if (project.Provider == MarketplaceProvider.Modrinth)
        {
            Uri uri = new(ModrinthBase + "project/" + Uri.EscapeDataString(project.Id));
            (string json, _) = await GetJsonWithCacheAsync(uri, "modrinth-project", null, cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            string description = GetString(root, "body") ?? project.Summary;
            IReadOnlyList<string> gallery = root.TryGetProperty("gallery", out JsonElement galleryElement)
                ? galleryElement.EnumerateArray().Select(item => GetString(item, "url"))
                    .Where(url => !string.IsNullOrWhiteSpace(url)).Cast<string>().ToList()
                : project.GalleryUrls;
            return new MarketplaceProjectDetails(project, description, gallery);
        }

        string key = RequireCurseForgeKey(curseForgeApiKey);
        Uri curseUri = new(CurseForgeBase + "mods/" + Uri.EscapeDataString(project.Id));
        Uri descriptionUri = new(CurseForgeBase + "mods/" + Uri.EscapeDataString(project.Id) + "/description");
        Task<(string Json, bool FromCache)> projectTask =
            GetJsonWithCacheAsync(curseUri, "curse-project", key, cancellationToken);
        Task<(string Json, bool FromCache)> descriptionTask =
            GetJsonWithCacheAsync(descriptionUri, "curse-description", key, cancellationToken);
        await Task.WhenAll(projectTask, descriptionTask);
        (string curseJson, _) = await projectTask;
        (string descriptionJson, _) = await descriptionTask;
        using JsonDocument curseDocument = JsonDocument.Parse(curseJson);
        using JsonDocument descriptionDocument = JsonDocument.Parse(descriptionJson);
        JsonElement data = curseDocument.RootElement.GetProperty("data");
        IReadOnlyList<string> screenshots = data.TryGetProperty("screenshots", out JsonElement shots)
            ? shots.EnumerateArray().Select(item => GetString(item, "url"))
                .Where(url => !string.IsNullOrWhiteSpace(url)).Cast<string>().ToList()
            : project.GalleryUrls;
        string fullDescription = descriptionDocument.RootElement.TryGetProperty("data", out JsonElement descriptionData)
            ? descriptionData.GetString() ?? GetString(data, "summary") ?? project.Summary
            : GetString(data, "summary") ?? project.Summary;
        return new MarketplaceProjectDetails(project, fullDescription, screenshots);
    }

    public async Task<IReadOnlyList<MarketplaceVersion>> GetVersionsAsync(
        MarketplaceProvider provider,
        string projectId,
        ServerProfile profile,
        ContentCapability capability,
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        return provider switch
        {
            MarketplaceProvider.Modrinth => await GetModrinthVersionsAsync(
                projectId, profile, capability, cancellationToken),
            MarketplaceProvider.CurseForge => await GetCurseForgeVersionsAsync(
                projectId, profile, capability, RequireCurseForgeKey(curseForgeApiKey), cancellationToken),
            _ => []
        };
    }

    public async Task<string> GetChangelogAsync(
        MarketplaceVersion version,
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(version.Changelog)) return version.Changelog;
        if (version.Provider != MarketplaceProvider.CurseForge) return "Kein Changelog veröffentlicht.";

        string key = RequireCurseForgeKey(curseForgeApiKey);
        Uri uri = new(CurseForgeBase + $"mods/{Uri.EscapeDataString(version.ProjectId)}/files/{Uri.EscapeDataString(version.VersionId)}/changelog");
        (string json, _) = await GetJsonWithCacheAsync(uri, "curse-changelog", key, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        string html = document.RootElement.TryGetProperty("data", out JsonElement data)
            ? data.GetString() ?? string.Empty
            : string.Empty;
        return html;
    }

    public async Task TestCurseForgeApiKeyAsync(
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        string key = RequireCurseForgeKey(curseForgeApiKey);
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(CurseForgeBase + "games/432"));
        request.Headers.TryAddWithoutValidation("x-api-key", key);
        using HttpResponseMessage response = await HttpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Der CurseForge-API-Schlüssel wurde abgelehnt.");
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<MarketplaceInstallItem>> ResolveInstallPlanAsync(
        string rootProjectTitle,
        MarketplaceVersion rootVersion,
        ServerProfile profile,
        ContentCapability capability,
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        List<MarketplaceInstallItem> plan = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);

        async Task VisitAsync(string title, MarketplaceVersion version, int depth)
        {
            if (depth > 12) throw new InvalidDataException("Die Abhängigkeitskette ist ungewöhnlich tief.");
            string identity = $"{version.Provider}:{version.VersionId}";
            if (!visited.Add(identity)) return;

            foreach (MarketplaceDependency dependency in version.Dependencies.Where(item =>
                         item.Type.Equals("required", StringComparison.OrdinalIgnoreCase)))
            {
                MarketplaceVersion? dependencyVersion = null;
                if (version.Provider == MarketplaceProvider.Modrinth && !string.IsNullOrWhiteSpace(dependency.VersionId))
                {
                    dependencyVersion = await GetModrinthVersionAsync(dependency.VersionId, cancellationToken);
                }
                else if (!string.IsNullOrWhiteSpace(dependency.ProjectId))
                {
                    IReadOnlyList<MarketplaceVersion> candidates = await GetVersionsAsync(
                        version.Provider, dependency.ProjectId, profile, capability, curseForgeApiKey, cancellationToken);
                    dependencyVersion = candidates.FirstOrDefault(candidate =>
                        ServerContentCompatibility.IsCompatible(candidate, profile, capability));
                }

                if (dependencyVersion is null)
                {
                    throw new InvalidDataException(
                        $"Erforderliche Abhängigkeit {dependency.ProjectId ?? dependency.VersionId} besitzt keine kompatible Version.");
                }
                await VisitAsync(dependency.ProjectId ?? "Abhängigkeit", dependencyVersion, depth + 1);
            }
            plan.Add(new MarketplaceInstallItem(title, version));
        }

        await VisitAsync(rootProjectTitle, rootVersion, 0);
        return plan;
    }

    public async Task<MarketplaceVersion> ResolveDownloadUrlAsync(
        MarketplaceVersion version,
        string? curseForgeApiKey,
        CancellationToken cancellationToken = default)
    {
        if (version.DownloadUrl is not null) return version;
        if (version.Provider != MarketplaceProvider.CurseForge)
            throw new InvalidDataException("Diese Version besitzt keine Downloadadresse.");

        string key = RequireCurseForgeKey(curseForgeApiKey);
        Uri uri = new(CurseForgeBase + $"mods/{Uri.EscapeDataString(version.ProjectId)}/files/{Uri.EscapeDataString(version.VersionId)}/download-url");
        (string json, _) = await GetJsonWithCacheAsync(uri, "curse-download", key, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        string? url = document.RootElement.TryGetProperty("data", out JsonElement data) ? data.GetString() : null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? downloadUrl))
            throw new InvalidDataException("CurseForge erlaubt für diese Datei keinen direkten Download.");
        return version with { DownloadUrl = downloadUrl };
    }

    private static async Task<MarketplaceSearchResult> SearchModrinthAsync(
        string query,
        ServerProfile profile,
        ContentCapability capability,
        string sort,
        CancellationToken cancellationToken)
    {
        string projectType = capability.Type == ServerContentType.Mod ? "mod" : "plugin";
        string facets = JsonSerializer.Serialize(new[]
        {
            new[] { $"all_project_types:{projectType}" },
            new[] { $"versions:{profile.MinecraftVersion}" },
            new[] { $"categories:{capability.Loader}" },
            new[] { "server_side:required", "server_side:optional", "server_side:unknown" }
        });
        string index = sort switch { "Downloads" => "downloads", "Aktualisiert" => "updated", _ => "relevance" };
        Uri uri = new(ModrinthBase + "search?query=" + Uri.EscapeDataString(query) +
            "&facets=" + Uri.EscapeDataString(facets) + "&index=" + index + "&limit=40");
        (string json, bool cache) = await GetJsonWithCacheAsync(uri, "modrinth-search", null, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        List<MarketplaceProject> projects = [];
        foreach (JsonElement hit in root.GetProperty("hits").EnumerateArray())
        {
            string id = GetString(hit, "project_id") ?? string.Empty;
            string slug = GetString(hit, "slug") ?? id;
            IReadOnlyList<string> gallery = GetStrings(hit, "gallery");
            projects.Add(new MarketplaceProject(
                MarketplaceProvider.Modrinth,
                id,
                slug,
                GetString(hit, "title") ?? slug,
                GetString(hit, "description") ?? string.Empty,
                GetString(hit, "author") ?? "Unbekannt",
                GetInt64(hit, "downloads"),
                GetString(hit, "icon_url"),
                $"https://modrinth.com/{projectType}/{slug}",
                gallery,
                GetDate(hit, "date_modified"),
                capability.Type));
        }
        return new MarketplaceSearchResult(projects, cache, GetInt64(root, "total_hits"));
    }

    private static async Task<MarketplaceSearchResult> SearchCurseForgeAsync(
        string query,
        ServerProfile profile,
        ContentCapability capability,
        string sort,
        string apiKey,
        CancellationToken cancellationToken)
    {
        int classId = capability.Type == ServerContentType.Mod ? 6 : 5;
        int sortField = sort switch { "Aktualisiert" => 3, "Downloads" => 6, _ => 2 };
        StringBuilder url = new(CurseForgeBase + "mods/search?gameId=432");
        url.Append("&classId=").Append(classId);
        url.Append("&gameVersion=").Append(Uri.EscapeDataString(profile.MinecraftVersion));
        url.Append("&searchFilter=").Append(Uri.EscapeDataString(query));
        url.Append("&sortField=").Append(sortField).Append("&sortOrder=desc&pageSize=40");
        if (capability.Type == ServerContentType.Mod && CurseLoaderType(capability.Loader) is int loader)
            url.Append("&modLoaderType=").Append(loader);

        (string json, bool cache) = await GetJsonWithCacheAsync(new Uri(url.ToString()), "curse-search", apiKey, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        List<MarketplaceProject> projects = [];
        foreach (JsonElement item in root.GetProperty("data").EnumerateArray())
        {
            string id = GetInt64(item, "id").ToString();
            string slug = GetString(item, "slug") ?? id;
            string author = item.TryGetProperty("authors", out JsonElement authors) && authors.GetArrayLength() > 0
                ? GetString(authors[0], "name") ?? "Unbekannt"
                : "Unbekannt";
            string? icon = item.TryGetProperty("logo", out JsonElement logo) ? GetString(logo, "url") : null;
            IReadOnlyList<string> gallery = item.TryGetProperty("screenshots", out JsonElement shots)
                ? shots.EnumerateArray().Select(shot => GetString(shot, "url"))
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().ToList()
                : [];
            projects.Add(new MarketplaceProject(
                MarketplaceProvider.CurseForge, id, slug,
                GetString(item, "name") ?? slug,
                GetString(item, "summary") ?? string.Empty,
                author,
                GetInt64(item, "downloadCount"),
                icon,
                $"https://www.curseforge.com/minecraft/{(classId == 5 ? "bukkit-plugins" : "mc-mods")}/{slug}",
                gallery,
                GetDate(item, "dateModified"),
                capability.Type));
        }
        long total = root.TryGetProperty("pagination", out JsonElement pagination)
            ? GetInt64(pagination, "totalCount") : projects.Count;
        return new MarketplaceSearchResult(projects, cache, total);
    }

    private static async Task<IReadOnlyList<MarketplaceVersion>> GetModrinthVersionsAsync(
        string projectId,
        ServerProfile profile,
        ContentCapability capability,
        CancellationToken cancellationToken)
    {
        string loaders = JsonSerializer.Serialize(new[] { capability.Loader });
        string games = JsonSerializer.Serialize(new[] { profile.MinecraftVersion });
        Uri uri = new(ModrinthBase + $"project/{Uri.EscapeDataString(projectId)}/version?loaders=" +
            Uri.EscapeDataString(loaders) + "&game_versions=" + Uri.EscapeDataString(games));
        (string json, _) = await GetJsonWithCacheAsync(uri, "modrinth-versions", null, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(ParseModrinthVersion).ToList();
    }

    private static async Task<MarketplaceVersion> GetModrinthVersionAsync(
        string versionId,
        CancellationToken cancellationToken)
    {
        Uri uri = new(ModrinthBase + "version/" + Uri.EscapeDataString(versionId));
        (string json, _) = await GetJsonWithCacheAsync(uri, "modrinth-version", null, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        return ParseModrinthVersion(document.RootElement);
    }

    private static MarketplaceVersion ParseModrinthVersion(JsonElement item)
    {
        JsonElement file = item.GetProperty("files").EnumerateArray().FirstOrDefault(value =>
            value.TryGetProperty("primary", out JsonElement primary) && primary.GetBoolean());
        if (file.ValueKind == JsonValueKind.Undefined) file = item.GetProperty("files")[0];
        string? sha1 = file.TryGetProperty("hashes", out JsonElement hashes) ? GetString(hashes, "sha1") : null;
        List<MarketplaceDependency> dependencies = [];
        if (item.TryGetProperty("dependencies", out JsonElement dependencyArray))
        {
            dependencies.AddRange(dependencyArray.EnumerateArray().Select(dependency => new MarketplaceDependency(
                GetString(dependency, "project_id"),
                GetString(dependency, "version_id"),
                GetString(dependency, "dependency_type") ?? "optional")));
        }
        return new MarketplaceVersion(
            MarketplaceProvider.Modrinth,
            GetString(item, "project_id") ?? string.Empty,
            GetString(item, "id") ?? string.Empty,
            GetString(item, "name") ?? GetString(item, "version_number") ?? "Version",
            GetString(item, "version_number") ?? "Unbekannt",
            GetStrings(item, "game_versions"),
            GetStrings(item, "loaders"),
            GetString(item, "version_type") ?? "release",
            GetDate(item, "date_published") ?? DateTimeOffset.MinValue,
            GetInt64(item, "downloads"),
            GetString(item, "changelog"),
            dependencies,
            GetString(file, "filename") ?? "download.jar",
            Uri.TryCreate(GetString(file, "url"), UriKind.Absolute, out Uri? uri) ? uri : null,
            sha1,
            GetInt64(file, "size"));
    }

    private static async Task<IReadOnlyList<MarketplaceVersion>> GetCurseForgeVersionsAsync(
        string projectId,
        ServerProfile profile,
        ContentCapability capability,
        string apiKey,
        CancellationToken cancellationToken)
    {
        StringBuilder url = new(CurseForgeBase + $"mods/{Uri.EscapeDataString(projectId)}/files?gameVersion=" +
            Uri.EscapeDataString(profile.MinecraftVersion) + "&pageSize=50");
        if (capability.Type == ServerContentType.Mod && CurseLoaderType(capability.Loader) is int loader)
            url.Append("&modLoaderType=").Append(loader);
        (string json, _) = await GetJsonWithCacheAsync(new Uri(url.ToString()), "curse-versions", apiKey, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("data").EnumerateArray()
            .Select(item => ParseCurseForgeVersion(item, projectId, capability.Loader)).ToList();
    }

    private static MarketplaceVersion ParseCurseForgeVersion(JsonElement item, string projectId, string fallbackLoader)
    {
        List<MarketplaceDependency> dependencies = [];
        if (item.TryGetProperty("dependencies", out JsonElement dependencyArray))
        {
            foreach (JsonElement dependency in dependencyArray.EnumerateArray())
            {
                int relation = (int)GetInt64(dependency, "relationType");
                dependencies.Add(new MarketplaceDependency(
                    GetInt64(dependency, "modId").ToString(), null,
                    relation == 3 ? "required" : relation == 2 ? "optional" : "embedded"));
            }
        }
        string? sha1 = null;
        if (item.TryGetProperty("hashes", out JsonElement hashes))
        {
            JsonElement hash = hashes.EnumerateArray().FirstOrDefault(value => GetInt64(value, "algo") == 1);
            if (hash.ValueKind != JsonValueKind.Undefined) sha1 = GetString(hash, "value");
        }
        int release = (int)GetInt64(item, "releaseType");
        return new MarketplaceVersion(
            MarketplaceProvider.CurseForge,
            projectId,
            GetInt64(item, "id").ToString(),
            GetString(item, "displayName") ?? GetString(item, "fileName") ?? "Version",
            GetString(item, "displayName") ?? GetInt64(item, "id").ToString(),
            GetStrings(item, "gameVersions").Where(value => Regex.IsMatch(value, "^[0-9]")).ToList(),
            [fallbackLoader],
            release == 1 ? "release" : release == 2 ? "beta" : "alpha",
            GetDate(item, "fileDate") ?? DateTimeOffset.MinValue,
            GetInt64(item, "downloadCount"),
            null,
            dependencies,
            GetString(item, "fileName") ?? "download.jar",
            Uri.TryCreate(GetString(item, "downloadUrl"), UriKind.Absolute, out Uri? uri) ? uri : null,
            sha1,
            GetInt64(item, "fileLength"));
    }

    private static async Task<(string Json, bool FromCache)> GetJsonWithCacheAsync(
        Uri uri,
        string area,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        string cacheDirectory = Path.Combine(AppPaths.CacheDirectory, "Marketplace", area);
        Directory.CreateDirectory(cacheDirectory);
        string cachePath = Path.Combine(cacheDirectory, Hash(uri.AbsoluteUri) + ".json");
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(apiKey)) request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            using HttpResponseMessage response = await HttpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument _ = JsonDocument.Parse(json);
            string temporary = cachePath + ".tmp";
            await File.WriteAllTextAsync(temporary, json, cancellationToken);
            File.Move(temporary, cachePath, overwrite: true);
            return (json, false);
        }
        catch when (File.Exists(cachePath))
        {
            return (await File.ReadAllTextAsync(cachePath, cancellationToken), true);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "WolfServers-ControlCenter/0.6 (local Minecraft server manager; contact: local-user)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    private static string RequireCurseForgeKey(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? throw new InvalidOperationException(
                "CurseForge benötigt einen API-Schlüssel. Er wird nur für diese Programmsitzung verwendet.")
            : key.Trim();

    private static int? CurseLoaderType(string loader) => loader.ToLowerInvariant() switch
    {
        "forge" => 1,
        "fabric" => 4,
        "quilt" => 5,
        "neoforge" => 6,
        _ => null
    };

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString() : null;

    private static long GetInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetInt64(out long number) ? number : 0;

    private static DateTimeOffset? GetDate(JsonElement element, string name) =>
        DateTimeOffset.TryParse(GetString(element, name), out DateTimeOffset date) ? date : null;

    private static IReadOnlyList<string> GetStrings(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(value => value.ToString()).ToList()
            : [];
}
