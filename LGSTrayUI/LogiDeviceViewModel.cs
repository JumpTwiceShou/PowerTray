namespace LGSTrayUI;
public class LogiDeviceViewModelFactory(
    LogiDeviceIconFactory logiDeviceIconFactory, UserSettingsWrapper userSettings, LocalizationService loc) {
    public LogiDeviceViewModel CreateViewModel(Action<LogiDeviceViewModel>? config = null) {
        LogiDeviceViewModel output = new(logiDeviceIconFactory, userSettings, loc);
        config?.Invoke(output);
        return output;
    }
}

public partial class LogiDeviceViewModel : LogiDevice, IDisposable {
    private readonly LogiDeviceIconFactory _logiDeviceIconFactory;
    private readonly UserSettingsWrapper _userSettings;
    private readonly LocalizationService _loc;
    private readonly PropertyChangedEventHandler _localizationChangedHandler;
    private bool _disposed;
    [ObservableProperty] private bool _isChecked = false;
    [ObservableProperty] private bool _isOnline = true;
    public DateTimeOffset LastSeenUtc { get; private set; } = DateTimeOffset.MinValue;
    private LogiDeviceIcon? taskbarIcon;
    internal LogiDeviceIcon? TaskbarIconForTesting => taskbarIcon;
    public string DeviceGlyph => DeviceType switch {
        DeviceType.Mouse => "\uE962", DeviceType.Keyboard => "\uE765", DeviceType.Headset => "\uE95B", _ => "\uE772"
    };
    public bool ShowBatteryMetadata => IsOnline && BatteryPercentage >= 0;
    public string BatteryText => !IsOnline ? _loc["Offline"] : ShowBatteryMetadata ? $"{BatteryPercentage:0}%" : "—";
    public bool IsLow => ShowBatteryMetadata && BatteryPercentage <= _userSettings.GetThreshold(DeviceId);
    public bool IsCritical => ShowBatteryMetadata && BatteryPercentage <= 5;
    public string HoverCharge => ShowBatteryMetadata ? $"{BatteryPercentage:0.##}%" : _loc["BatteryUnknown"];
    public string BaseDisplayName => _userSettings.GetDisplayName(DeviceId, DeviceName);
    public string DisplayName => IsOnline ? BaseDisplayName : $"{BaseDisplayName} ({_loc["Offline"]})";
    public string OriginalNameDisplay => _userSettings.GetOriginalName(DeviceId, DeviceName);
    public bool HasAlias => !string.IsNullOrWhiteSpace(_userSettings.GetAlias(DeviceId, DeviceName));
    public bool ShowOriginalName => HasAlias && !string.Equals(BaseDisplayName, OriginalNameDisplay, StringComparison.Ordinal);
    public string DisplayToolTipString => FormatToolTipDetail(BaseDisplayName, HoverCharge);
    public string NativeToolTipString => NativeTrayToolTipText.Limit(FormatToolTipDetail(DisplayName,
        BatteryPercentage >= 0 ? BuildNativeToolTipDetail() : _loc["BatteryUnknown"]));
    internal static string FormatToolTipDetail(string displayName, string detail) =>
        $"{displayName}{GetToolTipSeparator(displayName)}{detail}";
    public LogiDeviceViewModel(LogiDeviceIconFactory logiDeviceIconFactory, UserSettingsWrapper userSettings, LocalizationService loc) {
        (_logiDeviceIconFactory, _userSettings, _loc) = (logiDeviceIconFactory, userSettings, loc);
        _localizationChangedHandler = (_, _) => RefreshDisplayProperties();
        _userSettings.DeviceSettingsChanged += OnDeviceSettingsChanged;
        _loc.PropertyChanged += _localizationChangedHandler;
    }
    private string BatteryVoltageText() => BatteryVoltage > 0 ? $", {BatteryVoltage:0.00} V" : string.Empty;
    private string BuildNativeToolTipDetail() {
#if DEBUG
        return $"{BatteryPercentage:f2}%{BatteryVoltageText()} - {LastUpdate}";
#else
        return $"{BatteryPercentage:f2}%{BatteryVoltageText()}";
#endif
    }
    private void NotifyToolTipProperties() {
        OnPropertyChanged(nameof(HoverCharge));
        OnPropertyChanged(nameof(DisplayToolTipString));
        OnPropertyChanged(nameof(NativeToolTipString));
    }
    private static string GetToolTipSeparator(string displayName) {
        var text = displayName.AsSpan().TrimEnd();
        if (text.IsEmpty) return ", ";
        int code = text[^1];
        // CJK punctuation, kana, bopomofo, ideographs, Hangul and full-width forms.
        bool wide = code is >= 0x3000 and <= 0x312F or >= 0x31F0 and <= 0x31FF or >= 0x3400 and <= 0x4DBF
            or >= 0x4E00 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF;
        return wide || (code >= 0x2E80 && CharUnicodeInfo.GetUnicodeCategory(text[^1]) == UnicodeCategory.OtherLetter) ? "，" : ", ";
    }

    private void OnDeviceSettingsChanged(string deviceId) {
        if (string.IsNullOrEmpty(deviceId) || deviceId == DeviceId) RefreshDisplayProperties();
    }

    partial void OnIsCheckedChanged(bool oldValue, bool newValue) => UpdateTaskbarIconState();
    partial void OnIsOnlineChanged(bool oldValue, bool newValue) {
        UpdateTaskbarIconState();
        RefreshDisplayProperties();
    }
    private void UpdateTaskbarIconState() {
        if (IsChecked && IsOnline) taskbarIcon ??= _logiDeviceIconFactory.CreateDeviceIcon(this);
        else {
            taskbarIcon?.Dispose();
            taskbarIcon = null;
        }
    }
    private void RefreshDisplayProperties() {
        OnPropertyChanged(nameof(DeviceGlyph));
        RefreshBatteryProperties();
        OnPropertyChanged(nameof(BaseDisplayName));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(OriginalNameDisplay));
        OnPropertyChanged(nameof(HasAlias));
        OnPropertyChanged(nameof(ShowOriginalName));
        NotifyToolTipProperties();
    }
    private void RefreshBatteryProperties() {
        OnPropertyChanged(nameof(BatteryText));
        OnPropertyChanged(nameof(ShowBatteryMetadata));
        OnPropertyChanged(nameof(IsLow));
        OnPropertyChanged(nameof(IsCritical));
    }

    public void MarkPresence() {
        LastSeenUtc = DateTimeOffset.UtcNow;
        IsOnline = true;
        OnPropertyChanged(nameof(LastSeenUtc));
    }
    public void MarkOffline() => IsOnline = false;
    public void UpdateState(InitMessage initMessage) {
        if (string.IsNullOrEmpty(DeviceId) || DeviceId == NOT_FOUND) DeviceId = initMessage.deviceId;
        DeviceName = initMessage.deviceName;
        HasBattery = initMessage.hasBattery;
        DeviceType = initMessage.deviceType;
        _userSettings.GetDeviceSettings(DeviceId, DeviceName, DeviceType);
        RefreshDisplayProperties();
    }

    public void UpdateState(UpdateMessage updateMessage) {
        double percentage = updateMessage.batteryPercentage is >= 0 and <= 100 ? updateMessage.batteryPercentage : -1;
        if (BatteryPercentage != percentage) {
            BatteryPercentage = percentage;
            RefreshBatteryProperties();
        }
        PowerSupplyStatus = updateMessage.powerSupplyStatus;
        BatteryVoltage = updateMessage.batteryMVolt / 1000.0;
        BatteryMileage = updateMessage.Mileage;
        LastUpdate = updateMessage.updateTime;
        NotifyToolTipProperties();
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _userSettings.DeviceSettingsChanged -= OnDeviceSettingsChanged;
        _loc.PropertyChanged -= _localizationChangedHandler;
        taskbarIcon?.Dispose();
        taskbarIcon = null;
    }
}
