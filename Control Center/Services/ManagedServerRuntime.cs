using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class ManagedServerRuntime : IDisposable
{
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<ServerConsoleLine> _history = new();
    private Process? _process;
    private StreamWriter? _runtimeLog;
    private Timer? _metricsTimer;
    private bool _intentionalStop;
    private bool _disposed;
    private DateTimeOffset? _startedAt;
    private TimeSpan _previousCpuTime;
    private DateTimeOffset _previousCpuSample;

    public ManagedServerRuntime(ServerProfile profile)
    {
        Profile = profile;
    }

    public ServerProfile Profile { get; }
    public ServerRuntimeState State { get; private set; } = ServerRuntimeState.Stopped;
    public string? CurrentLogPath { get; private set; }
    public bool IsProcessAlive => _process is { HasExited: false };

    public event EventHandler<ServerConsoleLine>? OutputReceived;
    public event EventHandler<ServerRuntimeStateChanged>? StateChanged;
    public event EventHandler<ServerRuntimeMetrics>? MetricsUpdated;

    public IReadOnlyList<ServerConsoleLine> GetHistory() => _history.ToArray();

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _controlGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (_process is { HasExited: false })
            {
                return;
            }
            if (Profile.SetupStatus != ServerSetupStatus.Ready)
            {
                throw new InvalidOperationException("Der Server ist noch nicht vollständig installiert.");
            }

            ProcessStartInfo startInfo = CreateStartInfo(Profile);
            AppPaths.EnsureDirectories();
            CurrentLogPath = Path.Combine(
                AppPaths.LogsDirectory,
                $"runtime-{Profile.Id:N}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            _runtimeLog = new StreamWriter(
                CurrentLogPath,
                append: true,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };

            _intentionalStop = false;
            ChangeState(ServerRuntimeState.Starting, detail: "Serverprozess wird gestartet.");
            Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
            process.Exited += Process_Exited;
            if (!process.Start())
            {
                throw new InvalidOperationException("Windows konnte den Serverprozess nicht starten.");
            }

            _process = process;
            _startedAt = DateTimeOffset.Now;
            _previousCpuTime = TimeSpan.Zero;
            _previousCpuSample = DateTimeOffset.Now;
            Profile.LastStartedAt = _startedAt;
            Emit($"[WolfServers] Prozess {process.Id} gestartet.", wolfServers: true);

            _ = PumpAsync(process.StandardOutput, isError: false);
            _ = PumpAsync(process.StandardError, isError: true);
            _metricsTimer = new Timer(SampleMetrics, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
            _ = PromoteToRunningAfterDelayAsync(process);
        }
        catch
        {
            if (_process is null || _process.HasExited)
            {
                ChangeState(ServerRuntimeState.Crashed, detail: "Start fehlgeschlagen.");
                DisposeProcessResources();
            }
            throw;
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public async Task SendCommandAsync(
        string command,
        CancellationToken cancellationToken = default)
    {
        string trimmed = command.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        Process process = _process is { HasExited: false } running
            ? running
            : throw new InvalidOperationException("Der Server läuft nicht.");
        await process.StandardInput.WriteLineAsync(trimmed.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
        Emit($"> {trimmed}", wolfServers: true);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _controlGate.WaitAsync(cancellationToken);
        try
        {
            Process? process = _process;
            if (process is null || process.HasExited)
            {
                ChangeState(ServerRuntimeState.Stopped);
                return;
            }

            _intentionalStop = true;
            ChangeState(ServerRuntimeState.Stopping, detail: "Stop-Befehl wurde gesendet.");
            try
            {
                await process.StandardInput.WriteLineAsync("stop".AsMemory(), cancellationToken);
                await process.StandardInput.FlushAsync(cancellationToken);
            }
            catch (IOException)
            {
                // The process may have closed stdin while shutting down.
            }

            using CancellationTokenSource timeoutSource =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Emit("[WolfServers] Stop-Zeitlimit erreicht; Prozess wird sicher beendet.", isError: true, wolfServers: true);
                KillProcess(process);
                await process.WaitForExitAsync(cancellationToken);
            }
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken);
        await StartAsync(cancellationToken);
    }

    public async Task ForceKillAsync(CancellationToken cancellationToken = default)
    {
        await _controlGate.WaitAsync(cancellationToken);
        try
        {
            Process? process = _process;
            if (process is null || process.HasExited)
            {
                ChangeState(ServerRuntimeState.Stopped);
                return;
            }

            _intentionalStop = true;
            ChangeState(ServerRuntimeState.Stopping, detail: "Sofortiges Beenden angefordert.");
            Emit("[WolfServers] Prozess wird zwangsweise beendet.", isError: true, wolfServers: true);
            KillProcess(process);
            await process.WaitForExitAsync(cancellationToken);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    private static ProcessStartInfo CreateStartInfo(ServerProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.DirectoryPath) ||
            !Directory.Exists(profile.DirectoryPath))
        {
            throw new DirectoryNotFoundException("Der Serverordner wurde nicht gefunden.");
        }
        if (string.IsNullOrWhiteSpace(profile.LaunchTarget))
        {
            throw new InvalidOperationException("Dem Serverprofil fehlt das Startziel.");
        }

        ProcessStartInfo startInfo = new()
        {
            WorkingDirectory = profile.DirectoryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (profile.Platform == ServerPlatform.Cuberite ||
            profile.LaunchTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string executable = Path.GetFullPath(Path.Combine(profile.DirectoryPath, profile.LaunchTarget));
            EnsureInsideServerDirectory(profile.DirectoryPath, executable);
            if (!File.Exists(executable))
            {
                throw new FileNotFoundException("Das native Serverprogramm wurde nicht gefunden.", executable);
            }
            startInfo.FileName = executable;
            return startInfo;
        }

        string javaExecutable = profile.JavaExecutablePath is { Length: > 0 } java
            ? Path.GetFullPath(java)
            : throw new InvalidOperationException("Dem Serverprofil fehlt die Java-Laufzeit.");
        if (!File.Exists(javaExecutable))
        {
            throw new FileNotFoundException("Die konfigurierte Java-Laufzeit wurde nicht gefunden.", javaExecutable);
        }
        startInfo.FileName = javaExecutable;

        string launchTarget = profile.LaunchTarget.Replace('/', Path.DirectorySeparatorChar);
        if (launchTarget.EndsWith("_args.txt", StringComparison.OrdinalIgnoreCase) ||
            launchTarget.EndsWith("win_args.txt", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add("@user_jvm_args.txt");
            startInfo.ArgumentList.Add($"@{launchTarget}");
            startInfo.ArgumentList.Add("nogui");
        }
        else
        {
            string launchPath = Path.GetFullPath(Path.Combine(profile.DirectoryPath, launchTarget));
            EnsureInsideServerDirectory(profile.DirectoryPath, launchPath);
            if (!File.Exists(launchPath))
            {
                throw new FileNotFoundException("Die Server-JAR wurde nicht gefunden.", launchPath);
            }
            startInfo.ArgumentList.Add($"-Xms{profile.MinimumMemoryMb}M");
            startInfo.ArgumentList.Add($"-Xmx{profile.MaximumMemoryMb}M");
            startInfo.ArgumentList.Add("-Dfile.encoding=UTF-8");
            startInfo.ArgumentList.Add("-jar");
            startInfo.ArgumentList.Add(launchTarget);
            if (profile.Platform == ServerPlatform.Glowstone)
            {
                startInfo.ArgumentList.Add("--jline");
                startInfo.ArgumentList.Add("false");
            }
            else
            {
                startInfo.ArgumentList.Add("nogui");
            }
        }

        return startInfo;
    }

    private async Task PumpAsync(StreamReader reader, bool isError)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                Emit(line, isError);
                if (IsReadyLine(line) && State == ServerRuntimeState.Starting)
                {
                    ChangeState(ServerRuntimeState.Running, detail: "Server ist bereit.");
                }
            }
        }
        catch (Exception exception) when (_process is null || _process.HasExited)
        {
            Emit($"[WolfServers] Ausgabestrom beendet: {exception.Message}", true, true);
        }
    }

    private async Task PromoteToRunningAfterDelayAsync(Process process)
    {
        await Task.Delay(TimeSpan.FromSeconds(12));
        if (_process == process && !process.HasExited && State == ServerRuntimeState.Starting)
        {
            ChangeState(ServerRuntimeState.Running, detail: "Serverprozess läuft.");
        }
    }

    private void Process_Exited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
        {
            return;
        }

        int? exitCode = null;
        try { exitCode = process.ExitCode; } catch { }
        bool clean = _intentionalStop;
        ChangeState(
            clean ? ServerRuntimeState.Stopped : ServerRuntimeState.Crashed,
            exitCode,
            clean ? "Server wurde beendet." : $"Serverprozess endete unerwartet (Code {exitCode}).");
        Emit(
            clean
                ? "[WolfServers] Server wurde beendet."
                : $"[WolfServers] Serverprozess beendet (Code {exitCode}).",
            isError: !clean,
            wolfServers: true);
        DisposeProcessResources();
    }

    private void SampleMetrics(object? state)
    {
        Process? process = _process;
        if (process is null || process.HasExited)
        {
            return;
        }

        try
        {
            process.Refresh();
            DateTimeOffset now = DateTimeOffset.Now;
            TimeSpan cpuTime = process.TotalProcessorTime;
            double elapsed = Math.Max((now - _previousCpuSample).TotalSeconds, 0.001);
            double cpu = (cpuTime - _previousCpuTime).TotalSeconds / elapsed /
                         Environment.ProcessorCount * 100d;
            _previousCpuTime = cpuTime;
            _previousCpuSample = now;
            MetricsUpdated?.Invoke(this, new ServerRuntimeMetrics(
                Math.Clamp(cpu, 0, 100),
                process.WorkingSet64,
                _startedAt is null ? TimeSpan.Zero : now - _startedAt.Value,
                process.Id,
                process.Threads.Count,
                now));
        }
        catch
        {
            // Process may exit between Refresh and reading a metric.
        }
    }

    private void Emit(string text, bool isError = false, bool wolfServers = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        ServerConsoleLine line = new(DateTimeOffset.Now, text, isError, wolfServers);
        _history.Enqueue(line);
        while (_history.Count > 2_000) _history.TryDequeue(out _);
        try { _runtimeLog?.WriteLine($"[{line.Timestamp:O}] {text}"); } catch { }
        OutputReceived?.Invoke(this, line);
    }

    private void ChangeState(
        ServerRuntimeState next,
        int? exitCode = null,
        string? detail = null)
    {
        ServerRuntimeState previous;
        lock (_stateLock)
        {
            previous = State;
            if (previous == next && exitCode is null && detail is null) return;
            State = next;
        }
        StateChanged?.Invoke(this, new ServerRuntimeStateChanged(previous, next, exitCode, detail));
    }

    private void DisposeProcessResources()
    {
        _metricsTimer?.Dispose();
        _metricsTimer = null;
        try { _runtimeLog?.Dispose(); } catch { }
        _runtimeLog = null;
        Process? process = _process;
        _process = null;
        try { process?.Dispose(); } catch { }
    }

    private static bool IsReadyLine(string line) =>
        line.Contains("Done (", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("For help, type", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Ready for connections", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Startup complete", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Generated spawnpoint position", StringComparison.OrdinalIgnoreCase);

    private static void EnsureInsideServerDirectory(string serverDirectory, string path)
    {
        string root = Path.GetFullPath(serverDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Das Startziel liegt außerhalb des Serverordners.");
        }
    }

    private static void KillProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _metricsTimer?.Dispose();
        _controlGate.Dispose();
        try { _runtimeLog?.Dispose(); } catch { }
    }
}
