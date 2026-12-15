using System.Diagnostics.CodeAnalysis;
namespace LGSTrayUI;
public sealed class LogiDeviceCollection : ILogiDeviceCollection, IDisposable {
    private readonly UserSettingsWrapper _userSettings;
    private readonly LogiDeviceViewModelFactory _logiDeviceViewModelFactory;
    private readonly AppSettings _appSettings;
    private readonly AlertManager _alertManager;
    private readonly IDisposable _subscription;
    private IReadOnlyList<LogiDevice> _deviceSnapshot = Array.Empty<LogiDevice>();
    private volatile bool _disposed;
    private LogiDeviceViewModel? _updatingDevice;
    public ObservableCollection<LogiDeviceViewModel> Devices { get; } = [];
    public LogiDeviceCollection(UserSettingsWrapper userSettings,
        LogiDeviceViewModelFactory logiDeviceViewModelFactory, ISubscriber<IPCMessage> subscriber,
        IOptions<AppSettings> appSettings, AlertManager alertManager) {
        (_userSettings, _logiDeviceViewModelFactory) = (userSettings, logiDeviceViewModelFactory);
        (_appSettings, _alertManager) = (appSettings.Value, alertManager);
        _subscription = subscriber.Subscribe(QueueMessage);
        LoadPreviouslySelectedDevices();
        RefreshSnapshot();
    }
    public IReadOnlyList<LogiDevice> GetDevices() => Volatile.Read(ref _deviceSnapshot);
    public bool TryGetDevice(string deviceId, [NotNullWhen(true)] out LogiDevice? device) {
        device = GetDevices().FirstOrDefault(item => item.DeviceId == deviceId);
        return device != null;
    }
    public void RemoveHistoricalDevice(string deviceId) {
        Application.Current.Dispatcher.VerifyAccess();
        LogiDeviceViewModel? device = Devices.FirstOrDefault(item => item.DeviceId == deviceId && !item.IsOnline);
        if (device == null) return;
        _alertManager.RemoveDeviceState(device.DeviceId);
        device.PropertyChanged -= OnDevicePropertyChanged;
        Devices.Remove(device);
        device.Dispose();
        RefreshSnapshot();
    }
    public void OnInitMessage(InitMessage initMessage) => QueueMessage(initMessage);
    public void OnUpdateMessage(UpdateMessage updateMessage) => QueueMessage(updateMessage);
    public void OnOfflineMessage(DeviceOfflineMessage offlineMessage) => QueueMessage(offlineMessage);
    private void QueueMessage(IPCMessage message) {
        if (message is InitMessage or UpdateMessage or DeviceOfflineMessage)
            _ = Application.Current.Dispatcher.BeginInvoke(() => ApplyMessage(message));
    }
    private void ApplyMessage(IPCMessage message) {
        if (_disposed || string.IsNullOrWhiteSpace(message.deviceId)) return;
        var device = Devices.FirstOrDefault(item => item.DeviceId == message.deviceId);
        if (device == null && message is not InitMessage) return;
        // Publish one complete device state to HTTP after applying all fields.
        _updatingDevice = device;
        try {
            if (message is InitMessage init) {
                var target = device ?? _logiDeviceViewModelFactory.CreateViewModel();
                target.UpdateState(init);
                target.MarkPresence();
                if (device == null) AddDevice(target);
            } else if (device != null) {
                if (message is UpdateMessage update) {
                    device.UpdateState(update);
                    device.MarkPresence();
                } else device.MarkOffline();
                _alertManager.Evaluate(device);
            }
        } finally { _updatingDevice = null; }
        RefreshSnapshot();
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _subscription.Dispose();
        void DisposeDevices() {
            foreach (LogiDeviceViewModel device in Devices.ToArray()) {
                device.PropertyChanged -= OnDevicePropertyChanged;
                device.Dispose();
            }
            Devices.Clear();
            Volatile.Write(ref _deviceSnapshot, Array.Empty<LogiDevice>());
        }
        if (Application.Current.Dispatcher.CheckAccess()) DisposeDevices();
        else Application.Current.Dispatcher.Invoke(DisposeDevices);
    }

    private void LoadPreviouslySelectedDevices() {
        foreach (string? deviceId in _userSettings.SelectedDevices) {
            if (string.IsNullOrWhiteSpace(deviceId)) continue;
            if (_appSettings.Native.Enabled && !_appSettings.GHub.Enabled &&
                deviceId.StartsWith("dev", StringComparison.OrdinalIgnoreCase)) continue;
            LogiDeviceViewModel device = _logiDeviceViewModelFactory.CreateViewModel(viewModel => {
                viewModel.DeviceId = deviceId;
                viewModel.DeviceName = _userSettings.GetOriginalName(deviceId, string.Empty);
                viewModel.DeviceType = _userSettings.GetDeviceType(deviceId, viewModel.DeviceName);
                viewModel.IsOnline = false;
                viewModel.IsChecked = true;
            });
            AddDevice(device);
        }
    }

    private void AddDevice(LogiDeviceViewModel device) {
        device.PropertyChanged += OnDevicePropertyChanged;
        Devices.Add(device);
    }
    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (_disposed || ReferenceEquals(sender, _updatingDevice)) return;
        if (e.PropertyName is not (null or "" or nameof(LogiDeviceViewModel.IsOnline)
            or nameof(LogiDevice.DeviceId) or nameof(LogiDevice.DeviceName) or nameof(LogiDevice.DeviceType)
            or nameof(LogiDevice.HasBattery) or nameof(LogiDevice.BatteryPercentage) or nameof(LogiDevice.BatteryVoltage)
            or nameof(LogiDevice.BatteryMileage) or nameof(LogiDevice.PowerSupplyStatus) or nameof(LogiDevice.LastUpdate))) return;
        if (Application.Current.Dispatcher.CheckAccess()) RefreshSnapshot();
        else _ = Application.Current.Dispatcher.BeginInvoke(RefreshSnapshot);
    }

    private void RefreshSnapshot() {
        Application.Current.Dispatcher.VerifyAccess();
        IReadOnlyList<LogiDevice> snapshot = Devices.Where(device => device.IsOnline).Select(device => new LogiDevice {
                DeviceId = device.DeviceId, DeviceName = device.DeviceName, DeviceType = device.DeviceType,
                HasBattery = device.HasBattery, BatteryPercentage = device.BatteryPercentage,
                BatteryVoltage = device.BatteryVoltage, BatteryMileage = device.BatteryMileage,
                PowerSupplyStatus = device.PowerSupplyStatus, LastUpdate = device.LastUpdate,
            }).ToArray();
        Volatile.Write(ref _deviceSnapshot, snapshot);
    }
}
