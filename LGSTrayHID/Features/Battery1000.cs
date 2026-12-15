using static LGSTrayPrimitives.PowerSupplyStatus;
namespace LGSTrayHID.Features;
public static class Battery1000 {
    public static Task<BatteryUpdateReturn?> GetBatteryAsync(HidppDevice device) => BatteryFeature.ReadAsync(device, 0x1000);
    public static BatteryUpdateReturn Decode(byte batteryPercentage, byte statusByte) {
        PowerSupplyStatus status = statusByte switch {
            0 => POWER_SUPPLY_STATUS_DISCHARGING,
            1 or 2 => POWER_SUPPLY_STATUS_CHARGING,
            3 => POWER_SUPPLY_STATUS_FULL,
            4 => POWER_SUPPLY_STATUS_CHARGING,
            _ => POWER_SUPPLY_STATUS_NOT_CHARGING,
        };
        double percentage = status == POWER_SUPPLY_STATUS_FULL && batteryPercentage == 0 ? 100 : batteryPercentage;
        return new BatteryUpdateReturn(percentage, status, -1);
    }
}
