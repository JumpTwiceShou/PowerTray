using MessagePipe;
namespace LGSTrayHID;
public sealed class HidppManagerService : IHostedService, IAsyncDisposable {
    private readonly IDistributedPublisher<IPCMessageType, IPCMessage> _publisher;
    private readonly IDistributedSubscriber<IPCMessageRequestType, IPCRequestMessage> _requestSubscriber;
    private readonly CancellationTokenSource _serviceCts = new();
    private readonly CancellationToken _serviceToken;
    private readonly DeviceEventOutbox _deviceEvents;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly List<IAsyncDisposable> _subscriptions = [];
    private readonly HashSet<Task> _requestTasks = [];
    private Task? _heartbeatTask;
    private int _stopped;
    public HidppManagerService(IDistributedPublisher<IPCMessageType, IPCMessage> publisher,
        IDistributedSubscriber<IPCMessageRequestType, IPCRequestMessage> requestSubscriber) {
        (_publisher, _requestSubscriber) = (publisher, requestSubscriber);
        _serviceToken = _serviceCts.Token;
        _deviceEvents = new(PublishAuthenticatedAsync, _serviceToken);
        HidppManagerContext.Instance.HidppDeviceEvent += OnHidppDeviceEvent;
    }

    public async Task StartAsync(CancellationToken cancellationToken) {
        async Task Subscribe(IPCMessageRequestType type, Func<IPCRequestMessage, Task> handler, string context) {
            var subscription = await _requestSubscriber.SubscribeAsync(type,
                request => _requestTasks.Track(handler(request), context, NativeDiagnosticsStore.RecordError), cancellationToken);
            _subscriptions.Add(subscription);
        }
        await Subscribe(IPCMessageRequestType.NATIVE_DIAGNOSTICS_REQUEST, HandleDiagnosticsRequestAsync, "diagnostics request");
        await Subscribe(IPCMessageRequestType.BATTERY_UPDATE_REQUEST, HandleBatteryUpdateRequestAsync, "battery update request");
        await Subscribe(IPCMessageRequestType.NATIVE_REDISCOVER_REQUEST, HandleRediscoverRequestAsync, "rediscover request");
        await Subscribe(IPCMessageRequestType.NATIVE_HEALTH_CHECK_REQUEST, HandleHealthCheckRequestAsync, "health check request");
        _heartbeatTask = Task.Run(() => RunHeartbeatLoopAsync(_serviceToken), CancellationToken.None);
        HidppManagerContext.Instance.Start(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _serviceCts.Cancel();
        HidppManagerContext.Instance.HidppDeviceEvent -= OnHidppDeviceEvent;
        await WaitTaskAsync(_deviceEvents.Completion, cancellationToken);
        foreach (IAsyncDisposable subscription in _subscriptions) await subscription.DisposeAsync();
        _subscriptions.Clear();
        await WaitTaskAsync(_heartbeatTask, cancellationToken);
        _heartbeatTask = null;
        await _requestTasks.DrainAsync(cancellationToken);
        await HidppManagerContext.Instance.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync() {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await StopAsync(timeout.Token);
        _serviceCts.Dispose();
    }
    private void OnHidppDeviceEvent(IPCMessageType type, IPCMessage message) {
        if (Volatile.Read(ref _stopped) != 0) return;
        try { _deviceEvents.Enqueue(type, message); } catch (OperationCanceledException) when (_serviceToken.IsCancellationRequested) { }
    }
    private async Task RunHeartbeatLoopAsync(CancellationToken cancellationToken) {
        while (!cancellationToken.IsCancellationRequested) {
            try {
                await PublishAuthenticatedAsync(IPCMessageType.HEARTBEAT, new HeartbeatMessage(Environment.ProcessId,
                        _startedAt, NativeDiagnosticsStore.LastSuccessfulCommandAt, "running",
                        NativeDiagnosticsStore.LastError), cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) {
                NativeDiagnosticsStore.RecordError($"Heartbeat publish failed: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task HandleDiagnosticsRequestAsync(IPCRequestMessage request) {
        if (!IpcSessionContext.Validate(IPCMessageRequestType.NATIVE_DIAGNOSTICS_REQUEST, request) ||
            request is not NativeDiagnosticsRequestMessage diagnosticsRequest ||
            string.IsNullOrWhiteSpace(diagnosticsRequest.requestId)) return;
        await PublishDiagnosticsSnapshotAsync(diagnosticsRequest.requestId);
    }
    private async Task HandleBatteryUpdateRequestAsync(IPCRequestMessage request) {
        if (!IpcSessionContext.Validate(IPCMessageRequestType.BATTERY_UPDATE_REQUEST, request) ||
            request is not BatteryUpdateRequestMessage) return;
        await HidppManagerContext.Instance.ForceBatteryUpdates();
    }
    private async Task HandleRediscoverRequestAsync(IPCRequestMessage request) {
        if (!IpcSessionContext.Validate(IPCMessageRequestType.NATIVE_REDISCOVER_REQUEST, request) ||
            request is not NativeRediscoverRequestMessage rediscoverRequest ||
            string.IsNullOrWhiteSpace(rediscoverRequest.requestId)) return;
        string? error = null;
        try { await HidppManagerContext.Instance.RediscoverDevicesAsync("manualRequest"); }
        catch (Exception ex) {
            error = $"{ex.GetType().Name}: {ex.Message}";
            NativeDiagnosticsStore.RecordError($"Manual rediscover failed: {error}");
        }
        await PublishAuthenticatedAsync(IPCMessageType.NATIVE_REDISCOVER_RESPONSE,
            new NativeRediscoverResponseMessage(rediscoverRequest.requestId, error));
    }

    private async Task HandleHealthCheckRequestAsync(IPCRequestMessage request) {
        if (!IpcSessionContext.Validate(IPCMessageRequestType.NATIVE_HEALTH_CHECK_REQUEST, request) ||
            request is not NativeHealthCheckRequestMessage) return;
        await HidppManagerContext.Instance.ProbePresenceAsync(_serviceToken);
    }
    private Task PublishDiagnosticsSnapshotAsync(string requestId) =>
        PublishAuthenticatedAsync(IPCMessageType.NATIVE_DIAGNOSTICS_RESPONSE, new NativeDiagnosticsResponseMessage(requestId,
                NativeDiagnosticsStore.GetJson(), NativeDiagnosticsStore.GetSummary()));
    private async Task PublishAuthenticatedAsync(IPCMessageType type, IPCMessage message,
        CancellationToken cancellationToken = default) {
        using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(_serviceToken, cancellationToken);
        operation.Token.ThrowIfCancellationRequested();
        IpcSessionContext.Sign(type, message);
        await _publisher.PublishAsync(type, message, operation.Token);
    }
    private static async Task WaitTaskAsync(Task? task, CancellationToken cancellationToken) {
        if (task == null) return;
        try { await task.WaitAsync(cancellationToken); } catch (OperationCanceledException) { }
    }
}
