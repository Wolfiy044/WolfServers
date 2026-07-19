using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public static class ServerContentCompatibility
{
    public static IReadOnlyList<ContentCapability> GetCapabilities(ServerProfile profile)
    {
        List<ContentCapability> result = [];

        string? modLoader = profile.Platform switch
        {
            ServerPlatform.Fabric or ServerPlatform.LegacyFabric or ServerPlatform.Cardboard or ServerPlatform.Banner => "fabric",
            ServerPlatform.Quilt => "quilt",
            ServerPlatform.NeoForge => "neoforge",
            ServerPlatform.Forge or ServerPlatform.Mohist or ServerPlatform.Magma or ServerPlatform.CatServer or
                ServerPlatform.Crucible or ServerPlatform.Thermos or ServerPlatform.KCauldron or
                ServerPlatform.Cauldron or ServerPlatform.McpcPlus or ServerPlatform.BukkitForge or
                ServerPlatform.SpongeForge or ServerPlatform.Arclight => "forge",
            _ => null
        };

        if (modLoader is not null)
        {
            result.Add(new ContentCapability(ServerContentType.Mod, "Mods", modLoader, "mods"));
        }

        string? pluginLoader = profile.Platform switch
        {
            ServerPlatform.Paper or ServerPlatform.Purpur or ServerPlatform.Pufferfish or
                ServerPlatform.PufferfishPlus or ServerPlatform.Airplane or ServerPlatform.Tuinity or
                ServerPlatform.Yatopia => "paper",
            ServerPlatform.Folia => "folia",
            ServerPlatform.Spigot => "spigot",
            ServerPlatform.Bukkit or ServerPlatform.BukkitApi or ServerPlatform.Glowstone => "bukkit",
            ServerPlatform.Mohist or ServerPlatform.Magma or ServerPlatform.Arclight or ServerPlatform.Banner or
                ServerPlatform.CatServer or ServerPlatform.Cardboard or ServerPlatform.Crucible or
                ServerPlatform.Thermos or ServerPlatform.KCauldron or ServerPlatform.Cauldron or
                ServerPlatform.McpcPlus or ServerPlatform.BukkitForge => "bukkit",
            ServerPlatform.SpongeForge or ServerPlatform.SpongeVanilla => "sponge",
            _ => null
        };

        if (pluginLoader is not null)
        {
            string directory = profile.Platform == ServerPlatform.SpongeForge ? "mods" : "plugins";
            result.Add(new ContentCapability(ServerContentType.Plugin, "Plugins", pluginLoader, directory));
        }

        return result;
    }

    public static bool IsCompatible(
        MarketplaceVersion version,
        ServerProfile profile,
        ContentCapability capability) =>
        version.GameVersions.Contains(profile.MinecraftVersion, StringComparer.OrdinalIgnoreCase) &&
        (version.Loaders.Count == 0 || version.Loaders.Contains(capability.Loader, StringComparer.OrdinalIgnoreCase) ||
         capability.Type == ServerContentType.Plugin && version.Loaders.Any(loader =>
             loader.Equals("bukkit", StringComparison.OrdinalIgnoreCase) &&
             capability.Loader is "paper" or "spigot"));
}
