namespace WolfServers.ControlCenter.Models;

public sealed record PlatformInfo(
    ServerPlatform Platform,
    string DisplayName,
    string Description,
    string Category,
    bool HasSelectableBuild,
    bool IsInstallable,
    int Popularity,
    string VersionSupport,
    IReadOnlyList<string> VersionTags)
{
    public bool RequiresLocalPackage => Platform is
        ServerPlatform.PufferfishPlus or ServerPlatform.Airplane or
        ServerPlatform.Tuinity or ServerPlatform.Banner or
        ServerPlatform.KCauldron or ServerPlatform.Cauldron or
        ServerPlatform.McpcPlus or ServerPlatform.TekkitClassic or
        ServerPlatform.BukkitForge;

    public string AvailabilityLabel => RequiresLocalPackage
        ? "LOKALER IMPORT"
        : IsInstallable ? "INSTALLIERBAR" : "KEIN SERVERPAKET";

    public static IReadOnlyList<PlatformInfo> All { get; } =
    [
        New(ServerPlatform.Vanilla, "Vanilla", "Der originale Minecraft-Server ohne Mods oder Plugins.", "Vanilla", false, true, 100, "Alle offiziellen Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "Legacy"),

        New(ServerPlatform.Fabric, "Fabric", "Leichter, schneller Modloader mit großem modernen Mod-Ökosystem.", "Modloader", true, true, 97, "Modern und viele ältere Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5"),
        New(ServerPlatform.Forge, "Forge", "Bewährte Mod-Plattform mit einer sehr großen Mod-Auswahl.", "Modloader", true, true, 96, "Modern bis klassische Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5", "1.12.2", "1.7.10"),
        New(ServerPlatform.NeoForge, "NeoForge", "Moderner Forge-Nachfolger für aktuelle Minecraft-Versionen.", "Modloader", true, true, 91, "Aktuelle Minecraft-Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x"),
        New(ServerPlatform.Quilt, "Quilt", "Community-orientierter Loader aus dem Fabric-Ökosystem.", "Modloader", true, true, 76, "Modern und ausgewählte ältere Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x", "1.18.x"),
        New(ServerPlatform.LegacyFabric, "Legacy Fabric", "Fabric-kompatibler Loader für ältere Minecraft-Versionen.", "Modloader", true, true, 46, "Vor allem Legacy-Versionen", "1.12.2", "1.7.10", "Legacy"),
        New(ServerPlatform.SpongeForge, "SpongeForge", "Sponge-Plugins auf einem Forge-basierten Modserver.", "Modloader", true, true, 58, "Offiziell veröffentlichte Sponge-/Forge-Kombinationen", "Aktuell", "1.21.x", "1.16.5", "1.12.2", "Legacy"),
        New(ServerPlatform.SpongeVanilla, "SpongeVanilla", "Eigenständiger Sponge-Pluginserver ohne Forge-Modloader.", "Modloader", true, true, 48, "Ausgewählte Sponge-Versionen", "1.16.5", "1.12.2", "Legacy"),

        New(ServerPlatform.Paper, "Paper", "Schneller Bukkit-kompatibler Server mit breiter Plugin-Unterstützung.", "Plugin-Server", true, true, 99, "Aktuelle und unterstützte Paper-Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x", "1.18.x"),
        New(ServerPlatform.Purpur, "Purpur", "Paper-Fork mit sehr vielen Gameplay- und Konfigurationsoptionen.", "Plugin-Server", true, true, 94, "Purpur 1.14.1 bis aktuell", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5"),
        New(ServerPlatform.Folia, "Folia", "Paper-Fork mit regionenbasiertem Multithreading für große Server.", "Plugin-Server", true, true, 86, "Offiziell veröffentlichte Folia-Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x"),
        New(ServerPlatform.Pufferfish, "Pufferfish", "Performance-orientierter Paper-Fork für größere Spielerzahlen.", "Plugin-Server", true, true, 82, "Projektabhängige moderne Builds", "Aktuell", "1.21.x", "1.20.x", "1.19.x"),
        New(ServerPlatform.PufferfishPlus, "Pufferfish+", "Lizenzierte Pufferfish-Ausgabe; installiert ein vom Benutzer bereitgestelltes Serverpaket.", "Plugin-Server", true, true, 63, "Lokaler Import wegen Lizenz-/Zugriffsbeschränkung", "Aktuell", "1.21.x", "1.20.x"),
        New(ServerPlatform.Spigot, "Spigot", "Klassischer Pluginserver, der lokal mit BuildTools erstellt wird.", "Plugin-Server", false, true, 84, "BuildTools-kompatible Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5", "1.12.2", "1.7.10"),
        New(ServerPlatform.Bukkit, "CraftBukkit", "Referenz-Implementierung der Bukkit-API, lokal mit BuildTools gebaut.", "Plugin-Server", false, true, 70, "BuildTools-kompatible Versionen", "Aktuell", "26.x", "1.21.x", "1.20.x", "1.16.5", "1.12.2", "1.7.10"),
        New(ServerPlatform.BukkitApi, "Bukkit (API)", "Bukkit selbst ist eine Plugin-API; als Server wird CraftBukkit verwendet.", "Plugin-Server", false, false, 52, "Kein eigenständiger Server", "Legacy"),
        New(ServerPlatform.Airplane, "Airplane", "Historischer Paper-Fork; installiert ein vorhandenes lokales Serverpaket.", "Plugin-Server", true, true, 32, "Lokaler Import historischer Builds", "1.17.x", "1.16.5", "Legacy"),
        New(ServerPlatform.Tuinity, "Tuinity", "Ehemaliger Paper-Fork; installiert ein vorhandenes lokales Serverpaket.", "Plugin-Server", true, true, 37, "Lokaler Import historischer Builds", "1.17.x", "1.16.5", "Legacy"),
        New(ServerPlatform.Yatopia, "Yatopia", "Historischer Mix verschiedener Paper-Performance-Patches.", "Plugin-Server", true, true, 30, "Historische Versionen", "1.17.x", "1.16.5", "Legacy"),

        New(ServerPlatform.Mohist, "Mohist", "Hybridserver für Forge-Mods und Bukkit-/Spigot-Plugins.", "Hybrid", true, true, 88, "Mehrere moderne und ältere Versionen", "Aktuell", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5", "1.12.2", "1.7.10"),
        New(ServerPlatform.Arclight, "Arclight", "Hybridserver für Forge/NeoForge/Fabric und Bukkit-Plugins.", "Hybrid", true, true, 81, "Projektabhängige moderne Builds", "Aktuell", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5"),
        New(ServerPlatform.Magma, "Magma", "Forge- und Bukkit-Hybridserver für Mods und Plugins.", "Hybrid", true, true, 68, "Ausgewählte Forge-Versionen", "1.21.x"),
        New(ServerPlatform.Banner, "Banner", "Fabric-Hybridserver; die alte API liefert keine Binärdatei, daher lokaler Import.", "Hybrid", true, true, 65, "Lokaler Import; durch Taiyitist/Silkard abgelöst", "Aktuell", "1.21.x", "1.20.x", "1.19.x"),
        New(ServerPlatform.CatServer, "CatServer", "Forge-Hybridserver für Mods und Bukkit-Plugins.", "Hybrid", true, true, 59, "Vor allem ältere Forge-Versionen", "1.18.x", "1.16.5", "1.12.2", "Legacy"),
        New(ServerPlatform.Cardboard, "Cardboard", "Bukkit-/Spigot-Kompatibilitätsschicht für Fabric-Server; installiert Fabric und iCommon automatisch.", "Hybrid", true, true, 61, "Von Cardboard auf Modrinth veröffentlichte Versionen", "Aktuell", "1.21.x", "1.20.x", "1.19.x", "1.18.x", "1.16.5"),
        New(ServerPlatform.Crucible, "Crucible", "Community-Hybridserver für ältere Forge- und Bukkit-Setups.", "Hybrid", true, true, 29, "Minecraft 1.7.10", "1.7.10", "Legacy"),
        New(ServerPlatform.Thermos, "Thermos", "Historischer Cauldron-Nachfolger für Forge-Mods und Bukkit-Plugins.", "Hybrid", true, true, 34, "Minecraft 1.7.10", "1.7.10", "Legacy"),
        New(ServerPlatform.KCauldron, "KCauldron", "Historischer Cauldron-Fork; installiert ein vorhandenes lokales Paket.", "Hybrid", true, true, 28, "Lokaler Import für Minecraft 1.7.10", "1.7.10", "Legacy"),
        New(ServerPlatform.Cauldron, "Cauldron", "Historischer Forge-/Bukkit-Hybridserver mit lokalem Paketimport.", "Hybrid", true, true, 31, "Lokaler Import für Minecraft 1.7.10", "1.7.10", "Legacy"),
        New(ServerPlatform.McpcPlus, "MCPC+", "Historischer Cauldron-Vorgänger mit lokalem Paketimport.", "Hybrid", true, true, 24, "Lokaler Import sehr alter Serverpakete", "Legacy"),
        New(ServerPlatform.BukkitForge, "BukkitForge", "Historische Bukkit-Kompatibilität für Forge; importiert ein vollständiges lokales Server-ZIP.", "Hybrid", true, true, 20, "Lokaler Import vollständiger Legacy-Serverpakete", "Legacy"),

        New(ServerPlatform.Glowstone, "Glowstone", "Alternative Java-Serverimplementierung ohne Mojang-Servercode.", "Alternative", true, true, 42, "Minecraft 1.12.2", "1.12.2", "Legacy"),
        New(ServerPlatform.Cuberite, "Cuberite", "Leichte Minecraft-Serverimplementierung in C++; installiert ein offizielles natives Windows-Archiv ohne Java.", "Alternative", true, true, 49, "Archiv-Binary unterstützt Client-Protokolle 1.7 bis 1.9.x", "1.9.x", "1.8.x", "1.7.10", "Legacy"),

        New(ServerPlatform.Rift, "Rift", "Experimenteller Modloader aus der Minecraft-1.13-Ära.", "Legacy", true, false, 22, "Minecraft 1.13.x", "Legacy"),
        New(ServerPlatform.LiteLoader, "LiteLoader", "Leichter historischer Loader, hauptsächlich für Client-Mods.", "Legacy", true, false, 18, "Ältere Minecraft-Versionen", "1.12.2", "1.7.10", "Legacy"),
        New(ServerPlatform.RisugamiModLoader, "Risugami's ModLoader", "Historischer Modloader aus der Zeit vor Forge.", "Legacy", true, false, 12, "Sehr alte Minecraft-Versionen", "Legacy"),
        New(ServerPlatform.TekkitClassic, "Tekkit Classic", "Klassischer Modpack-Server; installiert ein lokal vorhandenes Server-ZIP/JAR.", "Legacy", true, true, 41, "Lokaler Import für Minecraft 1.2.5", "Legacy")
    ];

    private static PlatformInfo New(
        ServerPlatform platform,
        string displayName,
        string description,
        string category,
        bool hasSelectableBuild,
        bool isInstallable,
        int popularity,
        string versionSupport,
        params string[] versionTags) =>
        new(platform, displayName, description, category, hasSelectableBuild,
            isInstallable, popularity, versionSupport, versionTags);

    public override string ToString() => DisplayName;
}

public sealed record MinecraftVersionInfo(
    string Id,
    string Type,
    DateTimeOffset ReleaseTime)
{
    public string DisplayName => Type == "release" ? Id : $"{Id}  ({Type})";
}

public sealed record LoaderVersionInfo(
    string Version,
    bool IsRecommended,
    string? Channel = null,
    string? Label = null)
{
    public string DisplayName => IsRecommended
        ? $"{Label ?? Version}  • Empfohlen"
        : Channel is null ? Label ?? Version : $"{Label ?? Version}  • {Channel}";

    public override string ToString() => DisplayName;
}

public sealed record MinecraftServerMetadata(
    string Version,
    int JavaMajorVersion,
    Uri ServerDownloadUrl,
    string ServerSha1);

public sealed record DownloadArtifact(
    Uri Url,
    string FileName,
    string? Checksum = null,
    string? ChecksumAlgorithm = null);

public sealed record DownloadTransferProgress(
    double Percentage,
    long BytesReceived,
    long? TotalBytes,
    double BytesPerSecond);

public sealed record InstallationProgress(
    InstallationStage Stage,
    double Percentage,
    string Message,
    string? Detail = null,
    bool IsIndeterminate = false);

public enum InstallationStage
{
    Preparing,
    ResolvingJava,
    DownloadingJava,
    InstallingJava,
    DownloadingServer,
    InstallingServer,
    GeneratingConfiguration,
    Verifying,
    Finalizing,
    Completed
}
