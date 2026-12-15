using static LGSTrayPrimitives.PowerSupplyStatus;
namespace LGSTrayHID.Features;
public static class Battery1004 {
    public static Task<BatteryUpdateReturn?> GetBatteryAsync(HidppDevice device) => BatteryFeature.ReadAsync(device, 0x1004);
    public static BatteryUpdateReturn Decode(byte batteryPercentage, byte statusByte) {
        PowerSupplyStatus status = statusByte switch {
            0 => POWER_SUPPLY_STATUS_DISCHARGING,
            1 or 2 => POWER_SUPPLY_STATUS_CHARGING,
            3 => POWER_SUPPLY_STATUS_FULL,
            _ => POWER_SUPPLY_STATUS_NOT_CHARGING,
        };
        return new BatteryUpdateReturn(batteryPercentage, status, -1);
    }
}
