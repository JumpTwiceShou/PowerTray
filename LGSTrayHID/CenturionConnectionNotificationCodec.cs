namespace LGSTrayHID;
public enum CenturionConnectionState { Disconnected, Connected, }

public static class CenturionConnectionNotificationCodec {
    private const int ConnectionPayloadLength = 4;
    public static bool TryDecode(ReadOnlySpan<byte> frame, byte expectedReportId, byte? expectedDeviceAddress,
        byte expectedBridgeIndex, out CenturionConnectionState state) {
        state = default;
        if (!CenturionFrameCodec.TryReadPayload(frame, out byte reportId, out byte? deviceAddress, out ReadOnlySpan<byte> payload
            ) || reportId != expectedReportId || deviceAddress != expectedDeviceAddress ||
            payload.Length != ConnectionPayloadLength || payload[0] != expectedBridgeIndex || payload[1] != 0x00) return false;
        int descriptorListLength = ((payload[2] & 0x0F) << 8) | payload[3];
        state = descriptorListLength == 0 ? CenturionConnectionState.Disconnected : CenturionConnectionState.Connected;
        return true;
    }
}
