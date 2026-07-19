using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Diagnostics;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class SecureDownloadService
{
    private static readonly HttpClient HttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        HttpClient client = new() { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "WolfServers-ControlCenter/0.3 (local Windows server manager)");
        return client;
    }

    public async Task DownloadAsync(
        Uri url,
        string destinationPath,
        IProgress<DownloadTransferProgress>? progress = null,
        string? expectedChecksum = null,
        string? checksumAlgorithm = null,
        CancellationToken cancellationToken = default)
    {
        string? directory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("Der Downloadpfad benötigt einen übergeordneten Ordner.", nameof(destinationPath));
        }

        Directory.CreateDirectory(directory);
        string partialPath = destinationPath + ".part";
        if (File.Exists(partialPath))
        {
            File.Delete(partialPath);
        }

        try
        {
            using HttpResponseMessage response = await HttpClient.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();
            long? totalLength = response.Content.Headers.ContentLength;
            Stopwatch stopwatch = Stopwatch.StartNew();
            double lastProgressReportMilliseconds = -1000;

            long received = 0;
            {
                await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using FileStream output = new(
                    partialPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1024 * 128,
                    useAsync: true);

                byte[] buffer = new byte[1024 * 128];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;
                    if (totalLength is > 0)
                    {
                        double now = stopwatch.Elapsed.TotalMilliseconds;
                        if (now - lastProgressReportMilliseconds >= 100 || received == totalLength.Value)
                        {
                            lastProgressReportMilliseconds = now;
                            progress?.Report(new DownloadTransferProgress(
                                received * 100d / totalLength.Value,
                                received,
                                totalLength,
                                received / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001)));
                        }
                    }
                }

                await output.FlushAsync(cancellationToken);
            }

            if (totalLength is > 0 && received != totalLength.Value)
            {
                throw new InvalidDataException(
                    $"Der Download ist unvollständig ({received} von {totalLength.Value} Bytes)." );
            }

            if (!string.IsNullOrWhiteSpace(expectedChecksum))
            {
                string actualChecksum = await ComputeChecksumAsync(
                    partialPath,
                    checksumAlgorithm ?? "SHA256",
                    cancellationToken);
                if (!actualChecksum.Equals(expectedChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Prüfsumme ungültig. Erwartet: {expectedChecksum}; erhalten: {actualChecksum}." );
                }
            }

            File.Move(partialPath, destinationPath, overwrite: true);
            progress?.Report(new DownloadTransferProgress(
                100,
                received,
                totalLength,
                received / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001)));
        }
        catch
        {
            if (File.Exists(partialPath))
            {
                File.Delete(partialPath);
            }

            throw;
        }
    }

    public async Task<string> GetStringAsync(Uri url, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await HttpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public static void ValidateJar(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count == 0)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} ist kein gültiges JAR-Archiv.");
        }
    }

    public static void ExtractZipSafely(string archivePath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        string destinationRoot = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!destinationPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Das Archiv enthält einen unsicheren Dateipfad.");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    private static async Task<string> ComputeChecksumAsync(
        string path,
        string algorithm,
        CancellationToken cancellationToken)
    {
        using HashAlgorithm hashAlgorithm = algorithm.ToUpperInvariant() switch
        {
            "SHA1" => SHA1.Create(),
            "SHA256" => SHA256.Create(),
            _ => throw new NotSupportedException($"Prüfsummenalgorithmus {algorithm} wird nicht unterstützt.")
        };
        await using FileStream stream = File.OpenRead(path);
        byte[] hash = await hashAlgorithm.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
