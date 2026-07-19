using WolfServers.ControlCenter.Models;

namespace WolfServers.ControlCenter.Services;

public sealed class ServerRuntimeManager
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, ManagedServerRuntime> _runtimes = [];

    public static ServerRuntimeManager Instance { get; } = new();

    public event EventHandler? ActiveCountChanged;

    public int ActiveCount
    {
        get
        {
            lock (_lock)
            {
                return _runtimes.Values.Count(runtime => runtime.State is
                    ServerRuntimeState.Starting or ServerRuntimeState.Running or ServerRuntimeState.Stopping);
            }
        }
    }

    public ManagedServerRuntime GetOrCreate(ServerProfile profile)
    {
        lock (_lock)
        {
            if (_runtimes.TryGetValue(profile.Id, out ManagedServerRuntime? existing))
            {
                return existing;
            }

            ManagedServerRuntime runtime = new(profile);
            runtime.StateChanged += Runtime_StateChanged;
            _runtimes[profile.Id] = runtime;
            return runtime;
        }
    }

    public IReadOnlyList<ManagedServerRuntime> GetActiveRuntimes()
    {
        lock (_lock)
        {
            return _runtimes.Values.Where(runtime => runtime.State is
                ServerRuntimeState.Starting or ServerRuntimeState.Running or ServerRuntimeState.Stopping).ToList();
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        ManagedServerRuntime[] active = GetActiveRuntimes().ToArray();
        await Task.WhenAll(active.Select(runtime => runtime.StopAsync(cancellationToken)));
    }

    private void Runtime_StateChanged(object? sender, ServerRuntimeStateChanged e) =>
        ActiveCountChanged?.Invoke(this, EventArgs.Empty);
}
