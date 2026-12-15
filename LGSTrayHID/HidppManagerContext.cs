using static LGSTrayHID.HidApi.HidApi;
using static LGSTrayHID.HidApi.HidApiHotPlug;
using static LGSTrayHID.HidApi.HidApiWinApi;
namespace LGSTrayHID;
public sealed class HidppManagerContext {
    private const ushort LOGITECH_VENDOR_ID = 0x046D;
    private const int HOTPLUG_LEFT_REDISCOVER_DELAY_MS = 500, HOTPLUG_OFFLINE_GRACE_MS = 3000;
    public static HidppManagerContext Instance { get; } = new();
    private readonly object _sync = new();
    private readonly List<HidppDevices> _sessions = [];
    private readonly HashSet<Task> _backgroundTasks = [];
    private readonly DeferredOfflineGate _offlineGate = new(NativeDiagnosticsStore.AddEvent,
        NativeDiagnosticsStore.HashForDiagnostics);
    private readonly HidApiHotPlugEventCallbackFn _hotplugCallback;
    private readonly SemaphoreSlim _rediscoverLock = new(1, 1);
    private CancellationTokenSource? _lifetimeCts;
    private RediscoveryScheduler? _rediscoveryScheduler;
    private HidHotPlugCallbackHandle _hotplugHandle;
    public delegate void HidppDeviceEventHandler(IPCMessageType messageType, IPCMessage message);
    public event HidppDeviceEventHandler? HidppDeviceEvent;
    private unsafe HidppManagerContext() => _hotplugCallback = HotplugEvent;
    static HidppManagerContext() => _ = HidInit();
    private CancellationToken LifetimeToken => _lifetimeCts?.Token ?? CancellationToken.None;
    public void SignalDeviceEvent(IPCMessageType messageType, IPCMessage message) {
        if ((messageType, message) is (IPCMessageType.INIT, InitMessage) or (IPCMessageType.UPDATE, UpdateMessage))
            _offlineGate.Cancel(message.deviceId);
        if (messageType == IPCMessageType.OFFLINE && message is DeviceOfflineMessage offline &&
            _offlineGate.TryDefer(offline, EmitOffline)) return;
        HidppDeviceEvent?.Invoke(messageType, message);
    }
    private void EmitOffline(DeviceOfflineMessage offlineMessage) =>
        HidppDeviceEvent?.Invoke(IPCMessageType.OFFLINE, offlineMessage);
    internal void SignalDeviceOffline(DeviceOfflineMessage offlineMessage, bool bypassDeferral, bool wasAlreadySignalled) {
        if (!bypassDeferral) {
            SignalDeviceEvent(IPCMessageType.OFFLINE, offlineMessage);
            return;
        }
        bool deferredSignalCancelled = _offlineGate.Cancel(offlineMessage.deviceId);
        if (!HidSessionRecoveryPolicy.ShouldEmitBypassedOffline(wasAlreadySignalled, deferredSignalCancelled)) return;
        NativeDiagnosticsStore.AddEvent(
            $"Confirmed direct endpoint removal for device hash={NativeDiagnosticsStore.HashForDiagnostics(offlineMessage.deviceId)}");
        EmitOffline(offlineMessage);
    }

    private unsafe int HotplugEvent(HidHotPlugCallbackHandle _, HidDeviceInfo* device, HidApiHotPlugEvent hotplugEvent, nint __) {
        if (LifetimeToken.IsCancellationRequested) return 0;
        bool deviceArrived = (hotplugEvent & HidApiHotPlugEvent.HID_API_HOTPLUG_EVENT_DEVICE_ARRIVED) != 0;
        bool deviceLeft = (hotplugEvent & HidApiHotPlugEvent.HID_API_HOTPLUG_EVENT_DEVICE_LEFT) != 0;
        if (deviceLeft) {
            _offlineGate.BeginDeferral("hotplugLeft", TimeSpan.FromMilliseconds(HOTPLUG_OFFLINE_GRACE_MS));
            if (device != null) {
                HidDeviceInfo deviceInfo = *device;
                string pathHash = NativeDiagnosticsStore.HashForDiagnostics(deviceInfo.GetPath());
                NativeDiagnosticsStore.AddEvent($"Hotplug left detected for endpoint pathHash={pathHash}; offline signals deferred");
            } else
                NativeDiagnosticsStore.AddEvent("Hotplug left detected without endpoint details; offline signals deferred");
        }
        if (deviceArrived) ScheduleHotplugArrivalRediscover();
        else if (deviceLeft) ScheduleRediscover(HOTPLUG_LEFT_REDISCOVER_DELAY_MS, "hotplugLeft");
        else ScheduleRediscover(250, "hotplug");
        return 0;
    }

    public void Start(CancellationToken cancellationToken) {
        if (_lifetimeCts != null) return;
        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _rediscoveryScheduler = new RediscoveryScheduler(ExecuteRediscoveryPassAsync, _lifetimeCts.Token);
        unsafe {
            fixed (int* hotplugHandle = &_hotplugHandle) {
                int returnCode = HidHotplugRegisterCallback(LOGITECH_VENDOR_ID, 0x00,
                    HidApiHotPlugEvent.HID_API_HOTPLUG_EVENT_DEVICE_ARRIVED | HidApiHotPlugEvent.HID_API_HOTPLUG_EVENT_DEVICE_LEFT,
                    HidApiHotPlugFlag.NONE, _hotplugCallback, IntPtr.Zero, hotplugHandle);
                if (HidHotplugRegistrationPolicy.IsAvailable(returnCode, _hotplugHandle))
                    NativeDiagnosticsStore.AddEvent("HID hotplug callback registered");
                else {
                    _hotplugHandle = 0;
                    NativeDiagnosticsStore.RecordError(
                        $"HID hotplug callback registration failed (code={returnCode}); startup and periodic rediscovery remain active");
                }
            }
        }
        TrackBackgroundTask(_rediscoveryScheduler.RunBoundedAsync("startup", _lifetimeCts.Token), "startup rediscover");
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        if (_hotplugHandle != 0) {
            int returnCode = HidHotplugDeregisterCallback(_hotplugHandle);
            if (returnCode != 0)
                NativeDiagnosticsStore.RecordError($"HID hotplug callback deregistration failed (code={returnCode})");
            _hotplugHandle = 0;
        }
        CancellationTokenSource? lifetime = _lifetimeCts;
        RediscoveryScheduler? scheduler = _rediscoveryScheduler;
        _rediscoveryScheduler = null;
        scheduler?.Dispose();
        lifetime?.Cancel();
        _offlineGate.CancelAll();
        await _offlineGate.WaitForPendingAsync(cancellationToken);
        await _backgroundTasks.DrainAsync(cancellationToken);
        List<HidppDevices> sessions;
        lock (_sync) {
            sessions = [.. _sessions];
            _sessions.Clear();
        }
        foreach (HidppDevices session in sessions) await session.DisposeAsync();
        _lifetimeCts = null;
        lifetime?.Dispose();
    }

    private void ScheduleRediscover(int delayMs = 1000, string reason = "scheduled") {
        RediscoveryScheduler? scheduler = _rediscoveryScheduler;
        if (scheduler == null || LifetimeToken.IsCancellationRequested) return;
        NativeDiagnosticsStore.AddEvent($"Rediscover scheduled in {delayMs}ms after {reason}");
        TrackBackgroundTask(scheduler.ScheduleLatest(TimeSpan.FromMilliseconds(delayMs), reason),
            $"scheduled rediscover ({reason})");
    }
    private void ScheduleHotplugArrivalRediscover() {
        RediscoveryScheduler? scheduler = _rediscoveryScheduler;
        if (scheduler == null || LifetimeToken.IsCancellationRequested) return;
        NativeDiagnosticsStore.AddEvent("Hotplug arrival detected; restarting bounded rediscover window");
        TrackBackgroundTask(scheduler.RestartArrivalBurst("hotplugArrival"), "hotplug arrival rediscover");
    }
    public void RediscoverDevices() {
        RediscoveryScheduler? scheduler = _rediscoveryScheduler;
        if (scheduler == null) return;
        TrackBackgroundTask(scheduler.RunBoundedAsync("requested", LifetimeToken), "requested rediscover");
    }
    public async Task RediscoverDevicesAsync(string reason) {
        RediscoveryScheduler scheduler = _rediscoveryScheduler
            ?? throw new InvalidOperationException("HID rediscovery is not running.");
        CancellationToken token = LifetimeToken;
        if (token.IsCancellationRequested) return;
        await scheduler.RunNowAsync(reason, token);
    }
    private async Task<bool> ExecuteRediscoveryPassAsync(string reason, bool retryIncompleteOnly, CancellationToken requestToken) {
        await _rediscoverLock.WaitAsync(requestToken);
        CancellationToken token = LifetimeToken;
        List<HidppDevices> createdForAttempt = [];
        try {
            var current = SnapshotSessions();
            HashSet<string> retiringPaths = new(StringComparer.OrdinalIgnoreCase);
            void ReservePaths(HidppDevices session) {
                retiringPaths.Add(session.ShortEndpoint.Path);
                if (session.LongEndpoint is { } endpoint) retiringPaths.Add(endpoint.Path);
            }
            foreach (var session in current.Where(s => s.HasRetiringReader)) ReservePaths(session);
            var endpoints = EnumerateEndpoints(retiringPaths);
            NativeDiagnosticsStore.BeginDiscovery(endpoints);
            var descriptors = CreateSessionDescriptors(endpoints);
            var keys = descriptors.Select(d => d.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var reusable = current.Where(s => !s.Disposed && keys.Contains(s.SessionConfigurationKey))
                .GroupBy(s => s.SessionConfigurationKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var removed = current.Except(reusable.Values).ToList();
            List<HidppDevices> retiring = [];
            HashSet<string> stillOnlineDeviceIds = reusable.Values.SelectMany(session => session.KnownDeviceIds)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (HidppDevices session in removed) {
                if (!session.Disposed)
                    session.SignalKnownDevicesOffline("endpointRemoved", bypassDeferral: session.HasDirectDevice,
                        stillOnlineDeviceIds: stillOnlineDeviceIds);
                await session.DisposeAsync();
                if (session.HasRetiringReader) {
                    ReservePaths(session);
                    retiring.Add(session);
                }
            }
            List<HidppDevices> next = [];
            foreach (var descriptor in descriptors) {
                if (reusable.TryGetValue(descriptor.Key, out var session)) next.Add(session);
                else if (!retiringPaths.Contains(descriptor.ShortEndpoint.Path) &&
                    (descriptor.LongEndpoint == null || !retiringPaths.Contains(descriptor.LongEndpoint.Path))) {
                    session = new HidppDevices(descriptor.ShortEndpoint, descriptor.LongEndpoint);
                    createdForAttempt.Add(session);
                    next.Add(session);
                }
            }
            lock (_sync) {
                _sessions.Clear();
                _sessions.AddRange(next);
                _sessions.AddRange(retiring);
            }
            bool forcePresenceReport = reason.Equals("manualRequest", StringComparison.OrdinalIgnoreCase) ||
                                       reason.Equals("requested", StringComparison.OrdinalIgnoreCase);
            IReadOnlyList<HidppDevices> processingOrder = RediscoveryPassPolicy.PrioritizeCreated(next, createdForAttempt);
            int reused = next.Count - createdForAttempt.Count;
            if (createdForAttempt.Count > 0 && reused > 0)
                NativeDiagnosticsStore.AddEvent(
                    $"Rediscover prioritizing {createdForAttempt.Count} newly created HID session(s) before {reused} reused session(s)");
            foreach (HidppDevices session in processingOrder) {
                token.ThrowIfCancellationRequested();
                bool created = createdForAttempt.Contains(session);
                if (created) await session.StartAsync();
                else if (!retryIncompleteOnly || !session.HasKnownDevices) await session.RefreshDiscoveryAsync(forcePresenceReport);
                else session.ReattachDiagnostics();
                if (session.Disposed) {
                    string failure = created ? "failed to start for" : "became unavailable while refreshing";
                    throw new InvalidOperationException($"HID session {failure} endpoint {session.EndpointIdentityKey}.");
                }
            }
            int incompleteSessions = next.Count(session => !session.Disposed && !session.HasKnownDevices);
            NativeDiagnosticsStore.AddEvent(
                $"Rediscover completed after {reason}; reused={reused}; created={createdForAttempt.Count}; " +
                $"removed={removed.Count}; incomplete={incompleteSessions}; retryOnly={retryIncompleteOnly}");
            return next.Count == 0 || incompleteSessions > 0 || retiringPaths.Count > 0;
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex) {
            HashSet<string> retainedIds;
            lock (_sync)
                retainedIds = _sessions.Except(createdForAttempt).Where(s => !s.Disposed)
                    .SelectMany(s => s.KnownDeviceIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (HidppDevices session in createdForAttempt) {
                session.SignalKnownDevicesOffline("discoveryFailed", bypassDeferral: session.HasDirectDevice, stillOnlineDeviceIds: retainedIds);
                await session.DisposeAsync();
                if (!session.HasRetiringReader) {
                    lock (_sync) _sessions.Remove(session);
                }
            }
            NativeDiagnosticsStore.RecordError($"Rediscover failed after {reason}: {ex.GetType().Name}: {ex.Message}");
            throw;
        } finally { _rediscoverLock.Release(); }
    }

    private HidppDevices[] SnapshotSessions() { lock (_sync) return [.. _sessions]; }

    public async Task ProbePresenceAsync(CancellationToken cancellationToken) {
        await _rediscoverLock.WaitAsync(cancellationToken);
        try {
            var snapshot = SnapshotSessions();
            if (snapshot.Length == 0) {
                ScheduleRediscover(0, "healthCheckWithoutSessions");
                return;
            }
            int attempts = DeviceTransportPolicy.GetPresenceConfirmationAttempts(
                GlobalSettings.settings.ConsecutiveFailureThreshold);
            await Task.WhenAll(snapshot.Select(s => s.ProbePresenceAsync(attempts))).WaitAsync(cancellationToken);
            if (snapshot.Any(session => !session.Disposed && !session.HasKnownDevices)) {
                RediscoveryScheduler? scheduler = _rediscoveryScheduler;
                if (scheduler != null)
                    TrackBackgroundTask(scheduler.RunIncompleteRetryAsync("healthCheckWithIncompleteSessions", LifetimeToken),
                        "incomplete-session rediscover");
            }
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            NativeDiagnosticsStore.RecordError($"Presence probe failed: {ex.GetType().Name}: {ex.Message}");
        } finally { _rediscoverLock.Release(); }
    }

    public async Task ForceBatteryUpdates() {
        CancellationToken cancellationToken = LifetimeToken;
        await _rediscoverLock.WaitAsync(cancellationToken);
        try {
            var devices = SnapshotSessions().SelectMany(s => s.SnapshotDevices());
            await Task.WhenAll(devices.Select(d => d.UpdateBattery(true)));
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) {
            NativeDiagnosticsStore.RecordError($"Forced battery update failed: {ex.GetType().Name}: {ex.Message}");
        } finally { _rediscoverLock.Release(); }
    }
    private void TrackBackgroundTask(Task task, string context) =>
        _backgroundTasks.Track(task, context, NativeDiagnosticsStore.RecordError);
    private static List<SessionDescriptor> CreateSessionDescriptors(IReadOnlyCollection<HidEndpointInfo> endpoints) {
        List<SessionDescriptor> sessions = [];
        var opened = endpoints.Where(e => e.VendorId == LOGITECH_VENDOR_ID &&
            e.OpenStatus.Equals("opened", StringComparison.OrdinalIgnoreCase));
        foreach (var group in opened.GroupBy(e => e.GroupKey)) {
            var ordered = group.OrderBy(e => e.UsagePage).ThenBy(e => e.Path).ToArray();
            var centurion = ordered.FirstOrDefault(KnownLogitechDevices.IsCenturionEndpointCandidate);
            if (centurion != null) {
                sessions.Add(CreateDescriptor(centurion, null));
                continue;
            }
            var longEndpoint = ordered.FirstOrDefault(e => e.MessageType == HidppMessageType.LONG);
            foreach (var shortEndpoint in ordered.Where(e => e.MessageType == HidppMessageType.SHORT)) {
                sessions.Add(CreateDescriptor(shortEndpoint, longEndpoint));
                if (longEndpoint != null) break;
            }
        }
        return sessions;
    }

    private static SessionDescriptor CreateDescriptor(HidEndpointInfo shortEndpoint, HidEndpointInfo? longEndpoint) {
        string key = $"{shortEndpoint.SafeId}:{shortEndpoint.PathHash}|{longEndpoint?.SafeId}:{longEndpoint?.PathHash}";
        return new SessionDescriptor(key, shortEndpoint, longEndpoint);
    }
    private static unsafe List<HidEndpointInfo> EnumerateEndpoints(HashSet<string> retiringPaths) {
        List<HidEndpointInfo> endpoints = [];
        HidDeviceInfo* head = HidEnumerate(LOGITECH_VENDOR_ID, 0x00);
        try {
            for (HidDeviceInfo* current = head; current != null; current = current->Next) {
                HidDeviceInfo deviceInfo = *current;
                if (deviceInfo.VendorId != LOGITECH_VENDOR_ID) continue;
                HidppMessageType messageType = deviceInfo.GetHidppMessageType();
                string path = deviceInfo.GetPath();
                string? serialNumber = deviceInfo.GetSerialNumber();
                string serialNumberHash = HidppDeviceIdentity.IsMeaningfulTextIdentifier(serialNumber)
                    ? NativeDiagnosticsStore.HashForDiagnostics(serialNumber) : string.Empty;
                bool retiring = retiringPaths.Contains(path);
                nint dev = retiring ? IntPtr.Zero : HidOpenPath(ref deviceInfo);
                Guid containerId = Guid.Empty;
                if (dev != IntPtr.Zero) {
                    try { _ = HidWinApiGetContainerId(dev, out containerId); }
                    finally { HidClose(dev); }
                }
                endpoints.Add(new HidEndpointInfo(path, containerId, deviceInfo.VendorId, deviceInfo.ProductId,
                    deviceInfo.ReleaseNumber, deviceInfo.GetManufacturerString(), deviceInfo.GetProductString(),
                    serialNumberHash, NativeDiagnosticsStore.HashForDiagnostics(path),
                    retiring ? "readerStopping" : dev == IntPtr.Zero ? "openFailed" : "opened", deviceInfo.UsagePage, deviceInfo.Usage,
                    deviceInfo.InterfaceNumber, messageType));
            }
        } finally { HidFreeEnumeration(head); }
        return endpoints.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
    }

    private sealed record SessionDescriptor(string Key, HidEndpointInfo ShortEndpoint, HidEndpointInfo? LongEndpoint);
}
