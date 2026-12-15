namespace LGSTrayHID.Features;
public readonly record struct BatteryUpdateReturn {
    public readonly double batteryPercentage;
    public readonly PowerSupplyStatus status;
    public readonly int batteryMVolt;
    internal bool IsValid => batteryPercentage is >= 0 and <= 100;
    public BatteryUpdateReturn() {
        this.batteryPercentage = 0;
        this.status = PowerSupplyStatus.POWER_SUPPLY_STATUS_UNKNOWN;
        this.batteryMVolt = -1;
    }
    public BatteryUpdateReturn(double batteryPercentage, PowerSupplyStatus status, int batteryMVolt) {
        this.batteryPercentage = batteryPercentage;
        this.status = status;
        this.batteryMVolt = batteryMVolt;
    }
}
internal static class BatteryFeature {
    internal static async Task<BatteryUpdateReturn?> ReadAsync(HidppDevice device, ushort featureId) {
        if (!device.FeatureMap.TryGetValue(featureId, out byte index)) return null;
        byte function = featureId == 0x1004 ? (byte)0x10 : (byte)0;
        Hidpp20 request = new byte[] { 0x10, device.DeviceIdx, index, (byte)(function | HidppDevices.SW_ID), 0, 0, 0 };
        Hidpp20 reply = await device.Parent.WriteRead20(device.Parent.DevShort, request);
        return reply.Length < 7 || reply.GetFeatureIndex() == 0x8F
            ? null : Decode(featureId, reply.GetParam(0), reply.GetParam(1), reply.GetParam(2));
    }
    internal static BatteryUpdateReturn? Decode(ushort featureId, byte first, byte second, byte third) => featureId switch {
        0x1000 => Battery1000.Decode(first, third),
        0x1001 => Battery1001.Decode(first, second, third),
        0x1004 => Battery1004.Decode(first, third),
        0x1F20 => Battery1F20.Decode(first, second, third),
        _ => null,
    };
}
