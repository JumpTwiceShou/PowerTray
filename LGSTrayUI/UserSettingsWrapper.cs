namespace LGSTrayUI;
public partial class UserSettingsWrapper : ObservableObject {
    private static readonly JsonSerializerOptions JsonOptions = new() {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
    };
    private readonly PowerTrayUserSettings _settings;
    private readonly HashSet<string> _pausedUntilNextLaunch = [];
    private readonly SettingsSaveCoordinator _settingsSaveCoordinator = new();
    public UserSettingsWrapper() {
        _settings = Load(out string? primaryJson);
        EffectiveTrayToolTipMode = TrayToolTipModePolicy.Parse(_settings.TrayToolTipMode);
        _settings.AutoStart = ReadAutoStart();
        if (primaryJson != JsonSerializer.Serialize(_settings, JsonOptions)) Save();
    }
    public IEnumerable<string> SelectedDevices => _settings.SelectedDevices;
    private AlertDefaults Defaults => _settings.GlobalAlerts;
    public PowerTrayUserSettings Snapshot => _settings;
    public string Language {
        get => NormalizeLanguage(_settings.Language);
        set => SetGlobal(_settings.Language, NormalizeLanguage(value), v => _settings.Language = v);
    }
    public string ThemeMode {
        get => NormalizeThemeMode(_settings.ThemeMode);
        set => SetGlobal(_settings.ThemeMode, NormalizeThemeMode(value), v => _settings.ThemeMode = v);
    }
    public string UiScaleMode {
        get => NormalizeUiScaleMode(_settings.UiScaleMode);
        set => SetGlobal(_settings.UiScaleMode, NormalizeUiScaleMode(value), v => _settings.UiScaleMode = v);
    }
    public TrayToolTipMode EffectiveTrayToolTipMode { get; }
    public TrayToolTipMode SavedTrayToolTipMode {
        get => TrayToolTipModePolicy.Parse(_settings.TrayToolTipMode);
        set {
            string serialized = TrayToolTipModePolicy.Serialize(value);
            if (_settings.TrayToolTipMode == serialized) return;
            _settings.TrayToolTipMode = serialized;
            Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTrayToolTipModeRestartPending));
            OnPropertyChanged(nameof(Snapshot));
        }
    }
    public bool IsTrayToolTipModeRestartPending => SavedTrayToolTipMode != EffectiveTrayToolTipMode;
    public bool NumericDisplay {
        get => _settings.NumericDisplay;
        set => SetGlobal(_settings.NumericDisplay, value, v => _settings.NumericDisplay = v, affectsDevices: true);
    }
    public bool AutoStart {
        get => ReadAutoStart();
        set {
            WriteAutoStart(value);
            _settings.AutoStart = value;
            Save();
            OnPropertyChanged();
        }
    }
    public bool AutoCheckUpdates {
        get => _settings.AutoCheckUpdates;
        set => SetGlobal(_settings.AutoCheckUpdates, value, v => _settings.AutoCheckUpdates = v);
    }
    public int DefaultThresholdPercent {
        get => Defaults.ThresholdPercent;
        set => SetGlobal(Defaults.ThresholdPercent, ClampPercent(value), v => Defaults.ThresholdPercent = v, affectsDevices: true);
    }
    public bool DefaultWindowsNotification {
        get => Defaults.WindowsNotification;
        set => SetGlobal(Defaults.WindowsNotification, value, v => Defaults.WindowsNotification = v, affectsDevices: true);
    }
    public bool DefaultTrayBlink {
        get => Defaults.TrayBlink;
        set => SetGlobal(Defaults.TrayBlink, value, v => Defaults.TrayBlink = v, affectsDevices: true);
    }
    public bool QuietHoursEnabled {
        get => Defaults.QuietHoursEnabled;
        set => SetGlobal(Defaults.QuietHoursEnabled, value, v => Defaults.QuietHoursEnabled = v);
    }
    public string QuietHoursStart {
        get => Defaults.QuietHoursStart;
        set => SetGlobal(Defaults.QuietHoursStart, NormalizeTime(value, "23:00"), v => Defaults.QuietHoursStart = v);
    }
    public string QuietHoursEnd {
        get => Defaults.QuietHoursEnd;
        set => SetGlobal(Defaults.QuietHoursEnd, NormalizeTime(value, "08:00"), v => Defaults.QuietHoursEnd = v);
    }
    public bool SuppressNotificationsWhenFullscreen {
        get => Defaults.SuppressNotificationsWhenFullscreen;
        set => SetGlobal(Defaults.SuppressNotificationsWhenFullscreen, value, v => Defaults.SuppressNotificationsWhenFullscreen = v);
    }
    private void SetGlobal<T>(T current, T value, Action<T> assign, bool affectsDevices = false,
        [CallerMemberName] string? propertyName = null) {
        if (EqualityComparer<T>.Default.Equals(current, value) && !_settingsSaveCoordinator.HasPendingSave) return;
        assign(value);
        Save();
        OnPropertyChanged(propertyName);
        if (affectsDevices) OnDeviceSettingsChanged();
    }

    public event Action<string>? DeviceSettingsChanged;
    public void AddDevice(string deviceId) {
        if (_settings.SelectedDevices.Contains(deviceId)) return;
        _settings.SelectedDevices.Add(deviceId);
        Save();
        OnPropertyChanged(nameof(SelectedDevices));
    }
    public void RemoveDevice(string deviceId) {
        _settings.SelectedDevices.Remove(deviceId);
        Save();
        OnPropertyChanged(nameof(SelectedDevices));
    }
    public void RemoveDeviceHistory(string deviceId) {
        bool changed = _pausedUntilNextLaunch.Remove(deviceId);
        changed |= _settings.SelectedDevices.Remove(deviceId);
        changed |= _settings.Devices.Remove(deviceId);
        if (!changed) return;
        Save();
        OnPropertyChanged(nameof(SelectedDevices));
        OnDeviceSettingsChanged(deviceId);
    }

    public DeviceAlertSettings GetDeviceSettings(string deviceId, string deviceName = "", DeviceType? deviceType = null) {
        if (!_settings.Devices.TryGetValue(deviceId, out var entry)) _settings.Devices[deviceId] = entry = new();
        if (UpdateMetadata(entry, deviceName, deviceType)) Save();
        return entry;
    }
    private static bool UpdateMetadata(DeviceAlertSettings entry, string name, DeviceType? type) {
        if (!IsPersistableDeviceName(name)) name = entry.LastDeviceName;
        type ??= entry.LastDeviceType;
        if (entry.LastDeviceName == name && entry.LastDeviceType == type) return false;
        entry.LastDeviceName = name;
        entry.LastDeviceType = type;
        return true;
    }

    public DeviceType GetDeviceType(string deviceId, string deviceName = "") {
        var entry = GetDeviceSettings(deviceId, deviceName);
        if (entry.LastDeviceType is { } known) return known;
        entry.LastDeviceType = InferDeviceType(entry.LastDeviceName) ?? InferDeviceType(deviceName);
        if (entry.LastDeviceType.HasValue) SaveDevice(deviceId);
        return entry.LastDeviceType.GetValueOrDefault();
    }
    public string GetDisplayName(string deviceId, string deviceName) {
        string alias = GetDeviceSettings(deviceId, deviceName).Alias;
        return string.IsNullOrWhiteSpace(alias) ? GetOriginalName(deviceId, deviceName) : alias.Trim();
    }
    public string GetOriginalName(string deviceId, string deviceName) {
        DeviceAlertSettings deviceSettings = GetDeviceSettings(deviceId, deviceName);
        if (IsPersistableDeviceName(deviceName)) return deviceName;
        if (IsPersistableDeviceName(deviceSettings.LastDeviceName)) return deviceSettings.LastDeviceName;
        return string.IsNullOrWhiteSpace(deviceId) ? "Unknown Logitech device" : deviceId;
    }
    public string GetAlias(string deviceId, string deviceName = "") => GetDeviceSettings(deviceId, deviceName).Alias;
    public int GetThreshold(string deviceId) => GetDeviceSettings(deviceId).ThresholdPercent ?? Defaults.ThresholdPercent;
    public bool HasDeviceThreshold(string deviceId) => GetDeviceSettings(deviceId).ThresholdPercent.HasValue;
    public bool GetWindowsNotificationEnabled(string deviceId) =>
        GetDeviceSettings(deviceId).WindowsNotification ?? Defaults.WindowsNotification;
    public bool GetTrayBlinkEnabled(string deviceId) => GetDeviceSettings(deviceId).TrayBlink ?? Defaults.TrayBlink;
    public bool GetDeviceNumericDisplay(string deviceId) => IsPersistableDeviceId(deviceId)
            ? GetDeviceSettings(deviceId).NumericDisplay ?? _settings.NumericDisplay : _settings.NumericDisplay;
    public bool HasDeviceNumericDisplayOverride(string deviceId) =>
        IsPersistableDeviceId(deviceId) && GetDeviceSettings(deviceId).NumericDisplay.HasValue;
    public DateTimeOffset? GetPauseUntil(string deviceId) => GetDeviceSettings(deviceId).PauseUntil;
    public bool IsPausedUntilNextLaunch(string deviceId) => _pausedUntilNextLaunch.Contains(deviceId);
    public bool IsDevicePaused(string deviceId, DateTimeOffset now) =>
        IsPausedUntilNextLaunch(deviceId) || (GetPauseUntil(deviceId) is { } pauseUntil && pauseUntil > now);
    private void EditDevice(string id, Action<DeviceAlertSettings> edit) {
        edit(GetDeviceSettings(id));
        SaveDevice(id);
    }
    public void SetDeviceAlias(string deviceId, string alias) => EditDevice(deviceId, x => x.Alias = NormalizeAlias(alias));
    public void SetDeviceThreshold(string deviceId, int? threshold) =>
        EditDevice(deviceId, x => x.ThresholdPercent = threshold is int n ? ClampPercent(n) : null);
    public void SetDeviceWindowsNotification(string deviceId, bool? enabled) =>
        EditDevice(deviceId, x => x.WindowsNotification = enabled);
    public void SetDeviceTrayBlink(string deviceId, bool? enabled) => EditDevice(deviceId, x => x.TrayBlink = enabled);
    public void SetDeviceNotificationOverrides(string deviceId, bool? notification, bool? blink) {
        var settings = GetDeviceSettings(deviceId);
        settings.WindowsNotification = notification;
        settings.TrayBlink = blink;
        SaveDevice(deviceId);
    }
    public void SetDeviceNumericDisplayOverride(string deviceId, bool? enabled) {
        if (IsPersistableDeviceId(deviceId)) EditDevice(deviceId, x => x.NumericDisplay = enabled);
    }
    public void SetDevicePauseUntil(string deviceId, DateTimeOffset? pauseUntil) {
        _pausedUntilNextLaunch.Remove(deviceId);
        GetDeviceSettings(deviceId).PauseUntil = pauseUntil;
        SaveDevice(deviceId);
    }
    public void SetDevicePauseUntilNextLaunch(string deviceId) {
        GetDeviceSettings(deviceId).PauseUntil = null;
        _pausedUntilNextLaunch.Add(deviceId);
        SaveDevice(deviceId);
    }
    public bool MigrateDeviceId(string oldDeviceId, string newDeviceId, string deviceName, DeviceType? deviceType = null) {
        if (string.IsNullOrWhiteSpace(oldDeviceId) || string.IsNullOrWhiteSpace(newDeviceId) || oldDeviceId == newDeviceId)
            return false;
        bool changed = _settings.SelectedDevices.Remove(oldDeviceId);
        if (changed && !_settings.SelectedDevices.Contains(newDeviceId)) _settings.SelectedDevices.Add(newDeviceId);
        if (_settings.Devices.Remove(oldDeviceId, out var oldSettings)) {
            if (_settings.Devices.TryGetValue(newDeviceId, out var target)) MergeDeviceSettings(target, oldSettings);
            else _settings.Devices[newDeviceId] = oldSettings;
            changed = true;
        }
        if (deviceType.HasValue || IsPersistableDeviceName(deviceName))
            changed |= UpdateMetadata(GetDeviceSettings(newDeviceId), deviceName, deviceType);
        if (_pausedUntilNextLaunch.Remove(oldDeviceId)) {
            _pausedUntilNextLaunch.Add(newDeviceId);
            changed = true;
        }
        if (!changed) return false;
        Save();
        OnPropertyChanged(nameof(SelectedDevices));
        OnDeviceSettingsChanged(oldDeviceId);
        OnDeviceSettingsChanged(newDeviceId);
        return true;
    }

    public void RestoreDeviceDefaults(string deviceId) {
        if (!_settings.Devices.TryGetValue(deviceId, out var stored)) return;
        _pausedUntilNextLaunch.Remove(deviceId);
        _settings.Devices[deviceId] = new() {
            Alias = stored.Alias, LastDeviceName = stored.LastDeviceName, LastDeviceType = stored.LastDeviceType
        };
        SaveDevice(deviceId);
    }
    public string ExportSettingsSummary() => JsonSerializer.Serialize(_settings, JsonOptions);
    private void SaveDevice(string deviceId) {
        Save();
        OnDeviceSettingsChanged(deviceId);
    }
    private static void MergeDeviceSettings(DeviceAlertSettings target, DeviceAlertSettings source) {
        if (string.IsNullOrWhiteSpace(target.Alias) && !string.IsNullOrWhiteSpace(source.Alias)) target.Alias = source.Alias;
        if (string.IsNullOrWhiteSpace(target.LastDeviceName) && !string.IsNullOrWhiteSpace(source.LastDeviceName))
            target.LastDeviceName = source.LastDeviceName;
        target.LastDeviceType ??= source.LastDeviceType;
        target.ThresholdPercent ??= source.ThresholdPercent;
        target.WindowsNotification ??= source.WindowsNotification;
        target.TrayBlink ??= source.TrayBlink;
        target.NumericDisplay ??= source.NumericDisplay;
        target.PauseUntil ??= source.PauseUntil;
    }

    private void OnDeviceSettingsChanged(string deviceId = "") {
        DeviceSettingsChanged?.Invoke(deviceId);
        OnPropertyChanged(nameof(Snapshot));
    }
    private static PowerTrayUserSettings Load(out string? primaryJson) {
        primaryJson = null;
        string path = PowerTrayConstants.SettingsPath;
        foreach (string candidate in new[] { path, path + ".bak" }) {
            try {
                string json = File.ReadAllText(candidate);
                var settings = JsonSerializer.Deserialize<PowerTrayUserSettings>(json, JsonOptions)
                    ?? throw new JsonException("Expected a settings object.");
                if (candidate == path) primaryJson = json;
                return NormalizeSettings(settings);
            } catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (JsonException) { if (candidate == path) File.Move(path, path + ".broken", overwrite: true); }
        }
        return MigrateLegacySettings();
    }
    internal static PowerTrayUserSettings NormalizeSettingsForTesting(PowerTrayUserSettings settings) =>
        NormalizeSettings(settings);
    private static PowerTrayUserSettings NormalizeSettings(PowerTrayUserSettings settings) {
        settings.SchemaVersion = Math.Max(settings.SchemaVersion, 2);
        settings.Language = NormalizeLanguage(settings.Language);
        settings.ThemeMode = NormalizeThemeMode(settings.ThemeMode);
        settings.UiScaleMode = NormalizeUiScaleMode(settings.UiScaleMode);
        settings.TrayToolTipMode = TrayToolTipModePolicy.Serialize(TrayToolTipModePolicy.Parse(settings.TrayToolTipMode));
        settings.SelectedDevices ??= [];
        settings.SelectedDevices = settings.SelectedDevices.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        settings.GlobalAlerts ??= new();
        settings.GlobalAlerts.ThresholdPercent = ClampPercent(settings.GlobalAlerts.ThresholdPercent);
        settings.GlobalAlerts.QuietHoursStart = NormalizeTime(settings.GlobalAlerts.QuietHoursStart, "23:00");
        settings.GlobalAlerts.QuietHoursEnd = NormalizeTime(settings.GlobalAlerts.QuietHoursEnd, "08:00");
        settings.Devices ??= [];
        foreach (var (deviceId, stored) in settings.Devices) {
            DeviceAlertSettings deviceSettings = stored ?? (settings.Devices[deviceId] = new());
            deviceSettings.Alias = NormalizeAlias(deviceSettings.Alias);
            deviceSettings.LastDeviceName ??= string.Empty;
            deviceSettings.LastDeviceType ??= InferDeviceType(deviceSettings.LastDeviceName);
            if (deviceSettings.ThresholdPercent.HasValue)
                deviceSettings.ThresholdPercent = ClampPercent(deviceSettings.ThresholdPercent.Value);
        }
        return settings;
    }

    private static PowerTrayUserSettings MigrateLegacySettings() {
        PowerTrayUserSettings settings = new();
        try {
            settings.NumericDisplay = Properties.Settings.Default.NumericDisplay;
            settings.SelectedDevices = Properties.Settings.Default.SelectedDevices?.OfType<string>()
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList() ?? [];
        } catch {
            // Legacy settings are optional; ignore corrupted values.
        }
        return settings;
    }
    private void Save() =>
        _settingsSaveCoordinator.Save(() => JsonSerializer.Serialize(_settings, JsonOptions),
            content => SettingsFileStore.WriteAtomic(PowerTrayConstants.SettingsPath, content));
    private static string NormalizeLanguage(string? language) => language?.ToLowerInvariant() switch {
        "zh-cn" => "zh-CN", "ja-jp" => "ja-JP", _ => "en-US"
    };
    private static string NormalizeThemeMode(string? mode) => mode?.ToLowerInvariant() switch {
        "light" => "light", "dark" => "dark", _ => "system"
    };
    private static string NormalizeUiScaleMode(string? mode) => mode?.ToLowerInvariant() switch {
        "small" => "small", "large" => "large", "maximum" => "maximum", _ => "standard"
    };
    private static bool IsPersistableDeviceId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && !id.Equals("NOT FOUND", StringComparison.OrdinalIgnoreCase);
    private static bool IsPersistableDeviceName(string? name) => IsPersistableDeviceId(name) &&
        !string.Equals(name, "Not Initialised", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(name, "Not Initialized", StringComparison.OrdinalIgnoreCase);
    private static DeviceType? InferDeviceType(string? name) {
        bool Has(string value) => name?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;
        if (Has("HEADSET")) return DeviceType.Headset;
        if (Has("MOUSE") || Has("SUPERSTRIKE")) return DeviceType.Mouse;
        return Has("KEYBOARD") ? DeviceType.Keyboard : null;
    }
    private static int ClampPercent(int value) => Math.Clamp(value, 1, 100);
    private static string NormalizeAlias(string? alias) => alias?.TrimStart() ?? string.Empty;
    private static string NormalizeTime(string value, string fallback) =>
        TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out TimeSpan parsed)
            && parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1) ? parsed.ToString(@"hh\:mm") : fallback;
    private static bool ReadAutoStart() {
        using RegistryKey? registryKey = Registry.CurrentUser.OpenSubKey(AutoStartRegKey);
        return registryKey?.GetValue(PowerTrayConstants.AutoStartRegValue) != null ||
               registryKey?.GetValue(PowerTrayConstants.LegacyAutoStartRegValue) != null;
    }
    private static void WriteAutoStart(bool enabled) {
        using RegistryKey? registryKey = enabled ? Registry.CurrentUser.CreateSubKey(AutoStartRegKey)
            : Registry.CurrentUser.OpenSubKey(AutoStartRegKey, writable: true);
        if (registryKey == null) return;
        registryKey.DeleteValue(PowerTrayConstants.LegacyAutoStartRegValue, false);
        if (enabled) {
            string exePath = Path.Combine(AppContext.BaseDirectory, PowerTrayConstants.MainExecutable);
            if (!File.Exists(exePath)) exePath = Environment.ProcessPath ?? exePath;
            registryKey.SetValue(PowerTrayConstants.AutoStartRegValue, $"\"{exePath}\"");
        } else registryKey.DeleteValue(PowerTrayConstants.AutoStartRegValue, false);
    }

    private const string AutoStartRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
}
