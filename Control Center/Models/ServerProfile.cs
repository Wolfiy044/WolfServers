using System.Text.Json.Serialization;

namespace WolfServers.ControlCenter.Models;

public sealed class ServerProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "Neuer Server";
    public ServerPlatform Platform { get; set; } = ServerPlatform.Vanilla;
    public string MinecraftVersion { get; set; } = string.Empty;
    public string? LoaderVersion { get; set; }
    public string? InstallationSourcePath { get; set; }
    public string DirectoryPath { get; set; } = string.Empty;
    public int Port { get; set; } = 25565;
    public int MinimumMemoryMb { get; set; } = 2048;
    public int MaximumMemoryMb { get; set; } = 4096;
    public string LevelName { get; set; } = "world";
    public bool EulaAccepted { get; set; }
    public DateTimeOffset? EulaAcceptedAt { get; set; }
    public ServerSetupStatus SetupStatus { get; set; } = ServerSetupStatus.PendingInstallation;
    public int? JavaMajorVersion { get; set; }
    public string? JavaExecutablePath { get; set; }
    public string? LaunchTarget { get; set; }
    public DateTimeOffset? InstalledAt { get; set; }
    public string? LastInstallationError { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? LastStartedAt { get; set; }

    [JsonIgnore]
    public string SetupStatusDisplay => SetupStatus switch
    {
        ServerSetupStatus.PendingInstallation => "Bereit für Installation",
        ServerSetupStatus.Installing => "Wird installiert",
        ServerSetupStatus.Ready => "Installiert",
        ServerSetupStatus.Failed => "Installation fehlgeschlagen",
        _ => SetupStatus.ToString()
    };

    [JsonIgnore]
    public bool IsInstalled => SetupStatus == ServerSetupStatus.Ready;

    [JsonIgnore]
    public string PrimaryActionLabel => IsInstalled ? "Server-Panel" : "Installation";
}

public enum ServerSetupStatus
{
    PendingInstallation,
    Installing,
    Ready,
    Failed
}

public enum ServerPlatform
{
    Vanilla,
    Forge,
    Fabric,
    NeoForge,
    Quilt,
    Paper,
    Spigot,
    Bukkit,
    Mohist,
    Purpur,
    Folia,
    Pufferfish,
    PufferfishPlus,
    Arclight,
    Magma,
    SpongeForge,
    SpongeVanilla,
    BukkitApi,
    LegacyFabric,
    Rift,
    LiteLoader,
    RisugamiModLoader,
    Airplane,
    Tuinity,
    Yatopia,
    Glowstone,
    Cuberite,
    Banner,
    CatServer,
    Cardboard,
    Crucible,
    Thermos,
    KCauldron,
    Cauldron,
    McpcPlus,
    TekkitClassic,
    BukkitForge
}
