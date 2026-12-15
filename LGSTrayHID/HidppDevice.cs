using static LGSTrayHID.HidppDevices;
#if DEBUG
using Log = System.Console;
#else
using Log = System.Diagnostics.Debug;
#endif

namespace LGSTrayHID;
public class HidppDevice(HidppDevices parent, byte deviceIdx) {
    private readonly SemaphoreSlim _initSemaphore = new(1, 1);
    private readonly object _batteryStateSync = new();
    private readonly AdaptiveBatteryPollSchedule _batteryPollSchedule = new();
    private ushort? _selectedBatteryFeatureId;
    public string DeviceName { get; private set; } = string.Empty;
    public int DeviceType { get; private set; } = 3;
    public string Identifier { get; private set; } = string.Empty;
    private BatteryUpdateReturn lastBatteryReturn;
    private bool _hasBatteryState;
    private DateTimeOffset lastUpdate = DateTimeOffset.MinValue;
    private bool _offlineSignalled;
    private int _consecutiveFailures;
    private HidppDeviceIdentity? _identity;
    internal bool IsOffline => _offlineSignalled;
    public HidppDevices Parent => parent;
    public byte DeviceIdx => deviceIdx;
    private static readonly ushort[] BatteryFeatures = [0x1000, 0x1001, 0x1004, 0x1F20];
    private Dictionary<ushort, byte> _featureMap = [];
    public Dictionary<ushort, byte> FeatureMap => Volatile.Read(ref _featureMap);
    private static bool HasParams(Hidpp20 message, int count) =>
        message.Length >= 4 + count && message.GetFeatureIndex() is not (0x8F or 0xFF);
    public async Task InitAsync() {
        await _initSemaphore.WaitAsync();
        try {
            // Require two quick, consecutive replies, then let the existing bounded
            // rediscovery schedules handle endpoints that are not ready yet.
            for (int i = 0; i < 2; i++) {
                if (!await parent.Ping20(deviceIdx, 100, maxAttempts: 1)) return;
            }
            var features = await ReadFeatureMapAsync(deviceIdx, frame => parent.WriteRead20(parent.DevShort, frame));
            if (features == null) return;
            Volatile.Write(ref _featureMap, features);
            await InitPopulateAsync();
        } finally { _initSemaphore.Release(); }
    }

    internal static async Task<Dictionary<ushort, byte>?> ReadFeatureMapAsync(byte slot, Func<byte[], Task<Hidpp20>> request) {
        async Task<byte> Lookup(ushort id) {
            var reply = await request([0x10, slot, 0, SW_ID, (byte)(id >> 8), (byte)id, 0]);
            return HasParams(reply, 1) && reply.GetParam(0) != byte.MaxValue ? reply.GetParam(0) : (byte)0;
        }
        byte featureSet = await Lookup(0x0001);
        if (featureSet == 0) return null;
        var countReply = await request([0x10, slot, featureSet, SW_ID, 0, 0, 0]);
        if (!HasParams(countReply, 1)) return null;
        // IFeatureSet excludes the root. Its final index equals GetCount().
        int count = countReply.GetParam(0);
        const int scanLimit = 64;
        Dictionary<ushort, byte> map = new() { [0] = 0, [1] = featureSet };
        for (int index = 1; index <= Math.Min(count, scanLimit); index++) {
            var reply = await request([0x10, slot, featureSet, 0x10 | SW_ID, (byte)index, 0, 0]);
            if (!HasParams(reply, 2)) continue;
            ushort id = (ushort)((reply.GetParam(0) << 8) | reply.GetParam(1));
            if (id != 0) map[id] = (byte)index;
        }
        if (count > scanLimit) {
            // Keep discovery bounded while allowing later name, identity, and battery features.
            ushort[] needed = [0x0003, 0x0005, .. BatteryFeatures];
            foreach (ushort id in needed) {
                if (map.ContainsKey(id)) continue;
                byte index = await Lookup(id);
                if (index != 0) map[id] = index;
            }
        }
        return map;
    }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0018:Inline variable declaration")]
    private async Task InitPopulateAsync() {
        Task<Hidpp20> Query(byte feature, byte function = 0, byte offset = 0) =>
            parent.WriteRead20(parent.DevShort, new byte[] { 0x10, deviceIdx, feature, (byte)(function | SW_ID), offset, 0, 0 });
        if (!_featureMap.TryGetValue(0x0005, out var nameIndex)) return;
        var length = await Query(nameIndex);
        if (!HasParams(length, 1)) return;
        byte[] name = new byte[length.GetParam(0)];
        for (int offset = 0; offset < name.Length;) {
            var chunk = await Query(nameIndex, 0x10, (byte)offset);
            if (!HasParams(chunk, 1)) return;
            int count = Math.Min(name.Length - offset, chunk.Length - 4);
            chunk.GetParams()[..count].CopyTo(name.AsSpan(offset));
            offset += count;
        }
        DeviceName = Encoding.UTF8.GetString(name).TrimEnd('\0');
        if (GlobalSettings.settings.DisabledDevices.Any(tag => DeviceName.Contains(tag, StringComparison.OrdinalIgnoreCase))) {
            Log.WriteLine($"{DeviceName} is marked as disabled");
            return;
        }
        var type = await Query(nameIndex, 0x20);
        if (HasParams(type, 1)) DeviceType = type.GetParam(0);
        DeviceType = (int)KnownLogitechDevices.GetDeviceType(DeviceName, (DeviceType)DeviceType, parent.ProductId);
        DeviceName = KnownLogitechDevices.GetDisplayName(DeviceName, (DeviceType)DeviceType, parent.ProductId);
        if (_featureMap.TryGetValue(0x0003, out var infoIndex)) {
            var info = await Query(infoIndex);
            byte[]? parameters = HasParams(info, 15) ? info.GetParams().ToArray() : null;
            byte[]? rawSerial = null, serial = null;
            if (parameters != null && (parameters[14] & 1) != 0) {
                var reply = await Query(infoIndex, 0x20);
                rawSerial = ToBytes(reply);
                if (HasParams(reply, 1)) serial = reply.GetParams()[..Math.Min(11, reply.Length - 4)].ToArray();
            }
            _identity = HidppDeviceIdentity.FromDeviceInformation(DeviceName, parent.ProductId, deviceIdx,
                parent.InterfaceNumber, parent.ReceiverStableId, parent.PersistentEndpointAlias,
                ToBytes(info), parameters, rawSerial, serial);
        } else
              _identity = HidppDeviceIdentity.CreateFallback(DeviceName, parent.ProductId, deviceIdx, parent.InterfaceNumber,
                parent.ReceiverStableId, parent.PersistentEndpointAlias, null, null, "deviceInformationFeatureMissing");
        Identifier = _identity.Identifier;

#if DEBUG
        Log.WriteLine("---");
        Log.WriteLine(DeviceName + " Ready");
        Log.WriteLine(Identifier);
        foreach ((ushort featureIdItr, string featureDesc) in new (ushort, string)[] {
            (0x1000, "Battery Unified Level"), (0x1001, "Battery Voltage"), (0x1004, "Unified Battery"),
            (0x1F20, "ADC Measurement"),
        }) {
            if (_featureMap.ContainsKey(featureIdItr)) Log.WriteLine($"0x{featureIdItr:X} - {featureDesc} Found");
        }
        Log.WriteLine("---");
#endif
        _selectedBatteryFeatureId = SelectBatteryFeatureId();
        void RecordDiscovery(string? reading) => parent.RecordDeviceDiscovery(
            $"0x{deviceIdx:X2}", DeviceName, (DeviceType)DeviceType, Identifier,
            _featureMap, GetSelectedBatteryFeature(), reading, _identity);
        RecordDiscovery(null);
        SignalOnline();
        if (!_selectedBatteryFeatureId.HasValue) return;
        BatteryUpdateReturn? initialBattery = await ReadBatteryAsync();
        bool delayFirstBatteryRetry = initialBattery is not { IsValid: true };
        if (initialBattery is { IsValid: true } battery) {
            ResetTransportFailures();
            RecordDiscovery(battery.batteryPercentage.ToString("0.##"));
            SignalBatteryUpdate(battery, true);
        } else RecordDiscovery("batteryReadFailed");
        parent.TrackBackgroundTask(Task.Run(async () => {
            var token = parent.LifetimeToken;
            if (delayFirstBatteryRetry) await Task.Delay(1000, token);
            await BatteryPollingLoop.RunAsync(
                ct => _batteryPollSchedule.WaitUntilDueAsync(GetLastUpdate, GetBatteryPollInterval, ct),
                _ => UpdateBattery(), TimeSpan.FromSeconds(GlobalSettings.settings.RetryTime),
                ex => NativeDiagnosticsStore.RecordError($"Battery poll failed for {DiagnosticId}: {ex.GetType().Name}: {ex.Message}"), token);
        }, parent.LifetimeToken));
    }
    private string DiagnosticId => NativeDiagnosticsStore.HashForDiagnostics(Identifier);
    public async Task UpdateBattery(bool forceIpcUpdate = false) {
        if (parent.Disposed || !_selectedBatteryFeatureId.HasValue) return;
        if (!await Parent.Ping20(deviceIdx, 250, false)) {
            RegisterTransportFailure("pingFailed");
            return;
        }
        BatteryUpdateReturn? ret = await ReadBatteryAsync();
        if (ret is not { IsValid: true } validated) {
            RegisterTransportFailure(ret.HasValue ? "invalidBatteryPayload" : "batteryUnavailable");
            return;
        }
        ResetTransportFailures();
        SignalBatteryUpdate(validated, forceIpcUpdate);
    }
    private Task<BatteryUpdateReturn?> ReadBatteryAsync() => !Parent.Disposed && _selectedBatteryFeatureId is ushort featureId
            ? BatteryFeature.ReadAsync(this, featureId) : Task.FromResult<BatteryUpdateReturn?>(null);
    private string? GetSelectedBatteryFeature() => _selectedBatteryFeatureId.HasValue ? $"0x{_selectedBatteryFeatureId.Value:X4}" : null;
    private ushort? SelectBatteryFeatureId() {
        foreach (ushort id in BatteryFeatures) if (FeatureMap.ContainsKey(id)) return id;
        return null;
    }
    private DateTimeOffset GetLastUpdate() { lock (_batteryStateSync) return lastUpdate; }

    private TimeSpan GetBatteryPollInterval() {
#if DEBUG
        return TimeSpan.FromSeconds(1);
#else
        return AdaptiveBatteryPollingPolicy.GetPollInterval(new AdaptiveBatteryPollingSettings(
                GlobalSettings.settings.PollPeriod, GlobalSettings.settings.DischargingPollPeriod,
                GlobalSettings.settings.ChargingPollPeriod, GlobalSettings.settings.LowBatteryPollPeriod,
                GlobalSettings.settings.LowBatteryPollThreshold), GetBatteryPollingState());
#endif
    }
    private AdaptiveBatteryPollingState GetBatteryPollingState() {
        lock (_batteryStateSync)
            return new AdaptiveBatteryPollingState(_hasBatteryState, lastBatteryReturn.batteryPercentage, lastBatteryReturn.status);
    }
    internal bool TryHandleBatteryNotification(ReadOnlySpan<byte> frame) {
        if (!_selectedBatteryFeatureId.HasValue ||
            !FeatureMap.TryGetValue(_selectedBatteryFeatureId.Value, out byte featureIndex) ||
            !HidppBatteryNotificationCodec.TryDecode(frame, deviceIdx, _selectedBatteryFeatureId.Value, featureIndex,
                out HidppBatteryNotification notification)) return false;
        if (!notification.Battery.HasValue || string.IsNullOrWhiteSpace(Identifier)) return true;
        if (notification.Battery is { IsValid: true } validated) SignalBatteryUpdate(validated, false);
        else
            NativeDiagnosticsStore.RecordError(
                $"Invalid HID++ battery event for {DiagnosticId} feature=0x{notification.FeatureId:X4}.");
        return true;
    }
    private static byte[] ToBytes(Hidpp20 message) => message.Length == 0 ? [] : (byte[])message;
    internal async Task<bool> ProbePresenceAsync(bool forcePublish = false) {
        if (Parent.Disposed || string.IsNullOrWhiteSpace(Identifier)) return false;
        if (!await Parent.Ping20(deviceIdx, 250, false)) {
            RegisterTransportFailure("presencePingFailed");
            return false;
        }
        bool wasOffline = _offlineSignalled;
        ResetTransportFailures();
        if (wasOffline || forcePublish) {
            SignalOnline();
            BatteryUpdateReturn? battery = await ReadBatteryAsync();
            if (battery is { IsValid: true } validated) SignalBatteryUpdate(validated, true);
        }
        return true;
    }

    private void SignalBatteryUpdate(BatteryUpdateReturn batStatus, bool forceIpcUpdate) {
        UpdateMessage? updateMessage = null;
        lock (_batteryStateSync) {
            batStatus = HidppBatteryNotificationCodec.PreserveKnownPercentage(_selectedBatteryFeatureId, batStatus,
                _hasBatteryState ? lastBatteryReturn : null);
            bool wasOffline = _offlineSignalled;
            lastUpdate = DateTimeOffset.Now;
            _offlineSignalled = false;
            _consecutiveFailures = 0;
            bool shouldPublish = DeviceTransportPolicy.ShouldPublishUpdate(forceIpcUpdate, wasOffline, batStatus,
                lastBatteryReturn);
            lastBatteryReturn = batStatus;
            _hasBatteryState = true;
            if (shouldPublish)
                updateMessage = new UpdateMessage(Identifier, batStatus.batteryPercentage, batStatus.status,
                    batStatus.batteryMVolt, lastUpdate);
        }
        _batteryPollSchedule.Reschedule();
        if (updateMessage == null) return;
        HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.UPDATE, updateMessage);
    }

    internal void SignalOnline() {
        if (string.IsNullOrWhiteSpace(Identifier)) return;
        _offlineSignalled = false;
        _consecutiveFailures = 0;
        HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.INIT,
            new InitMessage(Identifier, DeviceName, _selectedBatteryFeatureId.HasValue, (DeviceType)DeviceType));
    }
    private void RegisterTransportFailure(string reason) {
        int failures = Interlocked.Increment(ref _consecutiveFailures);
        int threshold = GlobalSettings.settings.ConsecutiveFailureThreshold;
        NativeDiagnosticsStore.AddEvent($"Transport degraded for {DiagnosticId}: {reason} ({failures}/{threshold})");
        if (DeviceTransportPolicy.ShouldSignalOffline(failures, threshold)) {
            NativeDiagnosticsStore.RecordError($"Device transport offline after {failures} failures: {reason}");
            SignalOffline();
            if (failures == threshold) Parent.RecoverTransport(reason);
        }
    }

    private void ResetTransportFailures() {
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        NativeDiagnosticsStore.RecordCommandSuccess();
    }
    internal void SignalOffline() {
        if (_offlineSignalled) return;
        _offlineSignalled = true;
        HidppManagerContext.Instance.SignalDeviceEvent(IPCMessageType.OFFLINE, new DeviceOfflineMessage(Identifier));
    }
}
