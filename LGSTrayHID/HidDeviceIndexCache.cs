namespace LGSTrayHID;
internal static class HidDeviceIndexCache {
    // Endpoints have either one direct index or a set of paired receiver slots.
    private static readonly Dictionary<string, SortedSet<byte>> Indexes = new(StringComparer.OrdinalIgnoreCase);
    private static string? Key(HidEndpointInfo e) => string.IsNullOrWhiteSpace(e.ReceiverStableId) ? null :
        $"{e.VendorId:X4}:{e.ProductId:X4}:{e.InterfaceNumber}:{e.MessageType}:{e.ReceiverStableId}";
    public static bool TryGetDirect(HidEndpointInfo endpoint, out byte deviceIndex) {
        deviceIndex = default;
        if (Key(endpoint) is not { } key) return false;
        lock (Indexes) {
            if (!Indexes.TryGetValue(key, out var slots) || slots.Min is not (0 or 0xFF)) return false;
            deviceIndex = slots.Min;
            return true;
        }
    }

    public static bool RememberDirect(HidEndpointInfo endpoint, byte deviceIndex) {
        if (deviceIndex is not (0 or 0xFF) || Key(endpoint) is not { } key) return false;
        lock (Indexes) Indexes[key] = [deviceIndex];
        return true;
    }
    public static IReadOnlyList<byte> GetReceiverSlots(HidEndpointInfo endpoint) {
        if (Key(endpoint) is not { } key) return [];
        lock (Indexes) return Indexes.TryGetValue(key, out var slots) && slots.Min is >= 1 and <= 6 ? [.. slots] : [];
    }
    public static bool RememberReceiverSlot(HidEndpointInfo endpoint, byte deviceIndex) {
        if (deviceIndex is < 1 or > 6 || Key(endpoint) is not { } key) return false;
        lock (Indexes) {
            if (!Indexes.TryGetValue(key, out var slots) || slots.Min is 0 or 0xFF) Indexes[key] = slots = [];
            return slots.Add(deviceIndex);
        }
    }
    internal static void ClearForTests() { lock (Indexes) Indexes.Clear(); }
}
