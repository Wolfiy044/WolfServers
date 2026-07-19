using System.IO;
using System.Text.Json;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class JsonServerRepository
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<ServerProfile>> LoadAsync(CancellationToken cancellationToken = default)
    {
        AppPaths.EnsureDirectories();

        if (!File.Exists(AppPaths.ServersIndexFile))
        {
            return Array.Empty<ServerProfile>();
        }

        await using FileStream stream = File.OpenRead(AppPaths.ServersIndexFile);
        return await JsonSerializer.DeserializeAsync<List<ServerProfile>>(
                   stream,
                   SerializerOptions,
                   cancellationToken)
               ?? [];
    }

    public async Task SaveAsync(
        IEnumerable<ServerProfile> servers,
        CancellationToken cancellationToken = default)
    {
        AppPaths.EnsureDirectories();
        string temporaryFile = AppPaths.ServersIndexFile + ".tmp";

        await using (FileStream stream = File.Create(temporaryFile))
        {
            await JsonSerializer.SerializeAsync(
                stream,
                servers,
                SerializerOptions,
                cancellationToken);
        }

        File.Move(temporaryFile, AppPaths.ServersIndexFile, overwrite: true);
    }

    public async Task SaveProfileSnapshotAsync(
        ServerProfile server,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(server.DirectoryPath);
        string targetFile = Path.Combine(server.DirectoryPath, "wolfserver.json");
        string temporaryFile = targetFile + ".tmp";

        await using (FileStream stream = File.Create(temporaryFile))
        {
            await JsonSerializer.SerializeAsync(
                stream,
                server,
                SerializerOptions,
                cancellationToken);
        }

        File.Move(temporaryFile, targetFile, overwrite: true);
    }

    public async Task UpsertAsync(
        ServerProfile server,
        CancellationToken cancellationToken = default)
    {
        List<ServerProfile> servers = (await LoadAsync(cancellationToken)).ToList();
        int index = servers.FindIndex(existing => existing.Id == server.Id);
        if (index >= 0) servers[index] = server;
        else servers.Add(server);
        await SaveAsync(servers, cancellationToken);
        await SaveProfileSnapshotAsync(server, cancellationToken);
    }
}
