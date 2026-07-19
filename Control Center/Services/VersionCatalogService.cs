using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Xml.Linq;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class VersionCatalogService
{
    private static readonly HttpClient HttpClient = CreateHttpClient();
    private readonly ProviderArtifactCatalogService _providerArtifacts = new();

    private static HttpClient CreateHttpClient()
    {
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "WolfServers-ControlCenter/0.2 (local Windows server manager)");
        return client;
    }

    public async Task<IReadOnlyList<MinecraftVersionInfo>> GetMinecraftVersionsAsync(
        ServerPlatform platform,
        bool includeSnapshots,
        CancellationToken cancellationToken = default)
    {
        string json = await GetTextWithCacheAsync(
            "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json",
            "mojang-version-manifest.json",
            cancellationToken);

        using JsonDocument document = JsonDocument.Parse(json);
        List<MinecraftVersionInfo> versions = [];

        foreach (JsonElement item in document.RootElement.GetProperty("versions").EnumerateArray())
        {
            string type = item.GetProperty("type").GetString() ?? "unknown";
            if (!includeSnapshots && type != "release")
            {
                continue;
            }

            versions.Add(new MinecraftVersionInfo(
                item.GetProperty("id").GetString() ?? string.Empty,
                type,
                item.GetProperty("releaseTime").GetDateTimeOffset()));
        }

        HashSet<string>? supportedVersions = await GetSupportedVersionFilterAsync(
            platform,
            cancellationToken);

        if (supportedVersions is not null)
        {
            versions = versions.Where(version => supportedVersions.Contains(version.Id)).ToList();
        }

        return versions;
    }

    public async Task<IReadOnlyList<LoaderVersionInfo>> GetLoaderVersionsAsync(
        ServerPlatform platform,
        string minecraftVersion,
        CancellationToken cancellationToken = default)
    {
        return platform switch
        {
            ServerPlatform.Vanilla =>
                [new LoaderVersionInfo("Automatisch", true)],
            ServerPlatform.Spigot or ServerPlatform.Bukkit =>
                [new LoaderVersionInfo("BuildTools – automatisch", true)],
            ServerPlatform.Fabric => await GetFabricVersionsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.LegacyFabric => await GetLegacyFabricVersionsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.Quilt => await GetQuiltVersionsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.Forge => await GetForgeVersionsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.NeoForge => await GetNeoForgeVersionsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.Paper => await GetPaperMcBuildsAsync("paper", minecraftVersion, cancellationToken),
            ServerPlatform.Folia => await GetPaperMcBuildsAsync("folia", minecraftVersion, cancellationToken),
            ServerPlatform.Purpur => await GetPurpurBuildsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.Pufferfish => await GetPufferfishBuildsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.Magma => await GetMagmaBuildsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.PufferfishPlus or ServerPlatform.Airplane or ServerPlatform.Tuinity or
                ServerPlatform.Banner or ServerPlatform.KCauldron or ServerPlatform.Cauldron or
                ServerPlatform.McpcPlus or ServerPlatform.TekkitClassic or ServerPlatform.BukkitForge =>
                [new LoaderVersionInfo("local-package", true, "JAR/ZIP", "Lokales Serverpaket")],
            ServerPlatform.Cardboard => await GetCardboardBuildsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.SpongeForge => await GetSpongeBuildsAsync("spongeforge", minecraftVersion, cancellationToken),
            ServerPlatform.SpongeVanilla => await GetSpongeVanillaBuildsAsync(minecraftVersion, cancellationToken),
            ServerPlatform.Cuberite =>
                [new LoaderVersionInfo("1.7EOL-windows-x64", true, "Windows x64", "Offizielles archiviertes Binary")],
            ServerPlatform.Arclight or ServerPlatform.CatServer or ServerPlatform.Glowstone or
                ServerPlatform.Crucible or ServerPlatform.Thermos or ServerPlatform.Yatopia =>
                await GetProviderArtifactBuildsAsync(platform, minecraftVersion, cancellationToken),
            ServerPlatform.Mohist => await GetMohistBuildsAsync(minecraftVersion, cancellationToken),
            _ => []
        };
    }

    public async Task<MinecraftServerMetadata> GetMinecraftServerMetadataAsync(
        string minecraftVersion,
        CancellationToken cancellationToken = default)
    {
        string manifestJson = await GetTextWithCacheAsync(
            "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json",
            "mojang-version-manifest.json",
            cancellationToken);
        using JsonDocument manifest = JsonDocument.Parse(manifestJson);
        JsonElement? match = manifest.RootElement.GetProperty("versions")
            .EnumerateArray()
            .FirstOrDefault(item => string.Equals(
                item.GetProperty("id").GetString(),
                minecraftVersion,
                StringComparison.OrdinalIgnoreCase));

        if (match is null || match.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException($"Minecraft {minecraftVersion} wurde im Mojang-Manifest nicht gefunden.");
        }

        string metadataUrl = match.Value.GetProperty("url").GetString()
                             ?? throw new InvalidOperationException("Das Mojang-Manifest enthält keine Detail-URL.");
        string metadataJson = await GetTextWithCacheAsync(
            metadataUrl,
            $"mojang-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument metadata = JsonDocument.Parse(metadataJson);
        JsonElement root = metadata.RootElement;
        JsonElement server = root.GetProperty("downloads").GetProperty("server");
        int javaMajor = root.TryGetProperty("javaVersion", out JsonElement javaVersion)
            ? javaVersion.GetProperty("majorVersion").GetInt32()
            : GetLegacyJavaMajorVersion(minecraftVersion);

        return new MinecraftServerMetadata(
            minecraftVersion,
            javaMajor,
            new Uri(server.GetProperty("url").GetString()
                    ?? throw new InvalidOperationException("Mojang meldet keine Server-Download-URL.")),
            server.GetProperty("sha1").GetString()
            ?? throw new InvalidOperationException("Mojang meldet keine Server-Prüfsumme."));
    }

    private async Task<HashSet<string>?> GetSupportedVersionFilterAsync(
        ServerPlatform platform,
        CancellationToken cancellationToken)
    {
        if (platform is ServerPlatform.Arclight or ServerPlatform.CatServer or
            ServerPlatform.Glowstone or ServerPlatform.Crucible or
            ServerPlatform.Thermos or ServerPlatform.Yatopia)
        {
            return (await _providerArtifacts.GetArtifactsAsync(platform, cancellationToken))
                .Select(artifact => artifact.MinecraftVersion)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.Pufferfish)
        {
            return await GetPufferfishSupportedVersionsAsync(cancellationToken);
        }

        if (platform == ServerPlatform.Magma)
        {
            string json = await GetTextWithCacheAsync(
                "https://magmafoundation.org/api/versions?limit=0",
                "magma-versions.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("versions").EnumerateArray()
                .Select(GetMagmaMinecraftVersion)
                .Where(version => version is not null)
                .Select(version => version!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.Banner)
        {
            string json = await GetTextWithCacheAsync(
                "https://mohistmc.com/api/v2/projects/banner",
                "banner-project.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("versions").EnumerateArray()
                .Select(version => version.GetString() ?? string.Empty)
                .Where(version => !string.IsNullOrWhiteSpace(version) && !version.Contains("hack", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.PufferfishPlus)
        {
            return await GetPufferfishSupportedVersionsAsync(cancellationToken);
        }

        if (platform is ServerPlatform.Airplane or ServerPlatform.Tuinity)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1.16.5", "1.17", "1.17.1"
            };
        }

        if (platform is ServerPlatform.KCauldron or ServerPlatform.Cauldron)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "1.7.10" };
        }

        if (platform == ServerPlatform.McpcPlus)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1.4.7", "1.5.2", "1.6.2", "1.6.4"
            };
        }

        if (platform == ServerPlatform.BukkitForge)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1.3.2", "1.4.2", "1.4.5", "1.4.6", "1.4.7", "1.5.1", "1.5.2", "1.6.2", "1.6.4"
            };
        }

        if (platform == ServerPlatform.TekkitClassic)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "1.2.5" };
        }

        if (platform == ServerPlatform.LegacyFabric)
        {
            string json = await GetTextWithCacheAsync(
                "https://meta.legacyfabric.net/v2/versions/game",
                "legacy-fabric-games.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateArray()
                .Where(version => version.GetProperty("stable").GetBoolean())
                .Select(version => version.GetProperty("version").GetString() ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform is ServerPlatform.SpongeForge or ServerPlatform.SpongeVanilla)
        {
            string artifact = platform == ServerPlatform.SpongeForge
                ? "spongeforge"
                : "spongevanilla";
            return (await GetSpongeMetadataVersionsAsync(artifact, cancellationToken))
                .Select(GetMinecraftPrefix)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.Cardboard)
        {
            string json = await GetTextWithCacheAsync(
                "https://api.modrinth.com/v2/project/cardboard",
                "modrinth-cardboard-project.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("game_versions").EnumerateArray()
                .Select(version => version.GetString() ?? string.Empty)
                .Where(version => !string.IsNullOrWhiteSpace(version))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.Cuberite)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1.7.2", "1.7.3", "1.7.4", "1.7.5", "1.7.6", "1.7.7", "1.7.8", "1.7.9", "1.7.10",
                "1.8", "1.8.1", "1.8.2", "1.8.3", "1.8.4", "1.8.5", "1.8.6", "1.8.7", "1.8.8", "1.8.9",
                "1.9", "1.9.1", "1.9.2", "1.9.3", "1.9.4"
            };
        }

        if (platform is ServerPlatform.Paper or ServerPlatform.Folia)
        {
            string project = platform == ServerPlatform.Folia ? "folia" : "paper";
            string json = await GetTextWithCacheAsync(
                $"https://fill.papermc.io/v3/projects/{project}",
                $"{project}-project.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            HashSet<string> result = [];
            foreach (JsonProperty group in document.RootElement.GetProperty("versions").EnumerateObject())
            {
                foreach (JsonElement version in group.Value.EnumerateArray())
                {
                    result.Add(version.GetString() ?? string.Empty);
                }
            }

            return result;
        }

        if (platform == ServerPlatform.Purpur)
        {
            string json = await GetTextWithCacheAsync(
                "https://api.purpurmc.org/v2/purpur/",
                "purpur-project.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("versions")
                .EnumerateArray()
                .Select(version => version.GetString() ?? string.Empty)
                .Where(version => !string.IsNullOrWhiteSpace(version))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.Mohist)
        {
            string json = await GetTextWithCacheAsync(
                "https://mohistmc.com/api/v2/projects/mohist",
                "mohist-project.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            List<string> advertisedVersions = document.RootElement.GetProperty("versions")
                .EnumerateArray()
                .Select(version => version.GetString() ?? string.Empty)
                .Where(version => !string.IsNullOrWhiteSpace(version))
                .ToList();

            Task<(string Version, bool HasBuilds)>[] checks = advertisedVersions
                .Select(async version =>
                {
                    string buildsJson = await GetTextWithCacheAsync(
                        $"https://mohistmc.com/api/v2/projects/mohist/{Uri.EscapeDataString(version)}/builds",
                        $"mohist-{SafeCacheName(version)}.json",
                        cancellationToken);
                    using JsonDocument buildsDocument = JsonDocument.Parse(buildsJson);
                    bool hasBuilds = buildsDocument.RootElement.TryGetProperty("builds", out JsonElement builds)
                                     && builds.GetArrayLength() > 0;
                    return (version, hasBuilds);
                })
                .ToArray();

            (string Version, bool HasBuilds)[] checkedVersions = await Task.WhenAll(checks);
            return checkedVersions
                .Where(item => item.HasBuilds)
                .Select(item => item.Version)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.Forge)
        {
            string json = await GetTextWithCacheAsync(
                "https://files.minecraftforge.net/net/minecraftforge/forge/maven-metadata.json",
                "forge-maven-metadata.json",
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateObject()
                .Select(property => property.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (platform == ServerPlatform.NeoForge)
        {
            string xml = await GetTextWithCacheAsync(
                "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml",
                "neoforge-maven-metadata.xml",
                cancellationToken);
            XDocument document = XDocument.Parse(xml);
            HashSet<string> supported = new(StringComparer.OrdinalIgnoreCase);

            foreach (string version in document.Descendants("version").Select(element => element.Value))
            {
                string numeric = version.Split('-', 2)[0];
                string[] parts = numeric.Split('.');
                if (parts.Length < 2 || !int.TryParse(parts[0], out int major))
                {
                    continue;
                }

                if (major is >= 20 and < 26)
                {
                    supported.Add($"1.{parts[0]}.{parts[1]}");
                }
                else if (major >= 26)
                {
                    string minecraftVersion = parts.Length >= 3 && parts[2] != "0"
                        ? $"{parts[0]}.{parts[1]}.{parts[2]}"
                        : $"{parts[0]}.{parts[1]}";
                    supported.Add(minecraftVersion);
                }
            }

            return supported;
        }

        return null;
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetFabricVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}",
            $"fabric-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);

        return document.RootElement.EnumerateArray()
            .Select((item, index) => new LoaderVersionInfo(
                item.GetProperty("loader").GetProperty("version").GetString() ?? string.Empty,
                index == 0 || item.GetProperty("loader").TryGetProperty("stable", out JsonElement stable) && stable.GetBoolean()))
            .GroupBy(item => item.Version)
            .Select(group => group.First())
            .ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetQuiltVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(minecraftVersion)}",
            $"quilt-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);

        List<string> versions = document.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("loader").GetProperty("version").GetString() ?? string.Empty)
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(
                version => version,
                Comparer<string>.Create(CompareLoaderVersions))
            .ToList();
        string? recommended = versions.FirstOrDefault(version => !IsPreRelease(version))
                              ?? versions.FirstOrDefault();

        return versions.Select(version => new LoaderVersionInfo(
            version,
            string.Equals(version, recommended, StringComparison.OrdinalIgnoreCase),
            IsPreRelease(version) ? "Beta/Preview" : "Stable")).ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetForgeVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        Task<string> metadataTask = GetTextWithCacheAsync(
            "https://files.minecraftforge.net/net/minecraftforge/forge/maven-metadata.json",
            "forge-maven-metadata.json",
            cancellationToken);
        Task<string> promotionsTask = GetTextWithCacheAsync(
            "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json",
            "forge-promotions.json",
            cancellationToken);
        await Task.WhenAll(metadataTask, promotionsTask);

        using JsonDocument metadata = JsonDocument.Parse(await metadataTask);
        using JsonDocument promotions = JsonDocument.Parse(await promotionsTask);
        if (!metadata.RootElement.TryGetProperty(minecraftVersion, out JsonElement values))
        {
            return [];
        }

        JsonElement promotionMap = promotions.RootElement.GetProperty("promos");
        string? recommended = TryGetString(promotionMap, $"{minecraftVersion}-recommended")
                              ?? TryGetString(promotionMap, $"{minecraftVersion}-latest");

        return values.EnumerateArray()
            .Select(value => value.GetString() ?? string.Empty)
            .Reverse()
            .Select((value, index) => new LoaderVersionInfo(
                value,
                value.EndsWith($"-{recommended}", StringComparison.OrdinalIgnoreCase) ||
                recommended is null && index == 0))
            .ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetNeoForgeVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string xml = await GetTextWithCacheAsync(
            "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml",
            "neoforge-maven-metadata.xml",
            cancellationToken);
        XDocument document = XDocument.Parse(xml);
        string prefix;
        if (minecraftVersion.StartsWith("1.", StringComparison.Ordinal))
        {
            prefix = minecraftVersion[2..] + ".";
        }
        else
        {
            prefix = minecraftVersion.Count(character => character == '.') == 1
                ? minecraftVersion + ".0."
                : minecraftVersion + ".";
        }

        List<string> matches = document.Descendants("version")
            .Select(element => element.Value)
            .Where(version => version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Reverse()
            .ToList();

        int stableIndex = matches.FindIndex(version =>
            !version.Contains("alpha", StringComparison.OrdinalIgnoreCase) &&
            !version.Contains("beta", StringComparison.OrdinalIgnoreCase));
        int recommendedIndex = stableIndex >= 0 ? stableIndex : 0;

        return matches.Select((version, index) => new LoaderVersionInfo(
            version,
            index == recommendedIndex,
            version.Contains("beta", StringComparison.OrdinalIgnoreCase) ? "Beta" : null)).ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetPaperMcBuildsAsync(
        string project,
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://fill.papermc.io/v3/projects/{project}/versions/{Uri.EscapeDataString(minecraftVersion)}/builds",
            $"{project}-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        List<LoaderVersionInfo> result = [];

        foreach (JsonElement build in document.RootElement.EnumerateArray())
        {
            string channel = build.GetProperty("channel").GetString() ?? "UNKNOWN";
            result.Add(new LoaderVersionInfo(
                build.GetProperty("id").ToString(),
                result.Count == 0 && channel.Equals("STABLE", StringComparison.OrdinalIgnoreCase),
                channel));
        }

        if (result.Count > 0 && result.All(item => !item.IsRecommended))
        {
            result[0] = result[0] with { IsRecommended = true };
        }

        return result;
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetPurpurBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(minecraftVersion)}",
            $"purpur-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement builds = document.RootElement.GetProperty("builds");
        string latest = builds.GetProperty("latest").ToString();

        return builds.GetProperty("all").EnumerateArray()
            .Select(build => build.ToString())
            .Reverse()
            .Select(build => new LoaderVersionInfo(
                build,
                string.Equals(build, latest, StringComparison.OrdinalIgnoreCase),
                Label: $"Build {build}"))
            .ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetProviderArtifactBuildsAsync(
        ServerPlatform platform,
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        return (await _providerArtifacts.GetArtifactsAsync(platform, cancellationToken))
            .Where(artifact => artifact.MinecraftVersion.Equals(
                minecraftVersion,
                StringComparison.OrdinalIgnoreCase))
            .Select(artifact => new LoaderVersionInfo(
                artifact.Id,
                artifact.IsRecommended,
                Label: $"{artifact.DisplayVersion} · {artifact.FileName}"))
            .ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetLegacyFabricVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://meta.legacyfabric.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}",
            $"legacy-fabric-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("loader"))
            .Select((loader, index) => new LoaderVersionInfo(
                loader.GetProperty("version").GetString() ?? string.Empty,
                index == 0 || loader.GetProperty("stable").GetBoolean()))
            .GroupBy(loader => loader.Version)
            .Select(group => group.First())
            .ToList();
    }

    private async Task<HashSet<string>> GetPufferfishSupportedVersionsAsync(
        CancellationToken cancellationToken)
    {
        Task<IReadOnlyList<PufferfishArtifact>>[] requests =
            new[] { "1.21", "1.20", "1.19", "1.18", "1.17" }
            .Select(version => GetPufferfishArtifactsAsync(version, cancellationToken))
            .ToArray();
        IReadOnlyList<PufferfishArtifact>[] groups = await Task.WhenAll(requests);
        return groups.SelectMany(group => group)
            .Select(artifact => artifact.MinecraftVersion)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetPufferfishBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string jobVersion = GetMajorMinor(minecraftVersion);
        return (await GetPufferfishArtifactsAsync(jobVersion, cancellationToken))
            .Where(artifact => artifact.MinecraftVersion.Equals(
                minecraftVersion,
                StringComparison.OrdinalIgnoreCase))
            .Select((artifact, index) => new LoaderVersionInfo(
                artifact.BuildNumber.ToString(),
                index == 0,
                Label: $"Build {artifact.BuildNumber} · {artifact.FileName}"))
            .ToList();
    }

    private async Task<IReadOnlyList<PufferfishArtifact>> GetPufferfishArtifactsAsync(
        string jobVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://ci.pufferfish.host/job/Pufferfish-{Uri.EscapeDataString(jobVersion)}/api/json?tree=builds[number,result,artifacts[*]]",
            $"pufferfish-{SafeCacheName(jobVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        List<PufferfishArtifact> result = [];
        foreach (JsonElement build in document.RootElement.GetProperty("builds").EnumerateArray())
        {
            if (!string.Equals(build.GetProperty("result").GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (JsonElement artifact in build.GetProperty("artifacts").EnumerateArray())
            {
                string fileName = artifact.GetProperty("fileName").GetString() ?? string.Empty;
                System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"pufferfish-paperclip-(?<mc>(?:1\.)?\d+(?:\.\d+){0,2})-R",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!match.Success || !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(new PufferfishArtifact(
                    build.GetProperty("number").GetInt32(),
                    match.Groups["mc"].Value,
                    fileName,
                    artifact.GetProperty("relativePath").GetString() ?? fileName));
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetMagmaBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            "https://magmafoundation.org/api/versions?limit=0",
            "magma-versions.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        List<JsonElement> matches = document.RootElement.GetProperty("versions").EnumerateArray()
            .Where(version => string.Equals(
                GetMagmaMinecraftVersion(version),
                minecraftVersion,
                StringComparison.OrdinalIgnoreCase) &&
                version.TryGetProperty("hasLauncher", out JsonElement hasLauncher) &&
                hasLauncher.GetBoolean())
            .ToList();
        int stableIndex = matches.FindIndex(version =>
            version.TryGetProperty("isStable", out JsonElement stable) && stable.GetBoolean());
        int recommendedIndex = stableIndex >= 0 ? stableIndex : 0;
        return matches.Select((version, index) => new LoaderVersionInfo(
            version.GetProperty("version").GetString() ?? string.Empty,
            index == recommendedIndex,
            version.GetProperty("isStable").GetBoolean() ? "Stable" : "Beta"))
            .ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetBannerBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://mohistmc.com/api/v2/projects/banner/{Uri.EscapeDataString(minecraftVersion)}/builds",
            $"banner-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        List<JsonElement> builds = document.RootElement.GetProperty("builds").EnumerateArray().ToList();
        return builds.AsEnumerable().Reverse().Select((build, index) =>
        {
            string number = build.GetProperty("number").ToString();
            string? loader = build.TryGetProperty("fabricLoaderVersion", out JsonElement value)
                ? value.GetString()
                : null;
            return new LoaderVersionInfo(
                number,
                index == 0,
                loader,
                $"Build {number}");
        }).ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetSpongeVanillaBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
        => await GetSpongeBuildsAsync("spongevanilla", minecraftVersion, cancellationToken);

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetSpongeBuildsAsync(
        string artifact,
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        List<string> matches = (await GetSpongeMetadataVersionsAsync(artifact, cancellationToken))
            .Where(version => GetMinecraftPrefix(version).Equals(
                minecraftVersion,
                StringComparison.OrdinalIgnoreCase))
            .Reverse()
            .ToList();
        int stableIndex = matches.FindIndex(version =>
            !version.Contains("RC", StringComparison.OrdinalIgnoreCase) &&
            !version.Contains("SNAPSHOT", StringComparison.OrdinalIgnoreCase));
        int recommendedIndex = stableIndex >= 0 ? stableIndex : 0;
        return matches.Select((version, index) => new LoaderVersionInfo(
            version,
            index == recommendedIndex,
            index == stableIndex ? "Stable" : "Experimental"))
            .ToList();
    }

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetCardboardBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string filters =
            $"loaders=%5B%22fabric%22%5D&game_versions=%5B%22{Uri.EscapeDataString(minecraftVersion)}%22%5D";
        string json = await GetTextWithCacheAsync(
            $"https://api.modrinth.com/v2/project/cardboard/version?{filters}",
            $"modrinth-cardboard-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        List<JsonElement> versions = document.RootElement.EnumerateArray().ToList();
        int releaseIndex = versions.FindIndex(version =>
            string.Equals(
                version.GetProperty("version_type").GetString(),
                "release",
                StringComparison.OrdinalIgnoreCase));
        int recommendedIndex = releaseIndex >= 0 ? releaseIndex : 0;

        return versions.Select((version, index) => new LoaderVersionInfo(
            version.GetProperty("id").GetString() ?? string.Empty,
            index == recommendedIndex,
            version.GetProperty("version_type").GetString(),
            version.GetProperty("version_number").GetString()
                ?? version.GetProperty("name").GetString()))
            .Where(version => !string.IsNullOrWhiteSpace(version.Version))
            .ToList();
    }

    private async Task<List<string>> GetSpongeMetadataVersionsAsync(
        string artifact,
        CancellationToken cancellationToken)
    {
        string xml = await GetTextWithCacheAsync(
            $"https://repo.spongepowered.org/repository/maven-releases/org/spongepowered/{artifact}/maven-metadata.xml",
            $"sponge-{artifact}-metadata.xml",
            cancellationToken);
        XDocument document = XDocument.Parse(xml);
        return document.Descendants("version").Select(version => version.Value).ToList();
    }

    private static string GetMinecraftPrefix(string version) => version.Split('-', 2)[0];

    private static string GetMajorMinor(string version)
    {
        string[] parts = version.Split('.');
        return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version;
    }

    private static string? GetMagmaMinecraftVersion(JsonElement version)
    {
        string advertised = version.GetProperty("minecraftVersion").GetString() ?? string.Empty;
        if (!advertised.EndsWith(".x", StringComparison.OrdinalIgnoreCase))
        {
            return advertised;
        }

        string magmaVersion = version.GetProperty("version").GetString() ?? string.Empty;
        string[] numeric = magmaVersion.Split('-', 2)[0].Split('.');
        return numeric.Length >= 2 ? $"1.{numeric[0]}.{numeric[1]}" : null;
    }

    private sealed record PufferfishArtifact(
        int BuildNumber,
        string MinecraftVersion,
        string FileName,
        string RelativePath);

    private async Task<IReadOnlyList<LoaderVersionInfo>> GetMohistBuildsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string json = await GetTextWithCacheAsync(
            $"https://mohistmc.com/api/v2/projects/mohist/{Uri.EscapeDataString(minecraftVersion)}/builds",
            $"mohist-{SafeCacheName(minecraftVersion)}.json",
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        List<JsonElement> allBuilds = document.RootElement.GetProperty("builds").EnumerateArray().ToList();
        List<JsonElement> numericBuilds = allBuilds
            .Where(build => build.TryGetProperty("number", out _))
            .ToList();
        List<JsonElement> builds = numericBuilds.Count > 0 ? numericBuilds : allBuilds;

        return builds.AsEnumerable().Reverse().Select((build, index) =>
        {
            string id = build.TryGetProperty("number", out JsonElement number)
                ? number.ToString()
                : build.GetProperty("id").GetString()?[..Math.Min(8, build.GetProperty("id").GetString()!.Length)] ?? "unknown";
            string? forgeVersion = build.TryGetProperty("forgeVersion", out JsonElement forge)
                ? forge.GetString()
                : null;
            string label = build.TryGetProperty("number", out _)
                ? $"Build {id}"
                : $"Build {id[..Math.Min(8, id.Length)]}";
            string fullId = build.TryGetProperty("number", out _)
                ? id
                : build.GetProperty("id").GetString() ?? id;
            return new LoaderVersionInfo(
                fullId,
                index == 0,
                forgeVersion is null ? null : $"Forge {forgeVersion}",
                label);
        }).ToList();
    }

    private static int GetLegacyJavaMajorVersion(string minecraftVersion)
    {
        if (Version.TryParse(minecraftVersion.TrimStart('v'), out Version? parsed))
        {
            if (parsed.Major >= 26) return 25;
            if (parsed.Major == 1 && parsed.Minor >= 20 && parsed.Build >= 5) return 21;
            if (parsed.Major == 1 && parsed.Minor >= 18) return 17;
            if (parsed.Major == 1 && parsed.Minor == 17) return 16;
        }

        return 8;
    }

    public static int CompareLoaderVersions(string? left, string? right)
    {
        string leftValue = left ?? string.Empty;
        string rightValue = right ?? string.Empty;
        string[] leftParts = leftValue.Split('-', 2);
        string[] rightParts = rightValue.Split('-', 2);

        Version.TryParse(leftParts[0], out Version? leftVersion);
        Version.TryParse(rightParts[0], out Version? rightVersion);
        int versionComparison = Comparer<Version>.Default.Compare(
            leftVersion ?? new Version(0, 0),
            rightVersion ?? new Version(0, 0));
        if (versionComparison != 0)
        {
            return versionComparison;
        }

        bool leftPreRelease = leftParts.Length > 1;
        bool rightPreRelease = rightParts.Length > 1;
        if (leftPreRelease != rightPreRelease)
        {
            return leftPreRelease ? -1 : 1;
        }

        if (!leftPreRelease)
        {
            return 0;
        }

        string[] leftLabels = leftParts[1].Split('.');
        string[] rightLabels = rightParts[1].Split('.');
        int labelCount = Math.Max(leftLabels.Length, rightLabels.Length);
        for (int index = 0; index < labelCount; index++)
        {
            if (index >= leftLabels.Length) return -1;
            if (index >= rightLabels.Length) return 1;

            bool leftNumeric = int.TryParse(leftLabels[index], out int leftNumber);
            bool rightNumeric = int.TryParse(rightLabels[index], out int rightNumber);
            int comparison = leftNumeric && rightNumeric
                ? leftNumber.CompareTo(rightNumber)
                : string.Compare(leftLabels[index], rightLabels[index], StringComparison.OrdinalIgnoreCase);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    private static bool IsPreRelease(string version) => version.Contains('-');

    private static string? TryGetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement value) ? value.GetString() : null;

    private static string SafeCacheName(string value) =>
        string.Concat(value.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));

    private static async Task<string> GetTextWithCacheAsync(
        string url,
        string cacheFileName,
        CancellationToken cancellationToken)
    {
        AppPaths.EnsureDirectories();
        string cachePath = Path.Combine(AppPaths.CacheDirectory, cacheFileName);

        try
        {
            string text = await HttpClient.GetStringAsync(url, cancellationToken);
            await File.WriteAllTextAsync(cachePath, text, cancellationToken);
            return text;
        }
        catch when (File.Exists(cachePath))
        {
            return await File.ReadAllTextAsync(cachePath, cancellationToken);
        }
    }
}
