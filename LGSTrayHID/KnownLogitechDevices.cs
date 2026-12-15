namespace LGSTrayHID;
internal static class KnownLogitechDevices {
    private static readonly Dictionary<ushort, string> HeadsetProductNames = new() {
        [0x0A66] = "G533 Gaming Headset", [0x0A87] = "G935 Gaming Headset", [0x0AB5] = "G733 Gaming Headset",
        [0x0ABA] = "PRO X Wireless Gaming Headset", [0x0AC4] = "G535 Gaming Headset", [0x0AFE] = "G733 Gaming Headset",
        [0x0AF7] = "PRO X 2 Lightspeed Gaming Headset", [0x0B18] = "G522 LIGHTSPEED Gaming Headset",
        [0x0B19] = "G522 LIGHTSPEED Gaming Headset",
    };
    public static string GetDisplayName(string name, DeviceType deviceType, ushort productId = 0) =>
        (productId, name, deviceType) switch {
            (0x0AF7, _, _) => "PRO X 2 Lightspeed Gaming Headset",
            (0x0B18 or 0x0B19, _, _) => "G522 LIGHTSPEED Gaming Headset",
            (0x0AB5 or 0x0AFE, _, _) => "G733 Gaming Headset",
            (_, "PRO X 2 LIGHTSPEED", DeviceType.Headset) => "PRO X 2 Lightspeed Gaming Headset",
            (_, "PRO X2 SUPERSTRIKE", DeviceType.Mouse) => "PRO X2 SUPERSTRIKE Wireless Mouse",
            _ => name,
        };
    public static DeviceType GetDeviceType(string name, DeviceType detectedType, ushort productId = 0) {
        if (HeadsetProductNames.ContainsKey(productId)) return DeviceType.Headset;
        return name.Contains("Headset", StringComparison.OrdinalIgnoreCase) ? DeviceType.Headset : detectedType;
    }
    public static bool IsCenturionProduct(ushort productId) => productId is 0x0AF7 or 0x0B18 or 0x0B19;
    public static bool IsCenturionEndpointCandidate(HidEndpointInfo endpoint) =>
        endpoint.VendorId == 0x046D && endpoint.OpenStatus.Equals("opened", StringComparison.OrdinalIgnoreCase) &&
            endpoint.UsagePage == 0xFFA0 && endpoint.MessageType == HidppMessageType.CENTURION;
    public static bool TryGetCenturionReportId(ushort productId, out byte reportId) {
        reportId = productId switch {
            0x0AF7 => CenturionFrameCodec.ReportId,
            0x0B18 or 0x0B19 => CenturionFrameCodec.AddressedReportId,
            _ => default
        };
        return IsCenturionProduct(productId);
    }
    public static string GetFallbackName(DeviceType deviceType, ushort productId) =>
        HeadsetProductNames.TryGetValue(productId, out string? name) ? name : deviceType switch {
                DeviceType.Headset => "Logitech Headset",
                DeviceType.Keyboard => "Logitech Keyboard",
                _ => "Logitech Device",
            };
}
