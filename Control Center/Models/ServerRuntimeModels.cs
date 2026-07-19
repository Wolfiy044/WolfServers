namespace WolfServers.ControlCenter.Models;

public enum ServerRuntimeState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Crashed
}

public sealed record ServerRuntimeMetrics(
    double CpuPercentage,
    long WorkingSetBytes,
    TimeSpan Uptime,
    int ProcessId,
    int ThreadCount,
    DateTimeOffset SampledAt);

public sealed record ServerRuntimeStateChanged(
    ServerRuntimeState Previous,
    ServerRuntimeState Current,
    int? ExitCode = null,
    string? Detail = null);

public sealed record ServerConsoleLine(
    DateTimeOffset Timestamp,
    string Text,
    bool IsError = false,
    bool IsWolfServersMessage = false);
