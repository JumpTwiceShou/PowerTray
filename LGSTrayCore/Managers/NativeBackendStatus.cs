namespace LGSTrayCore.Managers;
public sealed class NativeBackendStatus {
    private readonly object _sync = new();
    private volatile NativeBackendStatusSnapshot _snapshot = new("stopped", null, null, null, null, null, 0);
    public NativeBackendStatusSnapshot Snapshot => _snapshot;
    public void MarkStarting(int restartCount) {
        lock (_sync) _snapshot = Snapshot with { State = "starting", LastError = null, RestartCount = restartCount };
    }
    public void MarkHeartbeat(HeartbeatMessage heartbeat) {
        lock (_sync) _snapshot = Snapshot with {
            State = heartbeat.state, HelperProcessId = heartbeat.helperProcessId, HelperStartedAt = heartbeat.startedAt,
            LastHeartbeatAt = DateTimeOffset.UtcNow, LastError = heartbeat.lastError,
            LastSuccessfulCommandAt = heartbeat.lastSuccessfulCommandAt == DateTimeOffset.MinValue
                ? null : heartbeat.lastSuccessfulCommandAt
        };
    }
    public void MarkStopped() {
        lock (_sync) _snapshot = Snapshot with { State = "stopped", HelperProcessId = null };
    }
    public void MarkFault(string error, int restartCount) {
        lock (_sync) _snapshot = Snapshot with { State = "faulted", LastError = error, RestartCount = restartCount };
    }
}

public sealed record NativeBackendStatusSnapshot(string State, int? HelperProcessId, DateTimeOffset? HelperStartedAt,
    DateTimeOffset? LastHeartbeatAt, DateTimeOffset? LastSuccessfulCommandAt, string? LastError, int RestartCount);
