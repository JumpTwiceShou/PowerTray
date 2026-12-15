namespace LGSTrayUI;
public sealed class AlertManager : IDisposable {
    private readonly UserSettingsWrapper _settings;
    private readonly AlertStateService _alertState;
    private readonly NotificationService _notifications;
    private readonly SystemStateService _systemState;
    private readonly HashSet<string> _notified = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private ObservableCollection<LogiDeviceViewModel>? _devices;
    private bool _disposed;
    public AlertManager(UserSettingsWrapper settings, AlertStateService alertState, NotificationService notifications,
        SystemStateService systemState) {
        (_settings, _alertState, _notifications) = (settings, alertState, notifications);
        _systemState = systemState;
        _settings.DeviceSettingsChanged += OnSettingsChanged;
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    public void SetDevices(ObservableCollection<LogiDeviceViewModel> devices) {
        if (_devices != null) _devices.CollectionChanged -= OnDevicesCollectionChanged;
        _devices = devices;
        foreach (LogiDeviceViewModel device in devices) Evaluate(device);
        devices.CollectionChanged += OnDevicesCollectionChanged;
    }
    public void EvaluateAll() {
        if (_devices == null) return;
        foreach (LogiDeviceViewModel device in _devices.ToArray()) Evaluate(device);
    }
    public void Evaluate(LogiDeviceViewModel device) {
        string id = device.DeviceId;
        if (_disposed || !CanAlert(id)) return;
        if (device.IsOnline) _settings.GetDeviceSettings(id, device.DeviceName);
        if (!device.IsOnline || !device.HasBattery || !(device.BatteryPercentage >= 0 && device.BatteryPercentage <= _settings.GetThreshold(id))
            || device.PowerSupplyStatus is PowerSupplyStatus.POWER_SUPPLY_STATUS_CHARGING or PowerSupplyStatus.POWER_SUPPLY_STATUS_FULL
            || _settings.IsDevicePaused(id, DateTimeOffset.Now)) {
            RemoveDeviceState(id);
            return;
        }
        _alertState.SetBlinking(id, _settings.GetTrayBlinkEnabled(id));
        if (!_settings.GetWindowsNotificationEnabled(id) || _notified.Contains(id)) return;
        bool suppressNotification = IsQuietHoursActive() ||
                                    (_settings.SuppressNotificationsWhenFullscreen && _systemState.IsForegroundFullscreen());
        if (suppressNotification) return;
        _notified.Add(id);
        try { _notifications.ShowLowBattery(device); }
        catch {
            _notified.Remove(id);
            throw;
        }
    }
    private static bool CanAlert(string id) => !string.IsNullOrWhiteSpace(id) && id != LogiDevice.NOT_FOUND;
    public void RemoveDeviceState(string deviceId) {
        _notified.Remove(deviceId);
        _alertState.Remove(deviceId);
    }
    public void MigrateDeviceState(string oldDeviceId, string newDeviceId) {
        if (string.Equals(oldDeviceId, newDeviceId, StringComparison.Ordinal)) return;
        if (_notified.Remove(oldDeviceId)) _notified.Add(newDeviceId);
        _alertState.Migrate(oldDeviceId, newDeviceId);
    }
    public void TestBlink(LogiDeviceViewModel device) => TestBlinkAll([device]);
    public void TestBlinkAll(IEnumerable<LogiDeviceViewModel> devices) {
        var targets = devices.Where(d => d.IsOnline && CanAlert(d.DeviceId)).ToArray();
        if (targets.Length == 0) return;
        foreach (var device in targets) _alertState.SetBlinking(device.DeviceId, true);
        DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => {
            timer.Stop();
            foreach (LogiDeviceViewModel device in targets) {
                if (_devices == null || _devices.Contains(device)) Evaluate(device);
            }
        };
        timer.Start();
    }
    public void StopBlinking() => _alertState.ClearAll();
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _settings.DeviceSettingsChanged -= OnSettingsChanged;
        if (_devices != null) {
            _devices.CollectionChanged -= OnDevicesCollectionChanged;
            _devices = null;
        }
        _notified.Clear();
        _alertState.ClearAll();
    }
    private void OnSettingsChanged(string id) => EvaluateAll();
    private void OnTimerTick(object? sender, EventArgs e) => EvaluateAll();
    private void OnDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
        if (e.OldItems != null) {
            foreach (LogiDeviceViewModel device in e.OldItems.OfType<LogiDeviceViewModel>())
                RemoveDeviceState(device.DeviceId);
        }
        EvaluateAll();
    }
    private bool IsQuietHoursActive() {
        if (!_settings.QuietHoursEnabled || !TimeSpan.TryParse(_settings.QuietHoursStart, out TimeSpan start) ||
            !TimeSpan.TryParse(_settings.QuietHoursEnd, out TimeSpan end)) return false;
        TimeSpan now = DateTime.Now.TimeOfDay;
        return start <= end ? now >= start && now < end : now >= start || now < end;
    }
}
