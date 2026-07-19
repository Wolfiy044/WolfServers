# WolfServers

WolfServers is a Windows desktop application for creating and managing self-hosted Minecraft servers from one control center. It handles server software selection, compatible Java runtimes, installation, configuration, process control, and server-side content management.

The project is currently under active development. It is intended for testing and development environments and should not yet be treated as a production-ready hosting platform.

## Current capabilities

- Manage multiple independent Minecraft server installations.
- Browse server software by category, Minecraft version, and popularity.
- Resolve compatible Minecraft, loader, and provider build versions.
- Install supported server software and required Java runtimes.
- Generate `eula.txt`, `server.properties`, JVM settings, and `start.bat`.
- Validate downloads and safely extract supported archives.
- Run a controlled first start to complete server setup.
- Start, stop, restart, and monitor multiple server processes.
- Use a live console with commands and common administrative actions.
- Display CPU usage, memory usage, process ID, thread count, and uptime.
- View logs, crash reports, and JVM error reports.
- Edit `server.properties` and detected YAML, TOML, JSON, INI, and CONF files.
- Manage operators, whitelist entries, player bans, IP bans, and player kicks.
- Search and install compatible mods and plugins from supported content services.
- Install required project dependencies and manage installed content.
- Import local JAR files when automated distribution is unavailable.

## Server software

The catalog covers several types of Minecraft server software:

- Vanilla
- Mod loaders, including Fabric, Forge, NeoForge, Quilt, and Legacy Fabric
- Plugin servers, including Paper, Purpur, Folia, Pufferfish, Spigot, and CraftBukkit
- Hybrid servers, including Mohist, Arclight, Magma, CatServer, and Cardboard
- Sponge implementations
- Alternative implementations such as Cuberite and Glowstone
- Selected historical platforms through local package import

Availability depends on the selected Minecraft version, the provider's current releases, and the provider's distribution rules. Projects without an independently distributable server package are identified accordingly.

## Mods and plugins

WolfServers currently integrates with Modrinth and supports CurseForge API access.

Content search and installation are filtered against the server's Minecraft version, loader, and supported content type. Project metadata, versions, release channels, dependencies, galleries, and changelogs are displayed when provided by the source service.

CurseForge access requires an authorized API key. The key can be stored in Windows Credential Manager and is not written to the project directory. WolfServers does not include, mirror, or rehost CurseForge files. Direct downloads are requested only through API-authorized download URLs; files that authors do not permit for API distribution are not downloaded by the application.

## Local data and security

Runtime data is kept outside the tracked source files:

- `Storage/Server` contains installed servers and worlds.
- `Storage/Data` contains local application metadata and caches.
- `Storage/Backups` contains configuration and content backups.
- `JDKS` contains managed Java installations.
- `Logs` contains application and server runtime logs.

These directories are excluded from version control. API credentials, server files, worlds, downloaded mods, plugins, logs, and locally installed Java runtimes are not part of this repository.

Downloads can be verified with available checksums. Archive extraction and generated paths are restricted to their intended installation directories.

## Requirements

- Windows 10 or Windows 11
- .NET 8 SDK for development
- Internet access for metadata and supported downloads
- Git for providers that require local source builds

Java does not need to be installed globally for managed servers. WolfServers downloads compatible Temurin runtimes into its local `JDKS` directory when required.

## Build and run

From the repository root:

```powershell
dotnet build ".\Control Center\WolfServers.ControlCenter.csproj"
dotnet run --project ".\Control Center\WolfServers.ControlCenter.csproj"
```

The application creates its runtime directories next to the WolfServers project directory when needed.

## Project status

Implemented areas include server creation, installation, Java management, runtime control, configuration editing, player administration, and initial mod/plugin marketplace integration.

Planned work includes server-pack based modpack installation, world migration and export, scheduled backups and restarts, connection diagnostics, update and rollback support, accessibility improvements, automated tests, and a signed Windows installer.

## Third-party services and software

WolfServers is not affiliated with Mojang Studios, Microsoft, CurseForge, Modrinth, or the projects represented in its server software catalog. Minecraft is a trademark of Microsoft Corporation. Third-party downloads remain subject to their respective licenses, terms, and distribution permissions.
