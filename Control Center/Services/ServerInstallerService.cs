using System.IO;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class ServerInstallerService
{
    private readonly SecureDownloadService _downloadService = new();
    private readonly VersionCatalogService _versionCatalog = new();
    private readonly ProviderArtifactCatalogService _providerArtifacts = new();
    private readonly JdkManager _jdkManager = new();
    private readonly GitManager _gitManager = new();
    private readonly ProcessRunner _processRunner = new();

    public async Task InstallAsync(
        ServerProfile profile,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken = default)
    {
        if (!profile.EulaAccepted || profile.EulaAcceptedAt is null)
        {
            throw new InvalidOperationException(
                "Die Installation darf erst nach ausdrücklicher Zustimmung zur Minecraft EULA starten.");
        }

        AppPaths.EnsureDirectories();
        EnsureTargetIsSafe(profile);
        string stagingDirectory = Path.Combine(
            AppPaths.TemporaryDirectory,
            $"Install-{profile.Id:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);

        string installLog = Path.Combine(
            AppPaths.LogsDirectory,
            $"install-{profile.Id:N}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        object logLock = new();
        using StreamWriter logWriter = new(
            installLog,
            append: true,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
        Stopwatch uiLogThrottle = Stopwatch.StartNew();
        double lastUiLogMilliseconds = -1000;
        InstallationStage currentStage = InstallationStage.Preparing;
        double currentPercentage = 2;

        void Log(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            bool reportToUi;
            lock (logLock)
            {
                logWriter.WriteLine($"[{DateTimeOffset.Now:O}] {line}");
                double now = uiLogThrottle.Elapsed.TotalMilliseconds;
                reportToUi = now - lastUiLogMilliseconds >= 125;
                if (reportToUi)
                {
                    lastUiLogMilliseconds = now;
                }
            }

            if (reportToUi)
            {
                progress.Report(new InstallationProgress(
                    currentStage,
                    currentPercentage,
                    StageDisplayName(currentStage),
                    line,
                    true));
            }
        }

        try
        {
            profile.SetupStatus = ServerSetupStatus.Installing;
            profile.LastInstallationError = null;
            progress.Report(new InstallationProgress(
                InstallationStage.Preparing,
                2,
                "Installationsumgebung wird vorbereitet …",
                stagingDirectory));

            currentStage = InstallationStage.ResolvingJava;
            currentPercentage = 8;
            progress.Report(new InstallationProgress(
                currentStage,
                currentPercentage,
                "Benötigte Java-Version wird ermittelt …"));
            MinecraftServerMetadata minecraftMetadata =
                await _versionCatalog.GetMinecraftServerMetadataAsync(
                    profile.MinecraftVersion,
                    cancellationToken);
            await EnsureCompatibleLoaderVersionAsync(
                profile,
                minecraftMetadata,
                progress,
                cancellationToken);
            string javaExecutable;
            if (profile.Platform == ServerPlatform.Cuberite)
            {
                profile.JavaMajorVersion = null;
                profile.JavaExecutablePath = null;
                javaExecutable = string.Empty;
                progress.Report(new InstallationProgress(
                    InstallationStage.ResolvingJava,
                    15,
                    "Cuberite ist nativ – keine Java-Laufzeit erforderlich."));
            }
            else
            {
                int requiredJavaMajorVersion = ResolveRequiredJavaMajorVersion(
                    profile.Platform,
                    profile.MinecraftVersion,
                    minecraftMetadata.JavaMajorVersion);
                profile.JavaMajorVersion = requiredJavaMajorVersion;
                javaExecutable = await _jdkManager.EnsureJdkAsync(
                    requiredJavaMajorVersion,
                    progress,
                    cancellationToken);
                profile.JavaExecutablePath = javaExecutable;
            }

            currentStage = InstallationStage.DownloadingServer;
            currentPercentage = 40;
            progress.Report(new InstallationProgress(
                currentStage,
                currentPercentage,
                $"{profile.Platform} {profile.MinecraftVersion} wird vorbereitet …"));

            ServerLaunchPlan launchPlan = await InstallPlatformAsync(
                profile,
                minecraftMetadata,
                javaExecutable,
                stagingDirectory,
                progress,
                Log,
                cancellationToken);
            launchPlan = launchPlan with
            {
                Arguments = launchPlan.Arguments
                    .Select(argument => argument
                        .Replace("{MIN_MEMORY}", $"{profile.MinimumMemoryMb}M")
                        .Replace("{MAX_MEMORY}", $"{profile.MaximumMemoryMb}M"))
                    .ToList()
            };

            currentStage = InstallationStage.GeneratingConfiguration;
            currentPercentage = 76;
            progress.Report(new InstallationProgress(
                currentStage,
                currentPercentage,
                "EULA, Servereigenschaften und Startskript werden erstellt …"));
            await GenerateConfigurationAsync(
                profile,
                javaExecutable,
                stagingDirectory,
                launchPlan,
                cancellationToken);

            currentStage = InstallationStage.Verifying;
            currentPercentage = 82;
            progress.Report(new InstallationProgress(
                currentStage,
                currentPercentage,
                "Kontrollierter Erststart wird durchgeführt …",
                launchPlan.ForceTerminateAfterReadiness
                    ? "Der Start wird bis zur bestätigten Netzwerkbereitschaft geprüft; Testwelten werden danach verworfen."
                    : "Der Server wird nach erfolgreichem Start automatisch mit 'stop' beendet.",
                true));
            ConcurrentQueue<string> verificationOutput = new();
            void CaptureVerificationOutput(string line)
            {
                Log(line);
                verificationOutput.Enqueue(line);
                while (verificationOutput.Count > 2_000)
                {
                    verificationOutput.TryDequeue(out _);
                }
            }

            try
            {
                string verificationExecutable = launchPlan.ExecutableRelativePath is null
                    ? javaExecutable
                    : Path.Combine(stagingDirectory, launchPlan.ExecutableRelativePath);
                await _processRunner.VerifyServerStartAsync(
                    verificationExecutable,
                    launchPlan.Arguments,
                    stagingDirectory,
                    CaptureVerificationOutput,
                    TimeSpan.FromMinutes(5),
                    cancellationToken,
                    launchPlan.ForceTerminateAfterReadiness);
            }
            catch (InvalidOperationException) when (
                IsMohist116GuavaConflict(profile, verificationOutput))
            {
                progress.Report(new InstallationProgress(
                    InstallationStage.Verifying,
                    88,
                    "Mohist-1.16.5-Bibliothekskonflikt wird automatisch repariert …",
                    "Guava 20 wird sicher durch die kompatible Guava-21-Version ersetzt.",
                    true));
                Log("Bekannter Mohist-1.16.5-Guava-Konflikt erkannt; kompatible Bibliothek wird eingerichtet.");
                await ApplyMohist116GuavaCompatibilityAsync(
                    stagingDirectory,
                    cancellationToken);

                await _processRunner.VerifyServerStartAsync(
                    javaExecutable,
                    launchPlan.Arguments,
                    stagingDirectory,
                    Log,
                    TimeSpan.FromMinutes(5),
                    cancellationToken);
            }

            if (launchPlan.ForceTerminateAfterReadiness)
            {
                CleanupVerificationWorlds(stagingDirectory, profile.LevelName);
            }

            currentStage = InstallationStage.Finalizing;
            currentPercentage = 94;
            progress.Report(new InstallationProgress(
                currentStage,
                currentPercentage,
                "Serverdateien werden in den endgültigen Ordner verschoben …"));
            MoveStagingToTarget(stagingDirectory, profile.DirectoryPath);

            profile.LaunchTarget = launchPlan.DisplayTarget;
            profile.SetupStatus = ServerSetupStatus.Ready;
            profile.InstalledAt = DateTimeOffset.Now;
            profile.LastInstallationError = null;

            progress.Report(new InstallationProgress(
                InstallationStage.Completed,
                100,
                "Server erfolgreich installiert und geprüft.",
                profile.DirectoryPath));
        }
        catch (OperationCanceledException)
        {
            profile.SetupStatus = ServerSetupStatus.PendingInstallation;
            profile.LastInstallationError = "Installation wurde abgebrochen.";
            throw;
        }
        catch (Exception exception)
        {
            profile.SetupStatus = ServerSetupStatus.Failed;
            profile.LastInstallationError = exception.Message;
            Log($"FEHLER: {exception}");
            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDirectory))
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
            }
            catch (Exception cleanupException)
            {
                Log($"Temporärer Installationsordner konnte nicht entfernt werden: {cleanupException.Message}");
            }
        }
    }

    private async Task EnsureCompatibleLoaderVersionAsync(
        ServerProfile profile,
        MinecraftServerMetadata minecraftMetadata,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        // Quilt loader releases before 0.30.0 bundle ASM 9.5. That ASM version
        // cannot read Java 25 class files (major version 69), which makes modern
        // Minecraft servers exit immediately during the verification start.
        if (profile.Platform != ServerPlatform.Quilt || minecraftMetadata.JavaMajorVersion < 25)
        {
            return;
        }

        const string minimumJava25Loader = "0.30.0";
        if (VersionCatalogService.CompareLoaderVersions(
                profile.LoaderVersion,
                minimumJava25Loader) >= 0)
        {
            return;
        }

        IReadOnlyList<LoaderVersionInfo> availableVersions =
            await _versionCatalog.GetLoaderVersionsAsync(
                ServerPlatform.Quilt,
                profile.MinecraftVersion,
                cancellationToken);
        string compatibleVersion = availableVersions
            .Where(version => VersionCatalogService.CompareLoaderVersions(
                version.Version,
                minimumJava25Loader) >= 0)
            .OrderByDescending(
                version => version.IsRecommended)
            .ThenByDescending(
                version => version.Version,
                Comparer<string>.Create(VersionCatalogService.CompareLoaderVersions))
            .Select(version => version.Version)
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"Für Minecraft {profile.MinecraftVersion} wurde kein Quilt Loader gefunden, " +
                "der Java 25 unterstützt.");

        string previousVersion = profile.LoaderVersion ?? "nicht festgelegt";
        profile.LoaderVersion = compatibleVersion;
        progress.Report(new InstallationProgress(
            InstallationStage.ResolvingJava,
            7,
            "Quilt Loader wird auf eine Java-25-kompatible Version aktualisiert …",
            $"{previousVersion} → {compatibleVersion}"));
    }

    public static int ResolveRequiredJavaMajorVersion(
        ServerPlatform platform,
        string minecraftVersion,
        int minecraftJavaMajorVersion)
    {
        // Mojang's 1.16.5 server still targets Java 8, but Mohist's Forge
        // bootstrap (including build 1238) targets class-file version 55.
        // Java 11 is therefore a platform requirement, not an MC requirement.
        if (platform == ServerPlatform.Mohist &&
            Version.TryParse(minecraftVersion.TrimStart('v'), out Version? parsed) &&
            parsed.Major == 1 && parsed.Minor == 16)
        {
            return Math.Max(11, minecraftJavaMajorVersion);
        }

        return minecraftJavaMajorVersion;
    }

    private static bool IsMohist116GuavaConflict(
        ServerProfile profile,
        IEnumerable<string> output)
    {
        if (profile.Platform != ServerPlatform.Mohist ||
            !Version.TryParse(profile.MinecraftVersion.TrimStart('v'), out Version? parsed) ||
            parsed.Major != 1 || parsed.Minor != 16)
        {
            return false;
        }

        bool hasNoSuchMethodError = false;
        bool hasImmutableMapCollector = false;
        foreach (string line in output)
        {
            hasNoSuchMethodError |= line.Contains(
                "NoSuchMethodError",
                StringComparison.OrdinalIgnoreCase);
            hasImmutableMapCollector |= line.Contains(
                "ImmutableMap.toImmutableMap",
                StringComparison.OrdinalIgnoreCase);
        }

        return hasNoSuchMethodError && hasImmutableMapCollector;
    }

    private async Task ApplyMohist116GuavaCompatibilityAsync(
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        string configPath = Path.Combine(
            workingDirectory,
            "mohist-config",
            "mohist.yml");
        if (!File.Exists(configPath))
        {
            throw new InvalidDataException(
                "Mohist hat mohist-config\\mohist.yml beim ersten Start nicht erzeugt.");
        }

        string[] configLines = await File.ReadAllLinesAsync(configPath, cancellationToken);
        bool libraryCheckFound = false;
        for (int index = 0; index < configLines.Length; index++)
        {
            string trimmed = configLines[index].TrimStart();
            if (!trimmed.StartsWith("check_libraries:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string indentation = configLines[index][..(configLines[index].Length - trimmed.Length)];
            configLines[index] = $"{indentation}check_libraries: false";
            libraryCheckFound = true;
            break;
        }

        if (!libraryCheckFound)
        {
            throw new InvalidDataException(
                "Mohists Einstellung 'check_libraries' wurde nicht gefunden.");
        }

        await File.WriteAllLinesAsync(
            configPath,
            configLines,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);

        string guavaPath = Path.Combine(
            workingDirectory,
            "libraries",
            "com",
            "google",
            "guava",
            "guava",
            "20.0",
            "guava-20.0.jar");
        await _downloadService.DownloadAsync(
            new Uri("https://repo1.maven.org/maven2/com/google/guava/guava/21.0/guava-21.0.jar"),
            guavaPath,
            expectedChecksum: "3a3d111be1be1b745edfa7d91678a12d7ed38709",
            checksumAlgorithm: "SHA1",
            cancellationToken: cancellationToken);
        SecureDownloadService.ValidateJar(guavaPath);
    }

    private async Task<ServerLaunchPlan> InstallPlatformAsync(
        ServerProfile profile,
        MinecraftServerMetadata minecraftMetadata,
        string javaExecutable,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        return profile.Platform switch
        {
            ServerPlatform.Vanilla => await InstallDirectJarAsync(
                new DownloadArtifact(
                    minecraftMetadata.ServerDownloadUrl,
                    "server.jar",
                    minecraftMetadata.ServerSha1,
                    "SHA1"),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Paper or ServerPlatform.Folia => await InstallDirectJarAsync(
                await ResolvePaperMcArtifactAsync(profile, cancellationToken),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Purpur => await InstallDirectJarAsync(
                ResolvePurpurArtifact(profile),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Pufferfish => await InstallDirectJarAsync(
                await ResolvePufferfishArtifactAsync(profile, cancellationToken),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Magma => await InstallDirectJarAsync(
                await ResolveMagmaArtifactAsync(profile, cancellationToken),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.LegacyFabric => await InstallDirectJarAsync(
                ResolveLegacyFabricArtifact(profile),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.SpongeVanilla => await InstallDirectJarAsync(
                ResolveSpongeVanillaArtifact(profile),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.SpongeForge => await InstallSpongeForgeAsync(
                profile,
                javaExecutable,
                workingDirectory,
                progress,
                log,
                cancellationToken),
            ServerPlatform.Cardboard => await InstallCardboardAsync(
                profile,
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Cuberite => await InstallCuberiteAsync(
                profile,
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.PufferfishPlus or ServerPlatform.Airplane or
                ServerPlatform.Tuinity or ServerPlatform.Banner or
                ServerPlatform.KCauldron or ServerPlatform.Cauldron or
                ServerPlatform.McpcPlus or ServerPlatform.TekkitClassic or
                ServerPlatform.BukkitForge =>
                await InstallLocalPackageAsync(
                    profile,
                    workingDirectory,
                    progress,
                    cancellationToken),
            ServerPlatform.Arclight or ServerPlatform.CatServer or
                ServerPlatform.Crucible or
                ServerPlatform.Thermos or ServerPlatform.Yatopia =>
                await InstallDirectJarAsync(
                    await ResolveProviderArtifactAsync(profile, cancellationToken),
                    workingDirectory,
                    progress,
                    cancellationToken),
            ServerPlatform.Glowstone => await InstallGlowstoneAsync(
                profile,
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Fabric => await InstallDirectJarAsync(
                await ResolveFabricArtifactAsync(profile, cancellationToken),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Mohist => await InstallDirectJarAsync(
                await ResolveMohistArtifactAsync(profile, cancellationToken),
                workingDirectory,
                progress,
                cancellationToken),
            ServerPlatform.Forge => await InstallForgeFamilyAsync(
                profile,
                javaExecutable,
                workingDirectory,
                isNeoForge: false,
                progress,
                log,
                cancellationToken),
            ServerPlatform.NeoForge => await InstallForgeFamilyAsync(
                profile,
                javaExecutable,
                workingDirectory,
                isNeoForge: true,
                progress,
                log,
                cancellationToken),
            ServerPlatform.Quilt => await InstallQuiltAsync(
                profile,
                javaExecutable,
                workingDirectory,
                progress,
                log,
                cancellationToken),
            ServerPlatform.Spigot or ServerPlatform.Bukkit => await InstallBuildToolsAsync(
                profile,
                javaExecutable,
                workingDirectory,
                progress,
                log,
                cancellationToken),
            _ => throw new NotSupportedException($"Für {profile.Platform} ist kein Installer registriert.")
        };
    }

    private async Task<ServerLaunchPlan> InstallDirectJarAsync(
        DownloadArtifact artifact,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        string destination = Path.Combine(workingDirectory, "server.jar");
        Progress<DownloadTransferProgress> downloadProgress = new(value => progress.Report(new InstallationProgress(
            InstallationStage.DownloadingServer,
            40 + value.Percentage * 0.25,
            $"{artifact.FileName} wird heruntergeladen …",
            FormatTransfer(value))));
        await _downloadService.DownloadAsync(
            artifact.Url,
            destination,
            downloadProgress,
            artifact.Checksum,
            artifact.ChecksumAlgorithm,
            cancellationToken);
        SecureDownloadService.ValidateJar(destination);
        return CreateDirectJarLaunchPlan("server.jar");
    }

    private async Task<ServerLaunchPlan> InstallGlowstoneAsync(
        ServerProfile profile,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        await InstallDirectJarAsync(
            await ResolveProviderArtifactAsync(profile, cancellationToken),
            workingDirectory,
            progress,
            cancellationToken);
        return new ServerLaunchPlan(
            "server.jar",
            [
                "-Xms{MIN_MEMORY}", "-Xmx{MAX_MEMORY}", "-Dfile.encoding=UTF-8",
                "-jar", "server.jar", "--jline", "false"
            ],
            UsesJvmArgumentFile: false,
            ForceTerminateAfterReadiness: true);
    }

    private async Task<ServerLaunchPlan> InstallCardboardAsync(
        ServerProfile profile,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<LoaderVersionInfo> fabricVersions =
            await _versionCatalog.GetLoaderVersionsAsync(
                ServerPlatform.Fabric,
                profile.MinecraftVersion,
                cancellationToken);
        string fabricLoader = fabricVersions.FirstOrDefault(version => version.IsRecommended)?.Version
                              ?? fabricVersions.FirstOrDefault()?.Version
                              ?? throw new InvalidOperationException(
                                  $"Für Minecraft {profile.MinecraftVersion} wurde kein Fabric Loader gefunden.");
        ServerProfile fabricProfile = new()
        {
            Platform = ServerPlatform.Fabric,
            MinecraftVersion = profile.MinecraftVersion,
            LoaderVersion = fabricLoader
        };
        ServerLaunchPlan launchPlan = await InstallDirectJarAsync(
            await ResolveFabricArtifactAsync(fabricProfile, cancellationToken),
            workingDirectory,
            progress,
            cancellationToken);

        string modsDirectory = Path.Combine(workingDirectory, "mods");
        Directory.CreateDirectory(modsDirectory);
        HashSet<string> installedProjects = new(StringComparer.OrdinalIgnoreCase);
        await DownloadModrinthVersionAndDependenciesAsync(
            RequireLoaderVersion(profile),
            profile.MinecraftVersion,
            modsDirectory,
            installedProjects,
            progress,
            cancellationToken);

        // Cardboard declares iCommon as required on its project page, but some
        // releases omit it from Modrinth's machine-readable dependency list.
        const string iCommonProjectId = "SVKv1SZo";
        if (!installedProjects.Contains(iCommonProjectId))
        {
            string iCommonVersion = await ResolveModrinthProjectVersionAsync(
                iCommonProjectId,
                profile.MinecraftVersion,
                cancellationToken);
            await DownloadModrinthVersionAndDependenciesAsync(
                iCommonVersion,
                profile.MinecraftVersion,
                modsDirectory,
                installedProjects,
                progress,
                cancellationToken);
        }

        return launchPlan;
    }

    private async Task<ServerLaunchPlan> InstallCuberiteAsync(
        ServerProfile profile,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        string archivePath = Path.Combine(workingDirectory, "cuberite.zip");
        Progress<DownloadTransferProgress> downloadProgress = new(value =>
            progress.Report(new InstallationProgress(
                InstallationStage.DownloadingServer,
                40 + value.Percentage * 0.25,
                "Cuberite für Windows x64 wird heruntergeladen …",
                FormatTransfer(value))));
        await _downloadService.DownloadAsync(
            new Uri("https://github.com/cuberite/cuberite/releases/download/1.7EOL/Cuberite-windows64.zip"),
            archivePath,
            downloadProgress,
            cancellationToken: cancellationToken);

        string extractedDirectory = Path.Combine(workingDirectory, "cuberite-extracted");
        SecureDownloadService.ExtractZipSafely(archivePath, extractedDirectory);
        string? executablePath = Directory.EnumerateFiles(
                extractedDirectory,
                "Cuberite.exe",
                SearchOption.AllDirectories)
            .FirstOrDefault();
        if (executablePath is null)
        {
            throw new InvalidDataException("Das offizielle Cuberite-Paket enthält keine Cuberite.exe.");
        }

        string packageRoot = Path.GetDirectoryName(executablePath)!;
        foreach (string directory in Directory.EnumerateDirectories(packageRoot))
        {
            Directory.Move(directory, Path.Combine(workingDirectory, Path.GetFileName(directory)));
        }
        foreach (string file in Directory.EnumerateFiles(packageRoot))
        {
            File.Move(file, Path.Combine(workingDirectory, Path.GetFileName(file)), overwrite: true);
        }
        Directory.Delete(extractedDirectory, recursive: true);
        File.Delete(archivePath);

        return new ServerLaunchPlan(
            "Cuberite.exe",
            [],
            UsesJvmArgumentFile: false,
            ExecutableRelativePath: "Cuberite.exe");
    }

    private async Task<ServerLaunchPlan> InstallLocalPackageAsync(
        ServerProfile profile,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        string sourcePath = profile.InstallationSourcePath is { Length: > 0 } path
            ? Path.GetFullPath(path)
            : throw new InvalidOperationException(
                $"Für {profile.Platform} wurde kein lokales Serverpaket ausgewählt.");
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException(
                "Das ausgewählte lokale Serverpaket wurde verschoben oder gelöscht.",
                sourcePath);
        }

        string extension = Path.GetExtension(sourcePath);
        progress.Report(new InstallationProgress(
            InstallationStage.InstallingServer,
            62,
            $"Lokales {profile.Platform}-Paket wird sicher importiert …",
            Path.GetFileName(sourcePath),
            true));

        if (extension.Equals(".jar", StringComparison.OrdinalIgnoreCase))
        {
            if (profile.Platform == ServerPlatform.BukkitForge)
            {
                throw new InvalidDataException(
                    "BukkitForge ist kein eigenständiges Server-JAR. Bitte wähle ein vollständiges vorkonfiguriertes Server-ZIP.");
            }
            string destination = Path.Combine(workingDirectory, "server.jar");
            await using (FileStream input = new(
                             sourcePath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             1024 * 128,
                             useAsync: true))
            await using (FileStream output = new(
                             destination,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 128,
                             useAsync: true))
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            SecureDownloadService.ValidateJar(destination);
            return CreateDirectJarLaunchPlan("server.jar");
        }

        if (!extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Lokale Serverpakete müssen eine .jar- oder .zip-Datei sein.");
        }

        string copiedArchive = Path.Combine(workingDirectory, "local-server-package.zip");
        await using (FileStream input = File.OpenRead(sourcePath))
        await using (FileStream output = File.Create(copiedArchive))
        {
            await input.CopyToAsync(output, cancellationToken);
        }
        SecureDownloadService.ExtractZipSafely(copiedArchive, workingDirectory);
        File.Delete(copiedArchive);
        FlattenSinglePackageDirectory(workingDirectory);

        string[] jarCandidates = Directory.EnumerateFiles(
                workingDirectory,
                "*.jar",
                SearchOption.AllDirectories)
            .Where(candidate =>
                !candidate.Contains(
                    $"{Path.DirectorySeparatorChar}libraries{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(candidate).Contains("sources", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(candidate).Contains("javadoc", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(candidate).Contains("installer", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(candidate => ScoreLocalServerJar(candidate, profile.Platform))
            .ThenByDescending(candidate => new FileInfo(candidate).Length)
            .ToArray();
        string launchJar = jarCandidates.FirstOrDefault()
                           ?? throw new InvalidDataException(
                               "Im lokalen ZIP wurde keine ausführbare Server-JAR gefunden.");
        SecureDownloadService.ValidateJar(launchJar);
        string relativeJar = Path.GetRelativePath(workingDirectory, launchJar);
        return CreateDirectJarLaunchPlan(relativeJar);
    }

    private static void FlattenSinglePackageDirectory(string workingDirectory)
    {
        for (int depth = 0; depth < 3; depth++)
        {
            string[] files = Directory.EnumerateFiles(workingDirectory).ToArray();
            string[] directories = Directory.EnumerateDirectories(workingDirectory).ToArray();
            if (files.Length != 0 || directories.Length != 1)
            {
                return;
            }

            string packageRoot = directories[0];
            foreach (string directory in Directory.EnumerateDirectories(packageRoot))
            {
                Directory.Move(directory, Path.Combine(workingDirectory, Path.GetFileName(directory)));
            }
            foreach (string file in Directory.EnumerateFiles(packageRoot))
            {
                File.Move(file, Path.Combine(workingDirectory, Path.GetFileName(file)));
            }
            Directory.Delete(packageRoot);
        }
    }

    private static void CleanupVerificationWorlds(string workingDirectory, string configuredWorld)
    {
        HashSet<string> worldNames = new(StringComparer.OrdinalIgnoreCase)
        {
            configuredWorld,
            configuredWorld + "_nether",
            configuredWorld + "_the_end",
            "world",
            "world_nether",
            "world_the_end"
        };
        foreach (string worldName in worldNames)
        {
            string worldPath = Path.GetFullPath(Path.Combine(workingDirectory, worldName));
            string root = Path.GetFullPath(workingDirectory)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (worldPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(worldPath))
            {
                Directory.Delete(worldPath, recursive: true);
            }
        }
    }

    private static int ScoreLocalServerJar(string path, ServerPlatform platform)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.Equals("server", StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.Contains(platform.ToString(), StringComparison.OrdinalIgnoreCase)) return 90;
        if (name.Contains("server", StringComparison.OrdinalIgnoreCase)) return 80;
        if (name.Contains("launch", StringComparison.OrdinalIgnoreCase)) return 70;
        return 10;
    }

    private async Task DownloadModrinthVersionAndDependenciesAsync(
        string versionId,
        string minecraftVersion,
        string modsDirectory,
        HashSet<string> installedProjects,
        IProgress<InstallationProgress> progress,
        CancellationToken cancellationToken)
    {
        string json = await _downloadService.GetStringAsync(
            new Uri($"https://api.modrinth.com/v2/version/{Uri.EscapeDataString(versionId)}"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string projectId = root.GetProperty("project_id").GetString()
                           ?? throw new InvalidDataException("Modrinth meldet keine Projekt-ID.");
        if (!installedProjects.Add(projectId))
        {
            return;
        }

        JsonElement? selectedFile = root.GetProperty("files").EnumerateArray()
            .FirstOrDefault(file =>
                file.TryGetProperty("primary", out JsonElement primary) && primary.GetBoolean());
        if (selectedFile is null || selectedFile.Value.ValueKind == JsonValueKind.Undefined)
        {
            selectedFile = root.GetProperty("files").EnumerateArray().FirstOrDefault();
        }
        if (selectedFile is null || selectedFile.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidDataException("Die ausgewählte Modrinth-Version enthält keine Datei.");
        }

        string fileName = Path.GetFileName(
            selectedFile.Value.GetProperty("filename").GetString() ?? "mod.jar");
        string downloadUrl = selectedFile.Value.GetProperty("url").GetString()
                             ?? throw new InvalidDataException("Modrinth meldet keine Download-URL.");
        string? sha1 = selectedFile.Value.GetProperty("hashes").TryGetProperty(
            "sha1",
            out JsonElement sha1Element)
            ? sha1Element.GetString()
            : null;
        progress.Report(new InstallationProgress(
            InstallationStage.DownloadingServer,
            68,
            $"Cardboard-Komponente {fileName} wird installiert …"));
        await _downloadService.DownloadAsync(
            new Uri(downloadUrl),
            Path.Combine(modsDirectory, fileName),
            expectedChecksum: sha1,
            checksumAlgorithm: sha1 is null ? null : "SHA1",
            cancellationToken: cancellationToken);
        SecureDownloadService.ValidateJar(Path.Combine(modsDirectory, fileName));

        foreach (JsonElement dependency in root.GetProperty("dependencies").EnumerateArray())
        {
            if (!string.Equals(
                    dependency.GetProperty("dependency_type").GetString(),
                    "required",
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? dependencyVersion = dependency.GetProperty("version_id").GetString();
            if (string.IsNullOrWhiteSpace(dependencyVersion))
            {
                string? dependencyProject = dependency.GetProperty("project_id").GetString();
                if (string.IsNullOrWhiteSpace(dependencyProject) ||
                    installedProjects.Contains(dependencyProject))
                {
                    continue;
                }
                dependencyVersion = await ResolveModrinthProjectVersionAsync(
                    dependencyProject,
                    minecraftVersion,
                    cancellationToken);
            }

            await DownloadModrinthVersionAndDependenciesAsync(
                dependencyVersion,
                minecraftVersion,
                modsDirectory,
                installedProjects,
                progress,
                cancellationToken);
        }
    }

    private async Task<string> ResolveModrinthProjectVersionAsync(
        string projectId,
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        string filters =
            $"loaders=%5B%22fabric%22%5D&game_versions=%5B%22{Uri.EscapeDataString(minecraftVersion)}%22%5D";
        string json = await _downloadService.GetStringAsync(
            new Uri($"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version?{filters}"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        string? versionId = document.RootElement.EnumerateArray()
            .Select(version => version.GetProperty("id").GetString())
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
        return versionId ?? throw new InvalidOperationException(
            $"Für Minecraft {minecraftVersion} fehlt eine erforderliche Cardboard-Abhängigkeit ({projectId}).");
    }

    private async Task<ServerLaunchPlan> InstallSpongeForgeAsync(
        ServerProfile profile,
        string javaExecutable,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        string spongeVersion = RequireLoaderVersion(profile);
        string remainder = spongeVersion.StartsWith(
            profile.MinecraftVersion + "-",
            StringComparison.OrdinalIgnoreCase)
            ? spongeVersion[(profile.MinecraftVersion.Length + 1)..]
            : throw new InvalidDataException("Die SpongeForge-Version passt nicht zur Minecraft-Version.");
        string forgeSelector = remainder.Split('-', 2)[0];
        IReadOnlyList<LoaderVersionInfo> forgeVersions =
            await _versionCatalog.GetLoaderVersionsAsync(
                ServerPlatform.Forge,
                profile.MinecraftVersion,
                cancellationToken);
        string forgePrefix = profile.MinecraftVersion + "-";
        string? forgeVersion = forgeVersions.Select(version => version.Version).FirstOrDefault(version =>
        {
            string coordinate = version.StartsWith(forgePrefix, StringComparison.OrdinalIgnoreCase)
                ? version[forgePrefix.Length..]
                : version;
            return coordinate.Equals(forgeSelector, StringComparison.OrdinalIgnoreCase) ||
                   coordinate.EndsWith("." + forgeSelector, StringComparison.OrdinalIgnoreCase);
        });
        if (forgeVersion is null)
        {
            throw new InvalidOperationException(
                $"Der von SpongeForge benötigte Forge-Build {forgeSelector} wurde nicht gefunden.");
        }

        ServerProfile forgeProfile = new()
        {
            Platform = ServerPlatform.Forge,
            MinecraftVersion = profile.MinecraftVersion,
            LoaderVersion = forgeVersion
        };
        ServerLaunchPlan launchPlan = await InstallForgeFamilyAsync(
            forgeProfile,
            javaExecutable,
            workingDirectory,
            isNeoForge: false,
            progress,
            log,
            cancellationToken);

        bool useUniversalClassifier = Version.TryParse(profile.MinecraftVersion, out Version? parsed) &&
                                      (parsed.Major > 1 || parsed.Minor >= 13);
        string classifier = useUniversalClassifier ? "-universal" : string.Empty;
        string fileName = $"spongeforge-{spongeVersion}{classifier}.jar";
        Uri artifactUrl = new(
            $"https://repo.spongepowered.org/repository/maven-releases/org/spongepowered/spongeforge/{Uri.EscapeDataString(spongeVersion)}/{fileName}");
        string? checksum = await TryGetChecksumAsync(new Uri(artifactUrl + ".sha1"), cancellationToken);
        string modsDirectory = Path.Combine(workingDirectory, "mods");
        Directory.CreateDirectory(modsDirectory);
        await _downloadService.DownloadAsync(
            artifactUrl,
            Path.Combine(modsDirectory, fileName),
            expectedChecksum: checksum,
            checksumAlgorithm: checksum is null ? null : "SHA1",
            cancellationToken: cancellationToken);
        SecureDownloadService.ValidateJar(Path.Combine(modsDirectory, fileName));
        return launchPlan;
    }

    private async Task<ServerLaunchPlan> InstallForgeFamilyAsync(
        ServerProfile profile,
        string javaExecutable,
        string workingDirectory,
        bool isNeoForge,
        IProgress<InstallationProgress> progress,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        string version = RequireLoaderVersion(profile);
        string fileName;
        Uri installerUrl;
        if (isNeoForge)
        {
            fileName = $"neoforge-{version}-installer.jar";
            installerUrl = new Uri(
                $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{version}/{fileName}");
        }
        else
        {
            fileName = $"forge-{version}-installer.jar";
            installerUrl = new Uri(
                $"https://maven.minecraftforge.net/net/minecraftforge/forge/{version}/{fileName}");
        }

        string installerPath = Path.Combine(workingDirectory, fileName);
        string? checksum = await TryGetChecksumAsync(new Uri(installerUrl + ".sha1"), cancellationToken);
        await _downloadService.DownloadAsync(
            installerUrl,
            installerPath,
            expectedChecksum: checksum,
            checksumAlgorithm: checksum is null ? null : "SHA1",
            cancellationToken: cancellationToken);
        SecureDownloadService.ValidateJar(installerPath);

        progress.Report(new InstallationProgress(
            InstallationStage.InstallingServer,
            62,
            $"{profile.Platform}-Installer wird ausgeführt …",
            IsIndeterminate: true));
        await _processRunner.RunAsync(
            javaExecutable,
            ["-jar", fileName, "--installServer"],
            workingDirectory,
            log,
            cancellationToken: cancellationToken);

        File.Delete(installerPath);
        string? winArgsPath = Directory.EnumerateFiles(
                Path.Combine(workingDirectory, "libraries"),
                "win_args.txt",
                SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (winArgsPath is null)
        {
            throw new InvalidDataException("Der Installer hat keine win_args.txt erzeugt.");
        }

        string relativeArgs = Path.GetRelativePath(workingDirectory, winArgsPath);
        return new ServerLaunchPlan(
            relativeArgs,
            ["@user_jvm_args.txt", $"@{relativeArgs}", "nogui"],
            UsesJvmArgumentFile: true);
    }

    private async Task<ServerLaunchPlan> InstallQuiltAsync(
        ServerProfile profile,
        string javaExecutable,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        const string installerFile = "quilt-installer.jar";
        await _downloadService.DownloadAsync(
            new Uri("https://quiltmc.org/api/v1/download-latest-installer/java-universal"),
            Path.Combine(workingDirectory, installerFile),
            cancellationToken: cancellationToken);
        SecureDownloadService.ValidateJar(Path.Combine(workingDirectory, installerFile));

        progress.Report(new InstallationProgress(
            InstallationStage.InstallingServer,
            62,
            "Quilt-Installer wird ausgeführt …",
            IsIndeterminate: true));
        await _processRunner.RunAsync(
            javaExecutable,
            [
                "-jar", installerFile,
                "install", "server", profile.MinecraftVersion,
                RequireLoaderVersion(profile),
                "--download-server",
                "--install-dir=."
            ],
            workingDirectory,
            log,
            cancellationToken: cancellationToken);
        File.Delete(Path.Combine(workingDirectory, installerFile));

        string launchJar = "quilt-server-launch.jar";
        if (!File.Exists(Path.Combine(workingDirectory, launchJar)))
        {
            throw new InvalidDataException("Quilt hat keine quilt-server-launch.jar erzeugt.");
        }

        return CreateDirectJarLaunchPlan(launchJar);
    }

    private async Task<ServerLaunchPlan> InstallBuildToolsAsync(
        ServerProfile profile,
        string javaExecutable,
        string workingDirectory,
        IProgress<InstallationProgress> progress,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        string gitDirectory = await _gitManager.EnsureGitDirectoryAsync(progress, cancellationToken);
        const string buildToolsFile = "BuildTools.jar";
        await _downloadService.DownloadAsync(
            new Uri("https://hub.spigotmc.org/jenkins/job/BuildTools/lastSuccessfulBuild/artifact/target/BuildTools.jar"),
            Path.Combine(workingDirectory, buildToolsFile),
            cancellationToken: cancellationToken);
        SecureDownloadService.ValidateJar(Path.Combine(workingDirectory, buildToolsFile));

        string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string gitRoot = Directory.GetParent(gitDirectory)?.FullName ?? gitDirectory;
        Dictionary<string, string> environment = new()
        {
            ["PATH"] = string.Join(Path.PathSeparator,
                Path.Combine(gitRoot, "cmd"),
                Path.Combine(gitRoot, "bin"),
                currentPath),
            ["MAVEN_OPTS"] = "-Xmx2G"
        };

        progress.Report(new InstallationProgress(
            InstallationStage.InstallingServer,
            58,
            $"{profile.Platform} wird mit BuildTools kompiliert …",
            "Dieser Schritt kann mehrere Minuten dauern.",
            true));
        List<string> buildToolsArguments =
            ["-Xmx2G", "-jar", buildToolsFile, "--rev", profile.MinecraftVersion];
        if (profile.Platform == ServerPlatform.Bukkit)
        {
            // BuildTools intentionally stopped producing CraftBukkit by default
            // for Minecraft 1.14 and newer. It must be requested explicitly.
            buildToolsArguments.Add("--compile");
            buildToolsArguments.Add("craftbukkit");
        }

        await _processRunner.RunAsync(
            javaExecutable,
            buildToolsArguments,
            workingDirectory,
            log,
            environment,
            cancellationToken);

        string pattern = profile.Platform == ServerPlatform.Spigot
            ? "spigot-*.jar"
            : "craftbukkit-*.jar";
        string? builtJar = Directory.EnumerateFiles(workingDirectory, pattern, SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (builtJar is null)
        {
            throw new InvalidDataException($"BuildTools hat keine Datei passend zu {pattern} erzeugt.");
        }

        File.Move(builtJar, Path.Combine(workingDirectory, "server.jar"), overwrite: true);
        File.Delete(Path.Combine(workingDirectory, buildToolsFile));
        SecureDownloadService.ValidateJar(Path.Combine(workingDirectory, "server.jar"));
        return CreateDirectJarLaunchPlan("server.jar");
    }

    private async Task<DownloadArtifact> ResolvePaperMcArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string project = profile.Platform == ServerPlatform.Folia ? "folia" : "paper";
        string json = await _downloadService.GetStringAsync(new Uri(
            $"https://fill.papermc.io/v3/projects/{project}/versions/{Uri.EscapeDataString(profile.MinecraftVersion)}/builds"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement? build = document.RootElement.EnumerateArray().FirstOrDefault(item =>
            item.GetProperty("id").ToString() == RequireLoaderVersion(profile));
        if (build is null || build.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException(
                $"Der ausgewählte {profile.Platform}-Build wurde nicht gefunden.");
        }

        JsonElement download = build.Value.GetProperty("downloads").GetProperty("server:default");
        return new DownloadArtifact(
            new Uri(download.GetProperty("url").GetString()!),
            download.GetProperty("name").GetString() ?? "paper.jar",
            download.GetProperty("checksums").GetProperty("sha256").GetString(),
            "SHA256");
    }

    private static DownloadArtifact ResolvePurpurArtifact(ServerProfile profile) =>
        new(
            new Uri(
                $"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(profile.MinecraftVersion)}/{Uri.EscapeDataString(RequireLoaderVersion(profile))}/download"),
            $"purpur-{profile.MinecraftVersion}-{RequireLoaderVersion(profile)}.jar");

    private async Task<DownloadArtifact> ResolveProviderArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        ProviderArtifact artifact = await _providerArtifacts.ResolveAsync(
            profile.Platform,
            RequireLoaderVersion(profile),
            cancellationToken);
        return new DownloadArtifact(
            artifact.DownloadUrl,
            artifact.FileName,
            artifact.Checksum,
            artifact.ChecksumAlgorithm);
    }

    private async Task<DownloadArtifact> ResolvePufferfishArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string jobVersion = string.Join('.', profile.MinecraftVersion.Split('.').Take(2));
        string json = await _downloadService.GetStringAsync(new Uri(
            $"https://ci.pufferfish.host/job/Pufferfish-{Uri.EscapeDataString(jobVersion)}/api/json?tree=builds%5Bnumber,result,artifacts%5B*%5D%5D"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement? build = document.RootElement.GetProperty("builds").EnumerateArray()
            .FirstOrDefault(item =>
                item.GetProperty("number").ToString() == RequireLoaderVersion(profile) &&
                string.Equals(item.GetProperty("result").GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase));
        if (build is null || build.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException("Der ausgewählte Pufferfish-Build wurde nicht gefunden.");
        }

        JsonElement? artifact = build.Value.GetProperty("artifacts").EnumerateArray()
            .FirstOrDefault(item =>
                (item.GetProperty("fileName").GetString() ?? string.Empty)
                .Contains($"-{profile.MinecraftVersion}-", StringComparison.OrdinalIgnoreCase));
        if (artifact is null || artifact.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException("Pufferfish meldet für diesen Build keine passende Server-JAR.");
        }

        string relativePath = artifact.Value.GetProperty("relativePath").GetString()
                              ?? throw new InvalidOperationException("Pufferfish meldet keinen Artefaktpfad.");
        string fileName = artifact.Value.GetProperty("fileName").GetString() ?? "pufferfish.jar";
        return new DownloadArtifact(
            new Uri($"https://ci.pufferfish.host/job/Pufferfish-{jobVersion}/{RequireLoaderVersion(profile)}/artifact/{relativePath}"),
            fileName);
    }

    private async Task<DownloadArtifact> ResolveMagmaArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string version = RequireLoaderVersion(profile);
        string json = await _downloadService.GetStringAsync(
            new Uri($"https://magmafoundation.org/api/versions/{Uri.EscapeDataString(version)}"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        string url = document.RootElement.GetProperty("launcherUrl").GetString()
                     ?? throw new InvalidOperationException("Magma meldet keine Launcher-JAR.");
        return new DownloadArtifact(new Uri(url), $"magma-{version}-launcher.jar");
    }

    private async Task<DownloadArtifact> ResolveBannerArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string buildNumber = RequireLoaderVersion(profile);
        string json = await _downloadService.GetStringAsync(new Uri(
            $"https://mohistmc.com/api/v2/projects/banner/{Uri.EscapeDataString(profile.MinecraftVersion)}/builds"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement? build = document.RootElement.GetProperty("builds").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("number").ToString() == buildNumber);
        if (build is null || build.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException("Der ausgewählte Banner-Build wurde nicht gefunden.");
        }

        string url = build.Value.GetProperty("url").GetString()
                     ?? $"https://mohistmc.com/api/v2/projects/banner/{profile.MinecraftVersion}/builds/{buildNumber}/download";
        return new DownloadArtifact(
            new Uri(url),
            $"banner-{profile.MinecraftVersion}-{buildNumber}.jar",
            build.Value.TryGetProperty("fileSha256", out JsonElement sha256) ? sha256.GetString() : null,
            "SHA256");
    }

    private static DownloadArtifact ResolveLegacyFabricArtifact(ServerProfile profile)
    {
        const string installerVersion = "1.1.1";
        return new DownloadArtifact(
            new Uri(
                $"https://meta.legacyfabric.net/v2/versions/loader/{Uri.EscapeDataString(profile.MinecraftVersion)}/{Uri.EscapeDataString(RequireLoaderVersion(profile))}/{installerVersion}/server/jar"),
            $"legacy-fabric-server-{profile.MinecraftVersion}-{RequireLoaderVersion(profile)}.jar");
    }

    private static DownloadArtifact ResolveSpongeVanillaArtifact(ServerProfile profile)
    {
        string version = RequireLoaderVersion(profile);
        return new DownloadArtifact(
            new Uri(
                $"https://repo.spongepowered.org/repository/maven-releases/org/spongepowered/spongevanilla/{Uri.EscapeDataString(version)}/spongevanilla-{Uri.EscapeDataString(version)}-universal.jar"),
            $"spongevanilla-{version}.jar");
    }

    private async Task<DownloadArtifact> ResolveFabricArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string json = await _downloadService.GetStringAsync(
            new Uri("https://meta.fabricmc.net/v2/versions/installer"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement installer = document.RootElement.EnumerateArray()
            .FirstOrDefault(item => item.TryGetProperty("stable", out JsonElement stable) && stable.GetBoolean());
        if (installer.ValueKind == JsonValueKind.Undefined)
        {
            installer = document.RootElement[0];
        }

        string installerVersion = installer.GetProperty("version").GetString()
                                  ?? throw new InvalidOperationException("Fabric meldet keine Installer-Version.");
        Uri url = new(
            $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(profile.MinecraftVersion)}/{Uri.EscapeDataString(RequireLoaderVersion(profile))}/{Uri.EscapeDataString(installerVersion)}/server/jar");
        return new DownloadArtifact(url, "fabric-server-launch.jar");
    }

    private async Task<DownloadArtifact> ResolveMohistArtifactAsync(
        ServerProfile profile,
        CancellationToken cancellationToken)
    {
        string json = await _downloadService.GetStringAsync(new Uri(
            $"https://mohistmc.com/api/v2/projects/mohist/{Uri.EscapeDataString(profile.MinecraftVersion)}/builds"),
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        string selected = RequireLoaderVersion(profile);
        JsonElement? build = document.RootElement.GetProperty("builds").EnumerateArray().FirstOrDefault(item =>
            item.TryGetProperty("number", out JsonElement number)
                ? number.ToString() == selected
                : item.TryGetProperty("id", out JsonElement id) &&
                  (id.GetString() == selected || id.GetString()?.StartsWith(selected, StringComparison.OrdinalIgnoreCase) == true));
        if (build is null || build.Value.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException("Der ausgewählte Mohist-Build wurde nicht gefunden.");
        }

        bool isNumericBuild = build.Value.TryGetProperty("number", out JsonElement buildNumber);
        Uri downloadUrl = isNumericBuild
            ? new Uri(
                $"https://mohistmc.com/builds-raw/Mohist-{Uri.EscapeDataString(profile.MinecraftVersion)}/Mohist-{Uri.EscapeDataString(profile.MinecraftVersion)}-{buildNumber}.jar")
            : new Uri(build.Value.GetProperty("url").GetString()!);
        return new DownloadArtifact(
            downloadUrl,
            "mohist-server.jar",
            build.Value.TryGetProperty("fileSha256", out JsonElement sha256) ? sha256.GetString() : null,
            "SHA256");
    }

    private async Task GenerateConfigurationAsync(
        ServerProfile profile,
        string javaExecutable,
        string workingDirectory,
        ServerLaunchPlan launchPlan,
        CancellationToken cancellationToken)
    {
        UTF8Encoding encoding = new(encoderShouldEmitUTF8Identifier: false);
        string eula =
            $"# Accepted in WolfServers at {profile.EulaAcceptedAt:O}\r\n" +
            "# https://aka.ms/MinecraftEULA\r\n" +
            "eula=true\r\n";
        await File.WriteAllTextAsync(Path.Combine(workingDirectory, "eula.txt"), eula, encoding, cancellationToken);

        string properties =
            $"server-port={profile.Port}\r\n" +
            $"level-name={EscapePropertyValue(profile.LevelName)}\r\n" +
            $"motd={EscapePropertyValue(profile.Name)} powered by WolfServers\r\n" +
            "online-mode=true\r\n" +
            "enable-status=true\r\n";
        await File.WriteAllTextAsync(
            Path.Combine(workingDirectory, "server.properties"),
            properties,
            encoding,
            cancellationToken);

        if (profile.Platform == ServerPlatform.Cuberite)
        {
            string settingsPath = Path.Combine(workingDirectory, "settings.ini");
            string settings = File.Exists(settingsPath)
                ? await File.ReadAllTextAsync(settingsPath, cancellationToken)
                : "[Server]\r\nPorts=25565\r\nDescription=Cuberite Server\r\n\r\n[Authentication]\r\nAuthenticate=1\r\n\r\n[Worlds]\r\nDefaultWorld=world\r\n";
            settings = ReplaceIniValue(settings, "Ports", profile.Port.ToString());
            settings = ReplaceIniValue(settings, "Description", profile.Name + " powered by WolfServers");
            settings = ReplaceIniValue(settings, "DefaultWorld", profile.LevelName);
            settings = ReplaceIniValue(settings, "Authenticate", "1");
            await File.WriteAllTextAsync(settingsPath, settings, encoding, cancellationToken);
        }

        if (profile.Platform is ServerPlatform.Forge or ServerPlatform.Fabric or
            ServerPlatform.LegacyFabric or ServerPlatform.NeoForge or ServerPlatform.Quilt or
            ServerPlatform.Mohist or ServerPlatform.Magma or ServerPlatform.Banner or
            ServerPlatform.Arclight or ServerPlatform.CatServer or ServerPlatform.Crucible or
            ServerPlatform.Thermos or ServerPlatform.SpongeForge or
            ServerPlatform.SpongeVanilla or ServerPlatform.Cardboard or
            ServerPlatform.KCauldron or ServerPlatform.Cauldron or
            ServerPlatform.McpcPlus or ServerPlatform.TekkitClassic or
            ServerPlatform.BukkitForge)
        {
            Directory.CreateDirectory(Path.Combine(workingDirectory, "mods"));
        }

        if (profile.Platform is ServerPlatform.Paper or ServerPlatform.Purpur or
            ServerPlatform.Folia or ServerPlatform.Spigot or ServerPlatform.Bukkit or
            ServerPlatform.Pufferfish or ServerPlatform.Mohist or ServerPlatform.Magma or
            ServerPlatform.Banner or ServerPlatform.Arclight or ServerPlatform.CatServer or
            ServerPlatform.Glowstone or ServerPlatform.Crucible or ServerPlatform.Thermos or
            ServerPlatform.Yatopia or ServerPlatform.SpongeForge or ServerPlatform.Cardboard)
        {
            Directory.CreateDirectory(Path.Combine(workingDirectory, "plugins"));
        }

        if (profile.Platform is ServerPlatform.PufferfishPlus or ServerPlatform.Airplane or
            ServerPlatform.Tuinity or ServerPlatform.KCauldron or ServerPlatform.Cauldron or
            ServerPlatform.McpcPlus or ServerPlatform.TekkitClassic or
            ServerPlatform.BukkitForge)
        {
            Directory.CreateDirectory(Path.Combine(workingDirectory, "plugins"));
        }

        if (launchPlan.UsesJvmArgumentFile)
        {
            string userArguments =
                $"-Xms{profile.MinimumMemoryMb}M\r\n" +
                $"-Xmx{profile.MaximumMemoryMb}M\r\n" +
                "-Dfile.encoding=UTF-8\r\n";
            await File.WriteAllTextAsync(
                Path.Combine(workingDirectory, "user_jvm_args.txt"),
                userArguments,
                encoding,
                cancellationToken);
        }

        string commandArguments = string.Join(" ", launchPlan.Arguments.Select(QuoteBatchArgument));
        string startScript;
        if (launchPlan.ExecutableRelativePath is not null)
        {
            string nativeExecutable = launchPlan.ExecutableRelativePath.Replace('/', '\\');
            startScript =
                "@echo off\r\n" +
                "chcp 65001 >nul\r\n" +
                $"title WolfServers - {EscapeBatchTitle(profile.Name)}\r\n" +
                "pushd \"%~dp0\"\r\n" +
                $"\"%~dp0{nativeExecutable}\" {commandArguments}\r\n" +
                "set \"EXIT_CODE=%ERRORLEVEL%\"\r\n" +
                "echo.\r\n" +
                "echo [WolfServers] Server beendet. Code: %EXIT_CODE%\r\n" +
                "pause\r\n" +
                "exit /b %EXIT_CODE%\r\n";
        }
        else
        {
            string relativeJava = Path.GetRelativePath(profile.DirectoryPath, javaExecutable).Replace('/', '\\');
            startScript =
            "@echo off\r\n" +
            "chcp 65001 >nul\r\n" +
            $"title WolfServers - {EscapeBatchTitle(profile.Name)}\r\n" +
            "pushd \"%~dp0\"\r\n" +
            $"set \"JAVA_EXE=%~dp0{relativeJava}\"\r\n" +
            "if not exist \"%JAVA_EXE%\" (\r\n" +
            "  echo [WolfServers] Die konfigurierte Java-Version wurde nicht gefunden.\r\n" +
            "  pause\r\n" +
            "  exit /b 1\r\n" +
            ")\r\n" +
            $"\"%JAVA_EXE%\" {commandArguments}\r\n" +
            "set \"EXIT_CODE=%ERRORLEVEL%\"\r\n" +
            "echo.\r\n" +
            "echo [WolfServers] Server beendet. Code: %EXIT_CODE%\r\n" +
            "pause\r\n" +
            "exit /b %EXIT_CODE%\r\n";
        }
        await File.WriteAllTextAsync(
            Path.Combine(workingDirectory, "start.bat"),
            startScript,
            encoding,
            cancellationToken);

        object installManifest = new
        {
            profile.Id,
            profile.Platform,
            profile.MinecraftVersion,
            profile.LoaderVersion,
            JavaMajorVersion = profile.JavaMajorVersion,
            InstalledAt = DateTimeOffset.Now,
            LaunchTarget = launchPlan.DisplayTarget
        };
        await File.WriteAllTextAsync(
            Path.Combine(workingDirectory, "wolfservers-install.json"),
            JsonSerializer.Serialize(installManifest, new JsonSerializerOptions { WriteIndented = true }),
            encoding,
            cancellationToken);
    }

    private static ServerLaunchPlan CreateDirectJarLaunchPlan(string jarFile) =>
        new(
            jarFile,
            ["-Xms{MIN_MEMORY}", "-Xmx{MAX_MEMORY}", "-Dfile.encoding=UTF-8", "-jar", jarFile, "nogui"],
            UsesJvmArgumentFile: false);

    private static void EnsureTargetIsSafe(ServerProfile profile)
    {
        string target = Path.GetFullPath(profile.DirectoryPath);
        string serverRoot = Path.GetFullPath(AppPaths.ServersDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(serverRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Der Serverpfad liegt außerhalb von Storage\\Server.");
        }

        Directory.CreateDirectory(target);
        string[] unexpectedItems = Directory.EnumerateFileSystemEntries(target)
            .Where(path => !Path.GetFileName(path).Equals("wolfserver.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (unexpectedItems.Length > 0)
        {
            throw new InvalidOperationException(
                "Der Serverordner enthält bereits Dateien. WolfServers überschreibt keine vorhandene Installation.");
        }
    }

    private static void MoveStagingToTarget(string stagingDirectory, string targetDirectory)
    {
        List<string> movedDestinations = [];
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(stagingDirectory))
            {
                string destination = Path.Combine(targetDirectory, Path.GetFileName(directory));
                if (Directory.Exists(destination) || File.Exists(destination))
                {
                    throw new IOException($"Das Installationsziel {destination} existiert bereits.");
                }

                MoveWithRetry(() => Directory.Move(directory, destination));
                movedDestinations.Add(destination);
            }

            foreach (string file in Directory.EnumerateFiles(stagingDirectory))
            {
                string destination = Path.Combine(targetDirectory, Path.GetFileName(file));
                if (Directory.Exists(destination) || File.Exists(destination))
                {
                    throw new IOException($"Das Installationsziel {destination} existiert bereits.");
                }

                MoveWithRetry(() => File.Move(file, destination));
                movedDestinations.Add(destination);
            }
        }
        catch
        {
            // The target directory was verified empty (apart from wolfserver.json)
            // before installation. Remove only entries moved by this operation so
            // a failed finalization never leaves an unusable partial server behind.
            foreach (string destination in movedDestinations.AsEnumerable().Reverse())
            {
                try
                {
                    if (Directory.Exists(destination))
                    {
                        Directory.Delete(destination, recursive: true);
                    }
                    else if (File.Exists(destination))
                    {
                        File.Delete(destination);
                    }
                }
                catch
                {
                    // Preserve the original finalization exception.
                }
            }

            throw;
        }
    }

    private static void MoveWithRetry(Action move)
    {
        const int maximumAttempts = 20;
        for (int attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            try
            {
                move();
                return;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == maximumAttempts)
                {
                    throw;
                }

                // Java has exited, but Windows Defender/indexing can retain a new
                // world file handle briefly. The installer runs off the UI thread.
                Thread.Sleep(250);
            }
        }
    }

    private static string RequireLoaderVersion(ServerProfile profile) =>
        string.IsNullOrWhiteSpace(profile.LoaderVersion)
            ? throw new InvalidOperationException("Es wurde keine Loader-/Build-Version gespeichert.")
            : profile.LoaderVersion;

    private async Task<string?> TryGetChecksumAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            return (await _downloadService.GetStringAsync(uri, cancellationToken)).Trim().Split(' ')[0];
        }
        catch
        {
            return null;
        }
    }

    private static string EscapePropertyValue(string value) =>
        value.Replace("\\", "\\\\").Replace("\r", string.Empty).Replace("\n", "\\n");

    private static string EscapeBatchTitle(string value) =>
        value.Replace("&", "and").Replace("|", "-").Replace("<", "-").Replace(">", "-")
            .Replace("^", "-").Replace("%", "%%");

    private static string ReplaceIniValue(string content, string key, string value)
    {
        string safeValue = value.Replace("\r", string.Empty).Replace("\n", " ");
        string pattern = $@"(?im)^{System.Text.RegularExpressions.Regex.Escape(key)}\s*=.*$";
        if (System.Text.RegularExpressions.Regex.IsMatch(content, pattern))
        {
            return new System.Text.RegularExpressions.Regex(pattern).Replace(
                content,
                $"{key}={safeValue}",
                1);
        }

        return content.TrimEnd() + $"\r\n{key}={safeValue}\r\n";
    }

    private static string FormatTransfer(DownloadTransferProgress progress) =>
        $"{progress.Percentage:0}% · {FormatBytes(progress.BytesPerSecond)}/s · " +
        $"{FormatBytes(progress.BytesReceived)} / {FormatBytes(progress.TotalBytes ?? 0)}";

    private static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        int unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }

        return $"{bytes:0.0} {units[unit]}";
    }

    private static string QuoteBatchArgument(string argument)
    {
        return argument.Contains(' ') ? $"\"{argument.Replace("\"", "\"\"")}\"" : argument;
    }

    private static string StageDisplayName(InstallationStage stage) => stage switch
    {
        InstallationStage.InstallingServer => "Server wird installiert …",
        InstallationStage.Verifying => "Server wird geprüft …",
        _ => "Installation läuft …"
    };

    private sealed record ServerLaunchPlan(
        string DisplayTarget,
        IReadOnlyList<string> Arguments,
        bool UsesJvmArgumentFile,
        string? ExecutableRelativePath = null,
        bool ForceTerminateAfterReadiness = false);
}
