using System.Diagnostics;
using System.IO;

namespace WolfServers.ControlCenter.Services;

public sealed class ProcessRunner
{
    public async Task RunAsync(
        string executable,
        IEnumerable<string> arguments,
        string workingDirectory,
        Action<string>? output,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        ProcessStartInfo startInfo = CreateStartInfo(executable, arguments, workingDirectory, environment);
        using Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();

        Task stdoutTask = PumpAsync(process.StandardOutput, output, cancellationToken);
        Task stderrTask = PumpAsync(process.StandardError, output, cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Der Installationsprozess wurde mit Code {process.ExitCode} beendet.");
        }
    }

    public async Task VerifyServerStartAsync(
        string executable,
        IEnumerable<string> arguments,
        string workingDirectory,
        Action<string>? output,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        bool forceTerminateAfterReadiness = false)
    {
        ProcessStartInfo startInfo = CreateStartInfo(executable, arguments, workingDirectory, null);
        startInfo.RedirectStandardInput = true;
        using Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();

        TaskCompletionSource readySource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveServerOutput(string line)
        {
            output?.Invoke(line);
            if (line.Contains("Done (", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("For help, type", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Startup complete", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Generated spawnpoint position", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Ready for connections", StringComparison.OrdinalIgnoreCase))
            {
                readySource.TrySetResult();
            }
        }

        // Forge/Log4j commonly writes its complete server log to stderr rather
        // than stdout, so readiness must be detected on both redirected streams.
        Task stdoutTask = PumpAsync(process.StandardOutput, ObserveServerOutput, cancellationToken);
        Task stderrTask = PumpAsync(process.StandardError, ObserveServerOutput, cancellationToken);

        try
        {
            Task exitTask = process.WaitForExitAsync(cancellationToken);
            Task timeoutTask = Task.Delay(timeout, cancellationToken);
            Task completed = await Task.WhenAny(readySource.Task, exitTask, timeoutTask);
            if (completed == timeoutTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("Der Server wurde beim Starttest nicht rechtzeitig bereit.");
            }

            if (completed == exitTask)
            {
                await exitTask;
                throw new InvalidOperationException(
                    $"Der Server wurde vor Abschluss des Starttests beendet (Code {process.ExitCode}).");
            }

            if (forceTerminateAfterReadiness)
            {
                TryKill(process);
                await process.WaitForExitAsync(cancellationToken);
                await Task.WhenAll(stdoutTask, stderrTask);
                return;
            }

            await process.StandardInput.WriteLineAsync("stop");
            await process.StandardInput.FlushAsync();
            using CancellationTokenSource shutdownSource =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shutdownSource.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(shutdownSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    "Der Server hat den 'stop'-Befehl beim Starttest nicht rechtzeitig abgeschlossen.");
            }

            await Task.WhenAll(stdoutTask, stderrTask);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Der Server-Starttest wurde mit Code {process.ExitCode} beendet.");
            }
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string executable,
        IEnumerable<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        return startInfo;
    }

    private static async Task PumpAsync(
        StreamReader reader,
        Action<string>? output,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // EndOfStream may synchronously block until the child writes data.
            // That prevented the second stream pump from ever starting when a
            // Forge server wrote only to stderr. ReadLineAsync itself reports EOF.
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            output?.Invoke(line);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort during cancellation/error cleanup.
        }
    }
}
