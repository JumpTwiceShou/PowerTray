namespace LGSTrayCore.HttpServer;
public sealed class HttpServerStatus {
    private readonly object _sync = new();
    private volatile HttpServerStatusSnapshot _snapshot = new("stopped", null, null, 0);
    public HttpServerStatusSnapshot Snapshot => _snapshot;
    public void MarkRunning() {
        lock (_sync) _snapshot = Snapshot with { State = "running", StartedAt = DateTimeOffset.UtcNow, LastError = null };
    }
    public void MarkRestarting(string error) {
        lock (_sync) _snapshot = Snapshot with {
            State = "restarting", LastError = error, RestartCount = Snapshot.RestartCount + 1
        };
    }
    public void MarkStopped() {
        lock (_sync) _snapshot = Snapshot with { State = "stopped" };
    }
}

public sealed record HttpServerStatusSnapshot(string State, DateTimeOffset? StartedAt, string? LastError, int RestartCount);
