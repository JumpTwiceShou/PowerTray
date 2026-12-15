using System.Text.Json.Serialization;
namespace LGSTrayHID;
internal sealed class NativeDiagnosticsSnapshot {
    public int SchemaVersion { get; set; } = 3;
    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastSuccessfulCommandAt { get; set; }
    public string? LastError { get; set; }
    public List<HidEndpointDiagnostic> HidEnumeration { get; set; } = [];
    public List<HidEndpointDiagnostic> UnsupportedHidDevices { get; set; } = [];
    public List<DiscoverySessionDiagnostic> NativeDiscovery { get; set; } = [];
    public List<NativeDiagnosticEvent> RecentEvents { get; set; } = [];
}

internal sealed record HidEndpointDiagnostic(string VendorId, string ProductId, string ReleaseNumber,
    string? ManufacturerString, string? ProductString, string? SerialNumberHash, string PathHash,
    string UsagePage, string Usage, int InterfaceNumber, string ContainerIdHash, string HidppMessageType,
    string OpenStatus, string GroupKeyHash);

internal sealed class DiscoverySessionDiagnostic {
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
    public string ProductId { get; set; } = string.Empty;
    public string SelectedShortEndpoint { get; set; } = string.Empty;
    public string? SelectedLongEndpoint { get; set; }
    public List<string> FailureReasons { get; set; } = [];
    public string? ReceiverDiscoveryResponse { get; set; }
    public Dictionary<string, bool> PingResults { get; set; } = [];
    public List<DeviceDiscoveryDiagnostic> Devices { get; set; } = [];
    public CenturionDiscoveryDiagnostic? Centurion { get; set; }
}

internal sealed record DeviceDiscoveryDiagnostic(string DeviceIndex, string? DeviceName, string? DeviceType,
    string? IdentifierHash, DeviceIdentityDiagnostic? Identity, Dictionary<string, string> FeatureMap,
    string? SelectedBatteryFeature, string? LastBatteryResponse);
internal sealed record DeviceIdentityDiagnostic(string Source, string? UnitIdHash, string? ModelIdHash,
    bool SerialNumberSupported, string? SerialNumberHash, string? DeviceInfoRawResponseHash,
    string? SerialRawResponseHash, string? FallbackReason);

internal sealed class CenturionDiscoveryDiagnostic {
    public string ReportId { get; set; } = string.Empty;
    public string? DeviceAddress { get; set; }
    public int ProbeAttempts { get; set; }
    public Dictionary<string, string> DongleFeatureMap { get; set; } = [];
    public Dictionary<string, string> DongleFeatureMetadata { get; set; } = [];
    public string? BridgeIndex { get; set; }
    public Dictionary<string, string> SubDeviceFeatureMap { get; set; } = [];
    public Dictionary<string, string> SubDeviceFeatureMetadata { get; set; } = [];
    public string? BatteryRawResponse { get; set; }
    public string? HardwareModelId { get; set; }
    public string? HardwareRevision { get; set; }
    public string? HardwareProductId { get; set; }
    public List<CenturionFirmwareDiagnostic> Firmware { get; set; } = [];
}

internal sealed record CenturionFirmwareDiagnostic(string Type, string Name, string Version);
internal sealed record NativeDiagnosticEvent(DateTimeOffset Time, string Message);

internal static class NativeDiagnosticsStore {
    private const int MaxEvents = 200;
    private static readonly object Sync = new();
    private static NativeDiagnosticsSnapshot Current = new();
    private static readonly Queue<NativeDiagnosticEvent> Events = new();
    private static DateTimeOffset? _lastSuccessfulCommandAt;
    private static string? _lastError;
    public static DateTimeOffset LastSuccessfulCommandAt {
        get { lock (Sync) return _lastSuccessfulCommandAt ?? DateTimeOffset.MinValue; }
    }
    public static string? LastError { get { lock (Sync) return _lastError; } }
    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    public static void BeginDiscovery(IReadOnlyCollection<HidEndpointInfo> endpoints) {
        lock (Sync) {
            Current = new NativeDiagnosticsSnapshot();
            foreach (HidEndpointInfo endpoint in endpoints.Where(e => e.VendorId == 0x046D)) {
                var diagnostic = CreateEndpointDiagnostic(endpoint);
                Current.HidEnumeration.Add(diagnostic);
                if (endpoint.MessageType == HidppMessageType.NONE || !endpoint.OpenStatus.Equals("opened", StringComparison.OrdinalIgnoreCase))
                    Current.UnsupportedHidDevices.Add(diagnostic);
            }
        }
        AddEvent($"Rediscover started; endpoints={endpoints.Count}");
    }

    public static DiscoverySessionDiagnostic AddSession(HidEndpointInfo shortEndpoint, HidEndpointInfo? longEndpoint) {
        DiscoverySessionDiagnostic session = new() {
            ProductId = FormatHex(shortEndpoint.ProductId, 4), SelectedShortEndpoint = shortEndpoint.SafeId,
            SelectedLongEndpoint = longEndpoint?.SafeId,
        };
        lock (Sync) Current.NativeDiscovery.Add(session);
        AddEvent($"Session created for product 0x{shortEndpoint.ProductId:X4}");
        return session;
    }

    public static void ReattachSession(DiscoverySessionDiagnostic session) {
        lock (Sync) { if (!Current.NativeDiscovery.Contains(session)) Current.NativeDiscovery.Add(session); }
    }
    public static void UpdateSession(DiscoverySessionDiagnostic session, Action<DiscoverySessionDiagnostic> update) {
        lock (Sync) update(session);
    }
    public static void RecordCommandSuccess() {
        lock (Sync) {
            _lastSuccessfulCommandAt = DateTimeOffset.UtcNow;
            _lastError = null;
        }
    }
    public static void RecordError(string error) {
        lock (Sync) {
            _lastError = error;
            AddEvent(error);
        }
    }
    public static void AddEvent(string message) {
        lock (Sync) {
            Events.Enqueue(new(DateTimeOffset.Now, message));
            while (Events.Count > MaxEvents) _ = Events.Dequeue();
        }
    }
    public static string GetJson() {
        lock (Sync) {
            Current.RecentEvents = Events.ToList();
            Current.LastSuccessfulCommandAt = _lastSuccessfulCommandAt;
            Current.LastError = _lastError;
            return JsonSerializer.Serialize(Current, JsonOptions);
        }
    }

    public static string GetSummary() {
        lock (Sync) {
            int recognizedDevices = Current.NativeDiscovery.Sum(x => x.Devices.Count);
            int failedSessions = Current.NativeDiscovery.Count(x => x.FailureReasons.Count > 0);
            return $"Logitech HID endpoints: {Current.HidEnumeration.Count}; unsupported HID endpoints: {Current.UnsupportedHidDevices.Count}; " +
                $"sessions: {Current.NativeDiscovery.Count}; devices: {recognizedDevices}; sessions with failures: {failedSessions}";
        }
    }

    public static string HashForDiagnostics(string? value) {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }
    internal static Dictionary<string, string> FormatFeatureMap(IReadOnlyDictionary<ushort, byte> features) =>
        features.OrderBy(x => x.Value).ToDictionary(x => FormatHex(x.Key, 4), x => FormatHex(x.Value, 2));
    internal static Dictionary<string, string> FormatFeatureMetadata(IEnumerable<CenturionFeatureDescriptor> features) =>
        features.OrderBy(x => x.Index).GroupBy(x => x.FeatureId)
            .ToDictionary(x => FormatHex(x.Key, 4),
                x => {
                    CenturionFeatureDescriptor feature = x.Last();
                    return $"index={FormatHex(feature.Index, 2)},type={FormatHex(feature.Type, 2)},version={feature.Version}";
                });
    internal static string FormatBytes(byte[]? bytes) => bytes == null ? string.Empty : Convert.ToHexString(bytes);
    internal static string FormatHex(int value, int digits) => $"0x{value.ToString($"X{digits}")}";
    private static HidEndpointDiagnostic CreateEndpointDiagnostic(HidEndpointInfo e) => new(
        FormatHex(e.VendorId, 4), FormatHex(e.ProductId, 4), FormatHex(e.ReleaseNumber, 4), e.ManufacturerString,
        e.ProductString, e.SerialNumberHash, e.PathHash, FormatHex(e.UsagePage, 4), FormatHex(e.Usage, 4), e.InterfaceNumber,
        e.ContainerId == Guid.Empty ? string.Empty : HashForDiagnostics(e.ContainerId.ToString("N")),
        e.MessageType.ToString().ToLowerInvariant(), e.OpenStatus, HashForDiagnostics(e.GroupKey));
}
