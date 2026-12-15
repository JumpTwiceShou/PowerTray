using static LGSTrayHID.HidApi.HidApi;
using static LGSTrayHID.NativeDiagnosticsStore;
namespace LGSTrayHID;
public sealed class HidppDevices : IDisposable, IAsyncDisposable {
    public const byte SW_ID = 0x0A;
    private const int READ_TIMEOUT = 100, DEFAULT_COMMAND_TIMEOUT = 250, COMMAND_QUEUE_TIMEOUT = 5000;
    private const int THREAD_JOIN_TIMEOUT_MS = 2000, C54D_COMMAND_TIMEOUT = 600, COMMAND_RETRY_DELAY_MS = 40;
    private const int ENDPOINT_READY_DELAY_MS = 120, SPECULATIVE_PROBE_TIMEOUT_MS = 150;
    private const int RECEIVER_DISCOVERY_TIMEOUT_MS = 300, RECEIVER_SETTLE_DELAY_MS = 120;
    private const int RECEIVER_FALLBACK_SETTLE_DELAY_MS = 50;
    private const ushort LIGHTSPEED_C54D_RECEIVER = 0xC54D;
    private const byte DEVICE_CONNECTION_NOTIFICATION = 0x41, DEVICE_DISCONNECTED_FLAG = 0x40;
    private const byte CENTURION_REPORT_ID = CenturionFrameCodec.ReportId;
    private const byte CENTURION_ADDRESSED_REPORT_ID = CenturionFrameCodec.AddressedReportId;
    internal delegate Task<byte[]?> CenturionDeviceRequest(byte featureIndex, byte function, byte[] parameters);
    private sealed record CenturionPresenceTarget(string DeviceId, IReadOnlyDictionary<ushort, byte> Features,
        CenturionDeviceRequest Request);
    internal sealed record CenturionFeatureDiscovery(IReadOnlyDictionary<ushort, byte> Features,
        IReadOnlyList<CenturionFeatureDescriptor> Descriptors);
    private static readonly int[] CenturionOnlineRecoveryDelaysMs = [150, 600, 1500, 3000];
    private readonly HidEndpointInfo _shortEndpoint;
    private readonly HidEndpointInfo? _longEndpoint;
    private readonly DiscoverySessionDiagnostic _diagnostics;
    private readonly Dictionary<ushort, HidppDevice> _deviceCollection = [];
    private readonly Dictionary<byte, Task> _deviceInitializationTasks = [];
    private readonly Dictionary<byte, CancellationTokenSource> _deviceInitializationRetryCts = [];
    private readonly object _handleSync = new(), _reopenSync = new(), _taskSync = new(), _disposeSync = new();
    private readonly object _centurionPresenceSync = new();
    private readonly HashSet<SafeHidDeviceHandle> _expectedClosedHandles = [];
    private readonly Dictionary<SafeHidDeviceHandle, Thread> _readerThreads = [];
    private readonly List<Task> _backgroundTasks = [];
    private readonly HashSet<string> _knownDeviceIds = [];
    private readonly SemaphoreSlim _commandSemaphore = new(1, 1), _centurionCommandSemaphore = new(1, 1);
    private readonly SemaphoreSlim _centurionDiscoverySemaphore = new(1, 1);
    private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256) {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false, AllowSynchronousContinuations = false,
    });
    private HidDevicePtr _devShort = IntPtr.Zero;
    private HidDevicePtr _devLong = IntPtr.Zero;
    private CancellationTokenSource? _readCts;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private byte _pingPayload = 0x55, _centurionSwId = 0x01, _centurionReportId = CENTURION_REPORT_ID;
    private bool _centurionReportIdConfirmed;
    private byte? _centurionDeviceAddress;
    private byte? _centurionBridgeIndex;
    private string? _centurionDeviceId;
    private CenturionConnectionState? _centurionConnectionState;
    private long _centurionConnectionGeneration;
    private int _centurionProbeAttempts, _centurionInitializationPending, _centurionDeferredInitScheduled;
    private readonly HashSet<string> _offlineSignalledDeviceIds = [];
    private readonly Dictionary<string, int> _centurionFailureCounts = [];
    private readonly HashSet<string> _centurionDeviceInfoLoads = [];
    private int _disposeCount, _started, _readerShutdownTimedOut, _receiverDetected;
    private CenturionPresenceTarget? _centurionPresenceTarget;
    private int _centurionPolling;
    private CenturionPresenceTarget? CurrentCenturionTarget {
        get { lock (_centurionPresenceSync) return _centurionPresenceTarget; }
    }
    private Task? _disposeTask;
    public IReadOnlyDictionary<ushort, HidppDevice> DeviceCollection => _deviceCollection;
    internal HidppDevice[] SnapshotDevices() { lock (_deviceCollection) return [.. _deviceCollection.Values]; }
    internal bool HasKnownDevices { get { lock (_knownDeviceIds) return _knownDeviceIds.Count > 0; } }
    internal bool HasDirectDevice {
        get {
            lock (_deviceCollection)
                return HidSessionRecoveryPolicy.ShouldBypassOfflineDeferral(Volatile.Read(ref _receiverDetected) != 0,
                    _deviceCollection.Keys);
        }
    }
    internal string[] KnownDeviceIds { get { lock (_knownDeviceIds) return [.. _knownDeviceIds]; } }
    public HidDevicePtr DevShort => _devShort;
    public HidDevicePtr DevLong => _devLong;
    public ushort ProductId => _shortEndpoint.ProductId;
    public int InterfaceNumber => _shortEndpoint.InterfaceNumber;
    internal HidEndpointInfo ShortEndpoint => _shortEndpoint;
    internal HidEndpointInfo? LongEndpoint => _longEndpoint;
    internal string EndpointIdentityKey => $"{_shortEndpoint.SafeId}:{_shortEndpoint.PathHash}";
    internal string ReceiverStableId => _shortEndpoint.ReceiverStableId;
    internal string PersistentEndpointAlias => _shortEndpoint.PersistentEndpointAlias;
    internal string SessionConfigurationKey => $"{EndpointIdentityKey}|{_longEndpoint?.SafeId}:{_longEndpoint?.PathHash}";
    internal byte CenturionReportId => _centurionReportId;
    internal byte? CenturionDeviceAddress => _centurionDeviceAddress;
    public bool Disposed => Volatile.Read(ref _disposeCount) > 0;
    internal bool ReaderShutdownTimedOut => Volatile.Read(ref _readerShutdownTimedOut) != 0;
    internal bool HasRetiringReader {
        get {
            if (!ReaderShutdownTimedOut) return false;
            lock (_taskSync) return _readerThreads.Values.Any(reader => reader.IsAlive);
        }
    }
    internal CancellationToken LifetimeToken { get; }
    internal HidppDevices(HidEndpointInfo shortEndpoint, HidEndpointInfo? longEndpoint) {
        LifetimeToken = _lifetimeCts.Token;
        (_shortEndpoint, _longEndpoint) = (shortEndpoint, longEndpoint);
        _centurionReportIdConfirmed = KnownLogitechDevices.TryGetCenturionReportId(shortEndpoint.ProductId, out _centurionReportId);
        if (!_centurionReportIdConfirmed) _centurionReportId = CENTURION_REPORT_ID;
        _diagnostics = AddSession(shortEndpoint, longEndpoint);
    }

    public async Task StartAsync() {
        if (Interlocked.Exchange(ref _started, 1) == 1 || Disposed) return;
        _readCts = new();
        _devShort = OpenEndpoint(_shortEndpoint);
        if (_devShort == IntPtr.Zero) {
            AddFailure("openFailed");
            Dispose();
            return;
        }
        StartReadThread(_devShort, _readCts.Token);
        if (_longEndpoint != null) {
            _devLong = OpenEndpoint(_longEndpoint);
            if (_devLong != IntPtr.Zero) StartReadThread(_devLong, _readCts.Token);
            else AddFailure("openLongFailed");
        }
        await DiscoverDevicesAsync();
    }

    internal async Task RefreshDiscoveryAsync(bool forcePresenceReport) {
        if (Disposed) return;
        ReattachSession(_diagnostics);
        await DiscoverDevicesAsync();
        int attempts = forcePresenceReport ? GlobalSettings.settings.ConsecutiveFailureThreshold : 1;
        await ProbePresenceAsync(attempts, forcePresenceReport);
    }
    internal void ReattachDiagnostics() => ReattachSession(_diagnostics);
    internal void RecoverTransport(string reason) {
        lock (_reopenSync) {
            if (Disposed) return;
            ReopenEndpoint(_shortEndpoint, reason);
            if (_longEndpoint != null) ReopenEndpoint(_longEndpoint, reason);
        }
    }
    internal async Task ProbePresenceAsync(int attempts = 1, bool forcePublish = false) {
        foreach (var device in SnapshotDevices()) await Probe(() => device.ProbePresenceAsync(forcePublish));
        if (CurrentCenturionTarget is { } target) await Probe(() => ProbeCenturionPresenceAsync(target, forcePublish));
        async Task Probe(Func<Task<bool>> probe) {
            for (int attempt = 1; !await probe() && attempt < attempts; attempt++)
                await Task.Delay(COMMAND_RETRY_DELAY_MS * attempt, LifetimeToken);
        }
    }
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public ValueTask DisposeAsync() {
        lock (_disposeSync) {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }
    private async Task DisposeCoreAsync() {
        if (Interlocked.Exchange(ref _disposeCount, 1) != 0) return;
        _readCts?.Cancel();
        _lifetimeCts.Cancel();
        _channel.Writer.TryComplete();
        lock (_deviceCollection) {
            // Linked retry sources already received lifetime cancellation. Join
            // submissions here before draining the registered background tasks.
            _deviceInitializationRetryCts.Clear();
        }
        HidDevicePtr shortHandle;
        HidDevicePtr longHandle;
        lock (_reopenSync) {
            lock (_handleSync) {
                shortHandle = _devShort;
                longHandle = _devLong;
                MarkExpectedClose(shortHandle);
                MarkExpectedClose(longHandle);
                _devShort = IntPtr.Zero;
                _devLong = IntPtr.Zero;
            }
            CloseEndpoint(shortHandle);
            CloseEndpoint(longHandle);
        }
        Thread[] readers;
        lock (_taskSync) readers = _readerThreads.Values.Distinct().ToArray();
        await Task.Run(() => {
            foreach (Thread reader in readers) {
                if (reader.IsAlive && !reader.Join(THREAD_JOIN_TIMEOUT_MS)) {
                    Interlocked.Exchange(ref _readerShutdownTimedOut, 1);
                    RecordError($"HID read thread did not stop within {THREAD_JOIN_TIMEOUT_MS}ms.");
                }
            }
        });
        await _backgroundTasks.DrainAsync();
        _readCts?.Dispose();
        _readCts = null;
        _lifetimeCts.Dispose();
        _commandSemaphore.Dispose();
        _centurionCommandSemaphore.Dispose();
        _centurionDiscoverySemaphore.Dispose();
    }
    internal void TrackBackgroundTask(Task task) => _backgroundTasks.Track(task, "HID background task", RecordError);
    private static HidDevicePtr OpenEndpoint(HidEndpointInfo endpoint) {
        nint dev = HidOpenPath(endpoint.Path);
#if DEBUG
        if (dev == IntPtr.Zero) Console.WriteLine($"Failed to open {endpoint.Path}");
        else
            Console.WriteLine($"Opened {endpoint.MessageType} {endpoint.ProductId:X4} {endpoint.UsagePage:X4}:{endpoint.Usage:X4} {endpoint.Path}");
#endif
        return dev;
    }
    private void StartReadThread(HidDevicePtr dev, CancellationToken cancellationToken) {
        if (dev.SafeHandle == null) return;
        Thread thread = new(() => ReadLoop(dev, cancellationToken)) {
            IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = $"PowerTray HID reader {EndpointIdentityKey}",
        };
        lock (_taskSync) _readerThreads[dev.SafeHandle] = thread;
        thread.Start();
    }

    private void ReadLoop(HidDevicePtr dev, CancellationToken cancellationToken) {
        byte[] buffer = new byte[64];
        bool readFailed = false;
        try {
            while (!cancellationToken.IsCancellationRequested) {
                int read = dev.Read(buffer, buffer.Length, READ_TIMEOUT);
                if (cancellationToken.IsCancellationRequested || dev.SafeHandle!.IsClosing) break;
                if (read < 0) {
                    readFailed = true;
                    break;
                }
                if (read == 0) continue;
                ProcessMessage(buffer[..Math.Min(read, buffer.Length)]);
            }
        } finally {
            if (readFailed && !cancellationToken.IsCancellationRequested && !ConsumeExpectedClose(dev))
                SignalKnownDevicesOffline("readFailed");
            CloseEndpoint(dev);
            if (dev.SafeHandle != null) {
                lock (_taskSync) _readerThreads.Remove(dev.SafeHandle);
            }
        }
    }

    private void ProcessMessage(byte[] buffer) {
        if (_shortEndpoint.MessageType == HidppMessageType.CENTURION) {
            CenturionTraceWriter.Record("rx", _shortEndpoint.ProductId, _shortEndpoint.PathHash, buffer);
            ObserveCenturionFrame(buffer);
            if (TryHandleCenturionNotification(buffer)) return;
        }
        if (buffer.Length < 4) return;
        if (buffer[0] == 0x10 && buffer.Length >= 7 && buffer[2] == DEVICE_CONNECTION_NOTIFICATION) {
            SignalConnection(buffer[1], (buffer[4] & DEVICE_DISCONNECTED_FLAG) == 0);
            return;
        }
        if (TryHandleStandardBatteryNotification(buffer)) return;
        if (!_channel.Writer.TryWrite(buffer) && !Disposed) RecordError("HID response channel rejected a response.");
    }

    private bool TryHandleStandardBatteryNotification(byte[] buffer) {
        if (buffer.Length < 7 || (buffer[0] != 0x10 && buffer[0] != 0x11) || buffer[3] != 0x00) return false;
        HidppDevice? device;
        lock (_deviceCollection) _deviceCollection.TryGetValue(buffer[1], out device);
        return device?.TryHandleBatteryNotification(buffer) == true;
    }
    private void ObserveCenturionFrame(byte[] buffer) {
        if (!CenturionFrameCodec.TryReadPayload(buffer, out byte reportId, out byte? deviceAddress, out _)) return;
        bool learnedTransport = false;
        bool scheduleDeferredInitialization = false;
        lock (_centurionPresenceSync) {
            if (!_centurionReportIdConfirmed) {
                _centurionReportId = reportId;
                _centurionReportIdConfirmed = true;
                learnedTransport = true;
            } else if (_centurionReportId != reportId) return;
            if (reportId == CENTURION_ADDRESSED_REPORT_ID) {
                if (_centurionDeviceAddress == null) {
                    _centurionDeviceAddress = deviceAddress;
                    learnedTransport = true;
                } else if (_centurionDeviceAddress != deviceAddress) return;
            }
            scheduleDeferredInitialization = Volatile.Read(ref _centurionInitializationPending) != 0;
        }
        if (learnedTransport) {
            UpdateCenturionTransportDiagnostics();
            Log($"learned Centurion transport from first RX frame report=0x{_centurionReportId:X2} address={(CenturionAddress ?? "none")}");
        }
        if (scheduleDeferredInitialization) ScheduleDeferredCenturionInitialization();
    }

    private void ScheduleDeferredCenturionInitialization() {
        if (Interlocked.CompareExchange(ref _centurionDeferredInitScheduled, 1, 0) != 0 || Disposed) return;
        Task initializationTask = Task.Run(async () => {
            try {
                await Task.Delay(100, LifetimeToken);
                _ = await TryDiscoverCenturionAsync();
            } catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
            finally { Interlocked.Exchange(ref _centurionDeferredInitScheduled, 0); }
        }, LifetimeToken);
        TrackBackgroundTask(initializationTask);
    }

    private bool TryHandleCenturionNotification(byte[] buffer) {
        CenturionBridgeNotification? notice = null;
        CenturionPresenceTarget? target;
        CenturionConnectionState state;
        string? deviceId;
        bool changed;
        long generation;
        byte bridge;
        lock (_centurionPresenceSync) {
            if (_centurionBridgeIndex is not byte index) return false;
            bridge = index;
            if (!CenturionConnectionNotificationCodec.TryDecode(buffer, _centurionReportId, _centurionDeviceAddress, bridge, out state)) {
                if (!CenturionBridgeNotificationCodec.TryDecode(buffer, _centurionReportId, _centurionDeviceAddress, bridge, out notice))
                    return false;
                state = CenturionConnectionState.Connected;
            }
            changed = state != _centurionConnectionState;
            _centurionConnectionState = state;
            generation = changed ? ++_centurionConnectionGeneration : _centurionConnectionGeneration;
            target = _centurionPresenceTarget;
            deviceId = _centurionDeviceId ?? target?.DeviceId;
        }
        if (notice == null) {
            Log($"Centurion connection notification state={state.ToString().ToLowerInvariant()} bridge=0x{bridge:X2}");
            if (state == CenturionConnectionState.Disconnected) {
                if (changed && !string.IsNullOrWhiteSpace(deviceId)) SignalOffline(deviceId, bypassDeferral: true);
                return true;
            }
        } else {
            Log($"Centurion bridge event feature=0x{notice.FeatureIndex:X2} function=0x{notice.Function:X2}");
            if (target == null) {
                Interlocked.Exchange(ref _centurionInitializationPending, 1);
                ScheduleDeferredCenturionInitialization();
                return true;
            }
            if (target.Features.TryGetValue(0x0104, out byte battery) && notice.FeatureIndex == battery) {
                UpdateCenturion(x => x.BatteryRawResponse = FormatBytes(notice.Data));
                if (CreateCenturionBatteryUpdate(target.DeviceId, notice.Data) is { } update) {
                    ResetCenturionTransportFailures(target.DeviceId);
                    HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.UPDATE, update);
                    return true;
                }
            }
        }
        if (changed) TrackBackgroundTask(RecoverCenturionOnlineAsync(generation));
        return true;
    }

    private async Task RecoverCenturionOnlineAsync(long generation) {
        foreach (int delay in CenturionOnlineRecoveryDelaysMs) {
            try {
                await Task.Delay(delay, LifetimeToken);
                if (!IsCenturionConnected(generation)) return;
                var target = CurrentCenturionTarget;
                if (target == null) {
                    _ = await TryDiscoverCenturionAsync();
                    if (!IsCenturionConnected(generation)) return;
                    target = CurrentCenturionTarget;
                }
                if (target == null) continue;
                var update = await CreateCenturionBatteryUpdateAsync(target.DeviceId, target.Features, target.Request);
                if (update == null || !IsCenturionConnected(generation)) continue;
                ResetCenturionTransportFailures(target.DeviceId);
                HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.UPDATE, update);
                Log("Centurion online confirmed by fresh battery response");
                return;
            } catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { return; }
            catch (Exception ex) {
                RecordError($"Centurion online recovery failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (IsCenturionConnected(generation))
            Log("Centurion online notification was not confirmed; presence probing remains active");
    }

    private bool IsCenturionConnected(long generation) {
        lock (_centurionPresenceSync)
            return _centurionConnectionGeneration == generation && _centurionConnectionState == CenturionConnectionState.Connected;
    }
    private Task QueueDeviceInitAsync(byte deviceIdx) {
        lock (_deviceCollection) {
            if (Disposed) return Task.CompletedTask;
            if (_deviceInitializationTasks.TryGetValue(deviceIdx, out Task? pending)) return pending;
            if (_deviceCollection.ContainsKey(deviceIdx)) return Task.CompletedTask;
            HidppDevice device = new(this, deviceIdx);
            _deviceCollection[deviceIdx] = device;
            Task task = Task.Run(() => InitializeDeviceAsync(deviceIdx, device));
            _deviceInitializationTasks[deviceIdx] = task;
            TrackBackgroundTask(task);
            return task;
        }
    }

    private void ScheduleUnknownDeviceInitialization(byte deviceIdx) {
        lock (_deviceCollection) {
            if (Disposed) return;
            if (_deviceInitializationRetryCts.Remove(deviceIdx, out var previous)) previous.Cancel();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
            _deviceInitializationRetryCts[deviceIdx] = cts;
            TrackBackgroundTask(Task.Run(() => RetryUnknownDeviceAsync(deviceIdx, cts)));
        }
    }

    private async Task RetryUnknownDeviceAsync(byte deviceIdx, CancellationTokenSource cts) {
        try {
            Log($"scheduling unknown online device initialization index=0x{deviceIdx:X2}");
            Stopwatch elapsed = Stopwatch.StartNew();
            foreach (var delay in RediscoveryScheduler.DefaultRetrySchedule) {
                TimeSpan wait = delay - elapsed.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                await QueueDeviceInitAsync(deviceIdx);
                if (IsDeviceInitialized(deviceIdx)) return;
            }
        } catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally {
            lock (_deviceCollection) {
                if (_deviceInitializationRetryCts.TryGetValue(deviceIdx, out var current) && ReferenceEquals(current, cts))
                    _deviceInitializationRetryCts.Remove(deviceIdx);
            }
            cts.Dispose();
        }
    }

    private bool IsDeviceInitialized(byte deviceIdx) {
        lock (_deviceCollection)
            return _deviceCollection.TryGetValue(deviceIdx, out HidppDevice? device) &&
                   !string.IsNullOrWhiteSpace(device.Identifier);
    }
    private async Task InitializeDeviceAsync(byte deviceIdx, HidppDevice device) {
        try {
            await device.InitAsync();
            if (string.IsNullOrWhiteSpace(device.Identifier)) RemoveUninitializedDevice(deviceIdx, device, "missingIdentifier");
            else if (Volatile.Read(ref _receiverDetected) != 0) {
                if (HidDeviceIndexCache.RememberReceiverSlot(_shortEndpoint, deviceIdx))
                    Log($"remembered protocol-confirmed receiver slot=0x{deviceIdx:X2}");
            } else if (HidDeviceIndexCache.RememberDirect(_shortEndpoint, deviceIdx))
                Log($"remembered protocol-confirmed direct index=0x{deviceIdx:X2}");
        } catch (Exception ex) {
            RemoveUninitializedDevice(deviceIdx, device, ex.GetType().Name);
#if DEBUG
            Console.WriteLine($"Failed to initialise device index {deviceIdx}: {ex}");
#else
            System.Diagnostics.Debug.WriteLine($"Failed to initialise device index {deviceIdx}: {ex}");
#endif
        } finally { lock (_deviceCollection) _deviceInitializationTasks.Remove(deviceIdx); }
    }
    private void RemoveUninitializedDevice(byte deviceIdx, HidppDevice device, string reason) {
        lock (_deviceCollection) {
            if (_deviceCollection.TryGetValue(deviceIdx, out HidppDevice? current) && ReferenceEquals(current, device))
                _deviceCollection.Remove(deviceIdx);
        }
        Log($"device initialization removed index=0x{deviceIdx:X2} reason={reason}");
    }
    private void SignalConnection(byte index, bool online) {
        HidppDevice? device;
        lock (_deviceCollection) _deviceCollection.TryGetValue(index, out device);
        if (device == null || string.IsNullOrWhiteSpace(device.Identifier)) {
            if (online) ScheduleUnknownDeviceInitialization(index);
            return;
        }
        Log($"device {(online ? "online" : "offline")} notification index=0x{index:X2}");
        if (online) device.SignalOnline();
        else device.SignalOffline();
    }

    private async Task DiscoverDevicesAsync() {
        if (_devShort == IntPtr.Zero) {
            AddFailure("openFailed");
            return;
        }
        bool recordTiming = !HasKnownDevices;
        Stopwatch elapsed = Stopwatch.StartNew();
        void Stage(string stage) {
            if (recordTiming) Log($"discovery stage={stage} elapsedMs={elapsed.ElapsedMilliseconds}");
        }
        Task<bool> Probe(byte index, bool recovery = true) =>
            Ping20(index, SPECULATIVE_PROBE_TIMEOUT_MS, false, maxAttempts: 1, allowC54dRecovery: recovery);
        await Task.Delay(ENDPOINT_READY_DELAY_MS, LifetimeToken);
        if (await TryDiscoverCenturionAsync()) {
            Stage("centurionComplete");
            return;
        }
        if (HidDeviceIndexCache.TryGetDirect(_shortEndpoint, out byte direct)) {
            Stage($"directCacheHit index=0x{direct:X2}");
            if (await Probe(direct)) {
                await QueueDeviceInitAsync(direct);
                if (IsDeviceInitialized(direct)) {
                    Stage($"directCacheReady index=0x{direct:X2}");
                    return;
                }
            }
            Stage($"directCacheFallback index=0x{direct:X2}");
        }
        bool cachedReceiverResponded = false;
        var slots = HidDeviceIndexCache.GetReceiverSlots(_shortEndpoint);
        if (slots.Count > 0) Stage($"receiverCacheHit slots={string.Join(",", slots.Select(i => FormatHex(i, 2)))}");
        foreach (byte slot in slots) {
            if (Disposed) return;
            if (!await Probe(slot, recovery: false)) {
                Stage($"receiverCacheProbeMiss index=0x{slot:X2}");
                continue;
            }
            cachedReceiverResponded = true;
            Interlocked.Exchange(ref _receiverDetected, 1);
            Stage($"receiverCacheResponded index=0x{slot:X2}");
            await QueueDeviceInitAsync(slot);
            if (IsDeviceInitialized(slot)) Stage($"receiverCacheReady index=0x{slot:X2}");
        }
        bool receiverResponded = await TryReceiverDiscoveryAsync();
        bool receiverTransport = receiverResponded || cachedReceiverResponded;
        if (receiverTransport) Interlocked.Exchange(ref _receiverDetected, 1);
        Stage(receiverResponded ? "receiverDetected" : cachedReceiverResponded ? "receiverConfirmedFromCache" : "receiverNotDetected");
        if (receiverResponded) await Task.Delay(RECEIVER_SETTLE_DELAY_MS, LifetimeToken);
        else if (!cachedReceiverResponded) await Task.Delay(RECEIVER_FALLBACK_SETTLE_DELAY_MS, LifetimeToken);
        List<Task> initializationTasks = [];
        foreach (byte deviceIdx in GetProbeDeviceIndexes(receiverTransport)) {
            if (Disposed) return;
            lock (_deviceCollection) {
                if (_deviceInitializationTasks.TryGetValue(deviceIdx, out var pending)) {
                    initializationTasks.Add(pending);
                    continue;
                }
                if (_deviceCollection.ContainsKey(deviceIdx)) continue;
            }
            if (!await Probe(deviceIdx)) continue;
            Stage($"probeResponded index=0x{deviceIdx:X2}");
            Task init = QueueDeviceInitAsync(deviceIdx);
            if (receiverTransport || deviceIdx is not (0x00 or 0xFF)) initializationTasks.Add(init);
            else {
                await init;
                if (!IsDeviceInitialized(deviceIdx)) continue;
                Stage($"directReady index=0x{deviceIdx:X2}");
                return;
            }
        }
        if (initializationTasks.Count > 0) await Task.WhenAll(initializationTasks);
        Stage("complete");
    }
    private static byte[] GetProbeDeviceIndexes(bool receiver) => receiver ? [1, 2, 3, 4, 5, 6] : [0xFF, 0, 1, 2, 3, 4, 5, 6];
    private async Task<bool> TryReceiverDiscoveryAsync() {
        byte[] ret = await WriteRead10(_devShort, [0x10, 0xFF, 0x81, 0x02, 0x00, 0x00, 0x00], RECEIVER_DISCOVERY_TIMEOUT_MS);
        UpdateSession(_diagnostics, x => x.ReceiverDiscoveryResponse = FormatBytes(ret));
        if (ret.Length < 6 || ret[2] != 0x81 || ret[3] != 0x02) return false;
        byte numDeviceFound = ret[5];
        if (numDeviceFound > 0)
            _ = await WriteRead10(_devShort, [0x10, 0xFF, 0x80, 0x02, 0x02, 0x00, 0x00], RECEIVER_DISCOVERY_TIMEOUT_MS);
        return true;
    }

    private async Task<bool> TryDiscoverCenturionAsync() {
        if (_shortEndpoint.MessageType != HidppMessageType.CENTURION) return false;
        if (!await _centurionDiscoverySemaphore.WaitAsync(COMMAND_QUEUE_TIMEOUT, LifetimeToken)) {
            AddFailure("centurionDiscoveryQueueTimeout");
            return true;
        }
        try { return await TryDiscoverCenturionCoreAsync(); } finally { _centurionDiscoverySemaphore.Release(); }
    }

    private async Task<bool> TryDiscoverCenturionCoreAsync() {
        UpdateCenturionTransportDiagnostics();
        CenturionDeviceRequest request = (index, function, data) => CenturionRequestAsync(index, function, data);
        CenturionFeatureDiscovery dongleDiscovery = new(new Dictionary<ushort, byte>(), []);
        if (!_centurionReportIdConfirmed) {
            TryReport(CENTURION_REPORT_ID);
            dongleDiscovery = await DiscoverCenturionFeaturesAsync(request);
            if (dongleDiscovery.Features.Count == 0) TryReport(CENTURION_ADDRESSED_REPORT_ID);
            else lock (_centurionPresenceSync) _centurionReportIdConfirmed = true;
        }
        if (dongleDiscovery.Features.Count == 0 &&
            _centurionReportId == CENTURION_ADDRESSED_REPORT_ID && _centurionDeviceAddress == null) {
            _ = await ProbeCenturionDeviceAddressAsync();
            if (_centurionDeviceAddress == null) {
                Interlocked.Exchange(ref _centurionInitializationPending, 1);
                AddFailure("centurionAddressUnknown");
                UpdateCenturionTransportDiagnostics();
                return true;
            }
            lock (_centurionPresenceSync) _centurionReportIdConfirmed = true;
        }
        if (dongleDiscovery.Features.Count == 0) dongleDiscovery = await DiscoverCenturionFeaturesAsync(request);
        UpdateCenturionTransportDiagnostics(dongleDiscovery);
        var device = dongleDiscovery;
        if (dongleDiscovery.Features.TryGetValue(0x0003, out byte bridge)) {
            lock (_centurionPresenceSync) _centurionBridgeIndex = bridge;
            request = (index, function, data) => CenturionBridgeRequestAsync(bridge, index, function, data);
            device = await DiscoverCenturionFeaturesAsync(request);
            UpdateCenturion(x => x.BridgeIndex = FormatHex(bridge, 2));
        } else if (device.Features.Count == 0 || (ProductId != 0x0B19 && !device.Features.ContainsKey(0x0104))) {
            if (device.Features.Count == 0) Interlocked.Exchange(ref _centurionInitializationPending, 1);
            AddFailure("centurionBridgeMissing");
            return true;
        }
        UpdateCenturion(x => {
            x.SubDeviceFeatureMap = FormatFeatureMap(device.Features);
            x.SubDeviceFeatureMetadata = FormatFeatureMetadata(device.Descriptors);
        });
        if (device.Features.Count == 0) {
            AddFailure("featureSetMissing");
            return true;
        }
        Interlocked.Exchange(ref _centurionInitializationPending, 0);
        return await InitialiseCenturionDeviceAsync(device.Features, request, GetCenturionFallbackName());
    }

    private void TryReport(byte id) {
        lock (_centurionPresenceSync) {
            if (_centurionReportIdConfirmed) return;
            _centurionReportId = id;
            _centurionDeviceAddress = null;
        }
    }
    private string GetCenturionFallbackName() {
        string? productString = _shortEndpoint.ProductString?.Trim();
        return HidppDeviceIdentity.IsMeaningfulTextIdentifier(productString) ? productString!
            : KnownLogitechDevices.GetFallbackName(DeviceType.Headset, _shortEndpoint.ProductId);
    }
    private string? CenturionAddress => _centurionDeviceAddress is byte address ? FormatHex(address, 2) : null;
    private void UpdateCenturion(Action<CenturionDiscoveryDiagnostic> update) =>
        UpdateSession(_diagnostics, x => update(x.Centurion ??= new()));
    private void UpdateCenturionTransportDiagnostics(CenturionFeatureDiscovery? dongle = null) => UpdateCenturion(x => {
            x.ReportId = FormatHex(_centurionReportId, 2);
            x.DeviceAddress = CenturionAddress;
            x.ProbeAttempts = _centurionProbeAttempts;
            if (dongle == null) return;
            x.DongleFeatureMap = FormatFeatureMap(dongle.Features);
            x.DongleFeatureMetadata = FormatFeatureMetadata(dongle.Descriptors);
        });
    private async Task<bool> InitialiseCenturionDeviceAsync(IReadOnlyDictionary<ushort, byte> features,
        CenturionDeviceRequest request, string fallbackName) {
        string name = await ReadCenturionNameAsync(features, request) ?? fallbackName;
        name = KnownLogitechDevices.GetDisplayName(name, DeviceType.Headset, _shortEndpoint.ProductId);
        string? serial = await ReadCenturionSerialAsync(features, request);
        if (!HidppDeviceIdentity.IsMeaningfulTextIdentifier(serial)) {
            string identityAlias = string.Join('|', "centurion",
                string.IsNullOrWhiteSpace(ReceiverStableId) ? PersistentEndpointAlias : ReceiverStableId,
                _shortEndpoint.ProductId.ToString("X4"), _centurionReportId.ToString("X2"),
                _centurionDeviceAddress?.ToString("X2") ?? string.Empty, name);
            serial = PersistentDeviceIdentityStore.GetOrCreate(identityAlias);
        }
        string deviceId = $"centurion-{serial}";
        bool hasBattery = features.ContainsKey(0x0104);
        bool requireFreshResponse;
        lock (_centurionPresenceSync) {
            if (_centurionConnectionState == CenturionConnectionState.Disconnected) return true;
            _centurionDeviceId = deviceId;
            _centurionPresenceTarget = hasBattery
                ? new CenturionPresenceTarget(deviceId, new Dictionary<ushort, byte>(features), request) : null;
            requireFreshResponse = _centurionConnectionState == CenturionConnectionState.Connected;
        }
        RecordDeviceDiscovery("0xFF", name, DeviceType.Headset, deviceId, features, "0x0104", null);
        UpdateMessage? initialBattery = null;
        if (hasBattery && requireFreshResponse) {
            initialBattery = await CreateCenturionBatteryUpdateAsync(deviceId, features, request);
            if (initialBattery == null) {
                AddFailure("batteryReadFailed");
                return true;
            }
        }
        lock (_centurionPresenceSync) {
            if (_centurionConnectionState == CenturionConnectionState.Disconnected) return true;
            HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.INIT,
                new InitMessage(deviceId, name, hasBattery, DeviceType.Headset));
            RegisterKnownDevice(deviceId);
        }
        if (hasBattery && !requireFreshResponse) {
            initialBattery = await CreateCenturionBatteryUpdateAsync(deviceId, features, request);
            if (initialBattery == null) AddFailure("batteryReadFailed");
        } else if (!hasBattery) AddFailure("batteryFeatureMissing");
        bool stillConnected;
        lock (_centurionPresenceSync) stillConnected = _centurionConnectionState != CenturionConnectionState.Disconnected;
        if (initialBattery != null && stillConnected) {
            RecordDeviceDiscovery("0xFF", name, DeviceType.Headset, deviceId, features, "0x0104", initialBattery.batteryPercentage.ToString("0.##"));
            ResetCenturionTransportFailures(deviceId);
            HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.UPDATE, initialBattery);
        }

        // Rediscovery replaces the target, but each session owns just one polling loop.
        if (hasBattery) EnsureCenturionPolling();
        ScheduleCenturionDeviceInfoLoad(deviceId, features, request);

#if DEBUG
        Console.WriteLine($"Centurion headset ready: {name} {deviceId}");
        Console.WriteLine("Centurion headset features: " + string.Join(", ", features.Select(x => $"0x{x.Key:X4}@{x.Value}")));
#endif
        return true;
    }
    internal static async Task<CenturionFeatureDiscovery> DiscoverCenturionFeaturesAsync(CenturionDeviceRequest request) {
        Dictionary<ushort, CenturionFeatureDescriptor> entries = [];
        if (await request(0, 0, [0, 1]) is { Length: > 0 } root) {
            byte set = root[0];
            entries[1] = new(1, set, root.ElementAtOrDefault(1), root.ElementAtOrDefault(2));
            var countResponse = await request(set, 0, []);
            int count = Math.Min(64, (int)(countResponse?.FirstOrDefault() ?? 0));
            for (int index = 0; index < count;) {
                var response = await request(set, 0x10, [(byte)index]);
                var page = CenturionFeatureSetCodec.DecodeEntries(response, (byte)index);
                foreach (var feature in page) {
                    if (feature.Index < count) entries[feature.FeatureId] = feature;
                }
                // Missing or malformed pages must still advance. Keep the cursor wider than a byte.
                index += Math.Max(1, page.Count);
            }
        }
        var features = entries.ToDictionary(pair => pair.Key, pair => pair.Value.Index);
#if DEBUG
        Console.WriteLine("Centurion features: " + string.Join(", ", features.Select(x => $"0x{x.Key:X4}@{x.Value}")));
#endif
        return new(features, [.. entries.Values]);
    }

    private async Task<string?> ReadCenturionNameAsync(IReadOnlyDictionary<ushort, byte> features, CenturionDeviceRequest request) {
        if (!features.TryGetValue(0x0101, out byte nameIndex)) return null;
        byte[]? response = await request(nameIndex, 0x00, []);
        if (response == null || response.Length == 0) return null;
        int nameLength = response[0];
        if (nameLength == 0) return null;
        if (response.Length >= 1 + nameLength) return Encoding.UTF8.GetString(response.AsSpan(1, nameLength)).TrimEnd('\0');
        List<byte> nameBytes = [];
        while (nameBytes.Count < nameLength) {
            byte[]? fragment = await request(nameIndex, 0x10, [(byte)nameBytes.Count]);
            if (fragment == null || fragment.Length == 0) break;
            nameBytes.AddRange(fragment.Take(nameLength - nameBytes.Count));
        }
        return nameBytes.Count > 0 ? Encoding.UTF8.GetString([.. nameBytes]).TrimEnd('\0') : null;
    }

    private async Task<string?> ReadCenturionSerialAsync(IReadOnlyDictionary<ushort, byte> features, CenturionDeviceRequest request) {
        if (!features.TryGetValue(0x0100, out byte deviceInfoIndex)) return null;
        byte[]? response = await request(deviceInfoIndex, 0x20, []);
        if (response == null || response.Length < 2) return null;
        int serialLength = Math.Min(response[0], response.Length - 1);
        return serialLength > 0 ? Encoding.ASCII.GetString(response.AsSpan(1, serialLength)).TrimEnd('\0') : null;
    }
    private void ScheduleCenturionDeviceInfoLoad(string deviceId, IReadOnlyDictionary<ushort, byte> features,
        CenturionDeviceRequest request) {
        if (!features.TryGetValue(0x0100, out byte deviceInfoIndex)) return;
        lock (_centurionPresenceSync) { if (!_centurionDeviceInfoLoads.Add(deviceId)) return; }

        Task loadTask = Task.Run(async () => {
            bool loaded = false;
            try {
                await Task.Delay(TimeSpan.FromSeconds(2), LifetimeToken);
                lock (_centurionPresenceSync) { if (_centurionConnectionState == CenturionConnectionState.Disconnected) return; }
                CenturionHardwareInfo? hardware = null;
                byte[]? hardwareResponse = await request(deviceInfoIndex, 0x00, []);
                _ = hardwareResponse != null && CenturionDeviceInfoCodec.TryDecodeHardware(hardwareResponse, out hardware);
                List<CenturionFirmwareInfo> firmware = [];
                HashSet<string> seenFirmware = [];
                for (byte index = 0; index < 8; index++) {
                    byte[]? response = await request(deviceInfoIndex, 0x10, [index]);
                    if (response == null ||
                        !CenturionDeviceInfoCodec.TryDecodeFirmware(response, out CenturionFirmwareInfo? entry) ||
                        entry == null) break;
                    int signatureLength = Math.Min(response.Length, 5 + response[4]);
                    string signature = Convert.ToHexString(response.AsSpan(0, signatureLength));
                    if (!seenFirmware.Add(signature)) break;
                    firmware.Add(entry);
                }
                loaded = hardware != null || firmware.Count > 0;
                if (!loaded) return;
                UpdateCenturion(x => {
                    x.HardwareModelId = hardware == null ? null : FormatHex(hardware.ModelId, 2);
                    x.HardwareRevision = hardware == null ? null : FormatHex(hardware.HardwareRevision, 2);
                    x.HardwareProductId = hardware == null ? null : FormatHex(hardware.ProductId, 4);
                    x.Firmware = firmware.Select(f => new CenturionFirmwareDiagnostic(FormatHex(f.Type, 2), f.Name, f.Version)).ToList();
                });
                Log("loaded read-only Centurion device information");
            } catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
            catch (Exception ex) {
                RecordError($"Centurion device info load failed: {ex.GetType().Name}: {ex.Message}");
            } finally {
                if (!loaded) {
                    lock (_centurionPresenceSync) _centurionDeviceInfoLoads.Remove(deviceId);
                }
            }
        }, LifetimeToken);
        TrackBackgroundTask(loadTask);
    }

    private void EnsureCenturionPolling() {
        if (Interlocked.Exchange(ref _centurionPolling, 1) == 0) TrackBackgroundTask(Task.Run(PollCenturionAsync, LifetimeToken));
    }
    private Task PollCenturionAsync() => BatteryPollingLoop.RunAsync(
        token => Task.Delay(TimeSpan.FromSeconds(GlobalSettings.settings.PollPeriod), token),
        async _ => {
            if (CurrentCenturionTarget is { } target)
                await ProbeCenturionPresenceAsync(target, true, "centurionBatteryUnavailable");
        }, TimeSpan.Zero, ex => RecordError($"Centurion poll failed: {ex.GetType().Name}: {ex.Message}"), LifetimeToken);
    private async Task<bool> ProbeCenturionPresenceAsync(CenturionPresenceTarget target, bool forcePublish,
        string reason = "centurionPresenceUnavailable") {
        var update = await CreateCenturionBatteryUpdateAsync(target.DeviceId, target.Features, target.Request);
        if (!ReferenceEquals(target, CurrentCenturionTarget)) return false;
        if (update == null) {
            RegisterCenturionTransportFailure(target.DeviceId, reason);
            return false;
        }
        bool wasOffline = ResetCenturionTransportFailures(target.DeviceId);
        if (wasOffline || forcePublish) HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.UPDATE, update);
        return true;
    }

    private void RegisterCenturionTransportFailure(string deviceId, string reason) {
        int failures;
        lock (_offlineSignalledDeviceIds) {
            failures = _centurionFailureCounts.TryGetValue(deviceId, out int existing) ? existing + 1 : 1;
            _centurionFailureCounts[deviceId] = failures;
        }
        int threshold = GlobalSettings.settings.ConsecutiveFailureThreshold;
        AddEvent($"Centurion transport degraded: {reason} ({failures}/{threshold}).");
        if (DeviceTransportPolicy.ShouldSignalOffline(failures, threshold)) {
            SignalOffline(deviceId);
            if (failures == threshold) RecoverTransport(reason);
        }
    }

    private bool ResetCenturionTransportFailures(string deviceId) {
        bool wasOffline;
        lock (_offlineSignalledDeviceIds) {
            wasOffline = _offlineSignalledDeviceIds.Remove(deviceId);
            _centurionFailureCounts.Remove(deviceId);
        }
        RecordCommandSuccess();
        return wasOffline;
    }

    private void SignalOffline(string deviceId, bool bypassDeferral = false) {
        bool wasAlreadySignalled;
        lock (_offlineSignalledDeviceIds) {
            wasAlreadySignalled = !_offlineSignalledDeviceIds.Add(deviceId);
            if (wasAlreadySignalled && !bypassDeferral) return;
        }
        HidppManagerContext.Instance.SignalDeviceOffline(new DeviceOfflineMessage(deviceId), bypassDeferral, wasAlreadySignalled);
    }

    internal void SignalKnownDevicesOffline(string reason, bool bypassDeferral = false,
        IReadOnlySet<string>? stillOnlineDeviceIds = null) {
        var deviceIds = KnownDeviceIds;
        if (deviceIds.Length == 0) return;
        Log($"signalling offline for {deviceIds.Length} known device(s) after {reason}");
        foreach (string deviceId in deviceIds) {
            if (stillOnlineDeviceIds?.Contains(deviceId) == true) continue;
            SignalOffline(deviceId, bypassDeferral);
        }
    }

    private async Task<UpdateMessage?> CreateCenturionBatteryUpdateAsync(string deviceId,
        IReadOnlyDictionary<ushort, byte> features, CenturionDeviceRequest request) {
        if (!features.TryGetValue(0x0104, out byte batteryIndex)) return null;
        byte[]? response = await request(batteryIndex, 0x00, []);
        UpdateCenturion(x => x.BatteryRawResponse = FormatBytes(response));
        return response is { Length: > 0 } ? CreateCenturionBatteryUpdate(deviceId, response) : null;
    }
    private static UpdateMessage? CreateCenturionBatteryUpdate(string deviceId, ReadOnlySpan<byte> response) {
        BatteryUpdateReturn? battery = CenturionBatteryCodec.Decode(response);
        if (battery == null) return null;
        if (!battery.Value.IsValid) {
            RecordError("Rejected invalid Centurion battery percentage.");
            return null;
        }
        return new UpdateMessage(deviceId, battery.Value.batteryPercentage, battery.Value.status, battery.Value.batteryMVolt,
            DateTimeOffset.Now, -1);
    }

    private async Task<bool> ProbeCenturionDeviceAddressAsync() {
        if (_centurionReportId != CENTURION_ADDRESSED_REPORT_ID || _centurionDeviceAddress != null) return false;
        if (!await _centurionCommandSemaphore.WaitAsync(COMMAND_QUEUE_TIMEOUT, LifetimeToken)) return false;
        try {
            byte[] payload = [0x00, 0x10, 0x00, 0x00, 0x00];
            for (int address = 0; address <= byte.MaxValue && !Disposed; address++) {
                _centurionDeviceAddress = (byte)address;
                _centurionProbeAttempts++;
                await WriteCenturionCplAsync(payload);
                byte[]? inner = await ReadCenturionInnerAsync(8);
                if (inner is { Length: >= 2 } && inner[0] == 0x00 && (inner[1] & 0xF0) == 0x10) {
                    UpdateCenturion(x => {
                        x.DeviceAddress = CenturionAddress;
                        x.ProbeAttempts = _centurionProbeAttempts;
                    });
                    return true;
                }
            }
            _centurionDeviceAddress = null;
            return false;
        } finally { _centurionCommandSemaphore.Release(); }
    }

    private async Task<byte[]?> CenturionRequestAsync(byte featureIndex, byte function, byte[] parameters, int timeout = 1000) {
        if (!await _centurionCommandSemaphore.WaitAsync(COMMAND_QUEUE_TIMEOUT, LifetimeToken)) return null;
        try {
            byte functionSw = (byte)((function & 0xF0) | NextCenturionSwId());
            byte[] payload = [featureIndex, functionSw, .. parameters];
            return await CenturionCplRequestAsync(payload, timeout, x =>
                x.Length >= 2 && x[0] == featureIndex && x[1] == functionSw ? x[2..] : null);
        } finally { _centurionCommandSemaphore.Release(); }
    }

    private async Task<byte[]?> CenturionBridgeRequestAsync(byte bridgeIndex, byte subFeatureIndex, byte subFunction,
        byte[] parameters, int timeout = 1500) {
        if (!await _centurionCommandSemaphore.WaitAsync(COMMAND_QUEUE_TIMEOUT, LifetimeToken)) return null;
        try {
            byte swId = NextCenturionSwId();
            byte subFunctionSw = (byte)((subFunction & 0xF0) | swId);
            byte[] subMessage = [0x00, subFeatureIndex, subFunctionSw, .. parameters];
            byte[] payload = [bridgeIndex, (byte)(0x10 | swId),
                (byte)(subMessage.Length >> 8), (byte)subMessage.Length, .. subMessage];
            // The response may precede the ACK. Only the correlated bridge
            // response completes the request, so the ACK needs no separate wait.
            return await CenturionCplRequestAsync(payload, timeout, inner =>
                inner.Length >= 7 && inner[0] == bridgeIndex && inner[1] == 0x10 &&
                inner[4] == 0 && inner[5] == subFeatureIndex && inner[6] == subFunctionSw ? inner[7..] : null);
        } finally { _centurionCommandSemaphore.Release(); }
    }

    private async Task<byte[]?> CenturionCplRequestAsync(byte[] payload, int timeout, Func<byte[], byte[]?> match) {
        long started = Stopwatch.GetTimestamp();
        await WriteCenturionCplAsync(payload);
        LifetimeToken.ThrowIfCancellationRequested();
        double remaining = timeout - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return remaining <= 0 ? null : await ReadCenturionInnerAsync((int)Math.Ceiling(remaining), match);
    }
    private async Task WriteCenturionCplAsync(byte[] payload) {
        byte[] frame = CenturionFrameCodec.BuildFrame(_centurionReportId, _centurionDeviceAddress, payload);
        CenturionTraceWriter.Record("tx", _shortEndpoint.ProductId, _shortEndpoint.PathHash, frame);
        await _devShort.WriteAsync(frame);
    }
    private Task<byte[]?> ReadCenturionInnerAsync(int timeout, Func<byte[], byte[]?>? match = null) =>
        ReadResponseAsync(timeout, frame => {
            if (!CenturionFrameCodec.TryExtractPayload(frame, out byte reportId, out byte? address, out byte[] payload) ||
                reportId != _centurionReportId || (reportId == CENTURION_ADDRESSED_REPORT_ID && address != _centurionDeviceAddress))
                return null;
            return match == null ? payload : match(payload);
        });
    private async Task<byte[]?> ReadResponseAsync(int timeout, Func<byte[], byte[]?> match) {
        CancellationToken lifetime = LifetimeToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        deadline.CancelAfter(timeout);
        try {
            while (true) {
                deadline.Token.ThrowIfCancellationRequested();
                byte[]? response = match(await _channel.Reader.ReadAsync(deadline.Token));
                if (response != null) return response;
            }
        } catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { return null; }
    }

    private byte NextCenturionSwId() {
        _centurionSwId++;
        if (_centurionSwId == 0 || _centurionSwId > 0x0F) _centurionSwId = 0x01;
        return _centurionSwId;
    }
    public async Task<byte[]> WriteRead10(HidDevicePtr hidDevicePtr, byte[] buffer, int timeout = DEFAULT_COMMAND_TIMEOUT) {
        ObjectDisposedException.ThrowIf(_disposeCount > 0, this);
        if (hidDevicePtr == IntPtr.Zero || buffer is not { Length: >= 4 }) return [];
        if (!await _commandSemaphore.WaitAsync(COMMAND_QUEUE_TIMEOUT, LifetimeToken)) {
            RecordError("HID++ 1.0 command queue timeout.");
            return [];
        }
        try {
            DrainResponseChannel();
            if (await hidDevicePtr.WriteAsync(buffer) <= 0) return [];
            byte[]? response = await ReadResponseAsync(timeout, ret =>
                ret.Length >= 4 && ret[0] == 0x10 && ret.AsSpan(1, 3).SequenceEqual(buffer.AsSpan(1, 3)) ? ret : null);
            if (response != null) RecordCommandSuccess();
            return response ?? [];
        } finally { _commandSemaphore.Release(); }
    }

    public async Task<Hidpp20> WriteRead20(HidDevicePtr hidDevicePtr, Hidpp20 buffer, int timeout = DEFAULT_COMMAND_TIMEOUT,
        bool ignoreHID10 = true, int? maxAttempts = null, bool allowC54dRecovery = true) {
        ObjectDisposedException.ThrowIf(_disposeCount > 0, this);
        if (hidDevicePtr == IntPtr.Zero || buffer.Length < 4) return (Hidpp20)Array.Empty<byte>();
        byte[] request = (byte[])buffer;
        bool targetsShortEndpoint = (nint)hidDevicePtr == (nint)_devShort;
        bool c54dShortRequest = ShouldUseC54dRecovery(targetsShortEndpoint, request, buffer, allowC54dRecovery);
        int commandTimeout = c54dShortRequest ? Math.Max(timeout, C54D_COMMAND_TIMEOUT) : timeout;
        int attempts = HidCommandAttemptPolicy.GetAttempts(c54dShortRequest, maxAttempts);
        if (!await _commandSemaphore.WaitAsync(COMMAND_QUEUE_TIMEOUT, LifetimeToken)) {
            RecordError("HID++ 2.0 command queue timeout.");
            return (Hidpp20)Array.Empty<byte>();
        }
        try {
            DrainResponseChannel();
            for (int attempt = 1; attempt <= attempts; attempt++) {
                HidDevicePtr writeDevice = targetsShortEndpoint ? _devShort : hidDevicePtr;
                int written = await writeDevice.WriteAsync(request);
                Hidpp20 ret = written > 0
                    ? await ReadMatchingHidpp20Async(buffer, commandTimeout, ignoreHID10, c54dShortRequest)
                    : Array.Empty<byte>();
                if (ret.Length > 0) {
                    if (c54dShortRequest && ret.GetFeatureIndex() == 0x8F)
                        RecordTransportFailure("hidProtocolError", request, attempt);
                    return ret;
                }
                string failure = written <= 0 ? "hidWriteFailed" : "hidReadTimeout";
                RecordTransportFailure(failure, request, attempt);
                if (c54dShortRequest) {
                    ret = await TryC54dLongReportFallbackAsync(buffer, request, commandTimeout, ignoreHID10, attempt);
                    if (ret.Length > 0) return ret;
                } else if (written <= 0 && targetsShortEndpoint) ReopenEndpoint(_shortEndpoint, failure);
                if (attempt < attempts) await Task.Delay(COMMAND_RETRY_DELAY_MS * attempt, LifetimeToken);
            }
            return (Hidpp20)Array.Empty<byte>();
        } finally { _commandSemaphore.Release(); }
    }

    private async Task<Hidpp20> ReadMatchingHidpp20Async(Hidpp20 buffer, int timeout, bool ignoreHID10, bool preferNonErrorResponse = false) {
        byte[]? firstError = null;
        byte[]? response = await ReadResponseAsync(timeout, frame => {
            if (frame.Length < 4 || frame[0] is not (0x10 or 0x11) || frame[1] != buffer.GetDeviceIdx()) return null;
            if (!ignoreHID10 && frame[2] == 0x8F) {
                if (!preferNonErrorResponse) return frame;
                firstError ??= frame;
                return null;
            }
            if (frame[2] != buffer.GetFeatureIndex() || frame[3] != buffer[3]) return null;
            RecordCommandSuccess();
            return frame;
        });
        return response ?? firstError ?? Array.Empty<byte>();
    }

    private void DrainResponseChannel() {
        int drained = 0;
        while (_channel.Reader.TryRead(out _)) drained++;
        if (drained > 0) AddEvent($"Discarded {drained} stale HID responses before command.");
    }
    private bool ShouldUseC54dRecovery(bool targetsShortEndpoint, byte[] request, Hidpp20 buffer, bool allowC54dRecovery) =>
        HidCommandAttemptPolicy.ShouldUseC54dRecovery(allowC54dRecovery, targetsShortEndpoint,
            _shortEndpoint.ProductId == LIGHTSPEED_C54D_RECEIVER, _devLong != IntPtr.Zero, request.Length,
            request.Length > 0 ? request[0] : (byte)0, buffer.GetDeviceIdx());
    private async Task<Hidpp20> TryC54dLongReportFallbackAsync(Hidpp20 buffer, byte[] shortRequest, int timeout, bool ignoreHID10, int attempt) {
        HidDevicePtr longDevice = _devLong;
        if (longDevice == IntPtr.Zero) return (Hidpp20)Array.Empty<byte>();
        byte[] longRequest = CreateLongReport(shortRequest);
        int written = await longDevice.WriteAsync(longRequest);
        if (written <= 0) {
            RecordTransportFailure("hidLongWriteFailed", longRequest, attempt);
            ReopenEndpoint(_longEndpoint!, "hidLongWriteFailed");
            return (Hidpp20)Array.Empty<byte>();
        }
        Hidpp20 ret = await ReadMatchingHidpp20Async(buffer, timeout, ignoreHID10, true);
        if (ret.Length == 0) {
            RecordTransportFailure("hidLongReadTimeout", longRequest, attempt);
            return ret;
        }
        if (ret.GetFeatureIndex() == 0x8F) {
            RecordTransportFailure("hidLongProtocolError", longRequest, attempt);
            return (Hidpp20)Array.Empty<byte>();
        }
        return ret;
    }

    private static byte[] CreateLongReport(byte[] shortRequest) {
        byte[] longRequest = new byte[20];
        longRequest[0] = 0x11;
        Array.Copy(shortRequest, 1, longRequest, 1, shortRequest.Length - 1);
        return longRequest;
    }
    private void ReopenEndpoint(HidEndpointInfo endpoint, string reason) {
        lock (_reopenSync) {
            if (Disposed) return;
            bool isShort = ReferenceEquals(endpoint, _shortEndpoint);
            string kind = isShort ? "Short" : "Long";
            // Retain the closed SafeHandle as the reader identity until JoinReader
            // succeeds. A second recovery must wait for the same retiring reader.
            ref HidDevicePtr slot = ref (isShort ? ref _devShort : ref _devLong);
            HidDevicePtr previous = slot;
            MarkExpectedClose(previous);
            CloseEndpoint(previous);
            string? failure = null;
            if (!JoinReader(previous)) failure = $"reopen{kind}ReaderStopTimeout";
            else if (!Disposed) {
                HidDevicePtr reopened = OpenEndpoint(endpoint);
                lock (_handleSync) slot = reopened;
                if (reopened != IntPtr.Zero) {
                    if (_readCts != null) StartReadThread(reopened, _readCts.Token);
                    Log($"reopened {kind.ToLowerInvariant()} endpoint after {reason}");
                    return;
                }
                failure = $"reopen{kind}Failed";
            }
            if (failure != null) {
                AddFailure(failure);
                if (isShort) SignalKnownDevicesOffline(failure);
            }
        }
    }
    private static void CloseEndpoint(HidDevicePtr dev) => dev.Dispose();
    private bool JoinReader(HidDevicePtr dev) {
        if (dev.SafeHandle == null) return true;
        Thread? reader;
        lock (_taskSync) _readerThreads.TryGetValue(dev.SafeHandle, out reader);
        if (reader is { IsAlive: true } && !reader.Join(THREAD_JOIN_TIMEOUT_MS)) {
            RecordError($"HID reader did not stop before endpoint reopen after {THREAD_JOIN_TIMEOUT_MS}ms.");
            return false;
        }
        _ = ConsumeExpectedClose(dev);
        return true;
    }

    private void MarkExpectedClose(HidDevicePtr dev) {
        if (dev.SafeHandle == null) return;
        lock (_handleSync) _expectedClosedHandles.Add(dev.SafeHandle);
    }
    private bool ConsumeExpectedClose(HidDevicePtr dev) {
        if (dev.SafeHandle == null) return false;
        lock (_handleSync) return _expectedClosedHandles.Remove(dev.SafeHandle);
    }
    private void RecordTransportFailure(string reason, byte[] request, int attempt) {
        AddFailure(reason);
        Log($"{reason} attempt={attempt} request={FormatBytes(request)}");
    }
    public async Task<bool> Ping20(byte deviceId, int timeout = DEFAULT_COMMAND_TIMEOUT, bool ignoreHIDPP10 = true,
        int? maxAttempts = null, bool allowC54dRecovery = true) {
        ObjectDisposedException.ThrowIf(_disposeCount > 0, this);
        if (_devShort == IntPtr.Zero) return false;
        byte pingPayload = ++_pingPayload;
        Hidpp20 buffer = new byte[7] { 0x10, deviceId, 0x00, 0x10 | SW_ID, 0x00, 0x00, pingPayload };
        Hidpp20 ret = await WriteRead20(_devShort, buffer, timeout, ignoreHIDPP10, maxAttempts, allowC54dRecovery);
        bool success = ret.Length >= 7 && ret.GetFeatureIndex() == 0x00 && ret.GetSoftwareId() == SW_ID
            && ret.GetParam(2) == pingPayload;
        RecordPing(deviceId, success);
        return success;
    }

    internal void RecordDeviceDiscovery(string deviceIndex, string deviceName, DeviceType deviceType,
        string identifier, IReadOnlyDictionary<ushort, byte> featureMap, string? selectedBatteryFeature,
        string? lastBatteryResponse, HidppDeviceIdentity? identity = null) {
        DeviceDiscoveryDiagnostic deviceDiagnostic = new(deviceIndex, deviceName, deviceType.ToString(),
            HashForDiagnostics(identifier), identity?.ToDiagnostic(), FormatFeatureMap(featureMap),
            selectedBatteryFeature, lastBatteryResponse);
        UpdateSession(_diagnostics, x => {
            x.Devices.RemoveAll(y => y.IdentifierHash == deviceDiagnostic.IdentifierHash);
            x.Devices.Add(deviceDiagnostic);
        });
        RegisterKnownDevice(identifier);
    }

    private void RegisterKnownDevice(string deviceId) {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        lock (_knownDeviceIds) _knownDeviceIds.Add(deviceId);
    }
    private void RecordPing(byte deviceId, bool success) => UpdateSession(_diagnostics, x => x.PingResults[FormatHex(deviceId, 2)] = success);
    private void Log(string message) => AddEvent($"0x{ProductId:X4}: {message}");
    private void AddFailure(string reason) {
        UpdateSession(_diagnostics, x => {
            if (!x.FailureReasons.Contains(reason)) x.FailureReasons.Add(reason);
        });
        Log(reason);
    }
}
