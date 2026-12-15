namespace LGSTrayUI;
public partial class NotifyIconViewModel : ObservableObject, IHostedService {
    private readonly MainTaskbarIconWrapper _mainTaskbarIconWrapper;
    private readonly SettingsWindowFactory _settingsWindowFactory;
    private readonly UpdateService _updateService;
    private readonly SemaphoreSlim _rediscoverSemaphore = new(1, 1);
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly TimeSpan _presencePeriod;
    private CancellationTokenSource? _presenceCts;
    private Task? _presenceTask, _updateTask, _manualRediscoverTask;
    public LogiDeviceViewModel? MenuDevice { get; private set; }
    public LocalizationService Loc { get; }
    [ObservableProperty] private ObservableCollection<LogiDeviceViewModel> _logiDevices;
    private readonly UserSettingsWrapper _userSettings;
    public bool NumericDisplay {
        get => _userSettings.NumericDisplay;
        set {
            _userSettings.NumericDisplay = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MenuNumericDisplay));
        }
    }
    public bool MenuNumericDisplay => MenuDevice is { } device ? _userSettings.GetDeviceNumericDisplay(device.DeviceId)
        : _userSettings.NumericDisplay;
    public string MenuNumericDisplayLabel => MenuDevice == null ? Loc["MenuNumericIconGlobal"]
        : Loc["MenuNumericIconDevice"];
    public static string AssemblyVersion => AppResources.Version is { } version ? "v" + version : "Missing";
    public bool AutoStart {
        get => _userSettings.AutoStart;
        set => _userSettings.AutoStart = value;
    }
    [ObservableProperty] private bool _rediscoverDevicesEnabled = true;
    private readonly IEnumerable<IDeviceManager> _deviceManagers;
    public NotifyIconViewModel(MainTaskbarIconWrapper mainTaskbarIconWrapper,
        ILogiDeviceCollection logiDeviceCollection, UserSettingsWrapper userSettings, IEnumerable<IDeviceManager> deviceManagers,
        LocalizationService loc, SettingsWindowFactory settingsWindowFactory, AlertManager alertManager,
        UpdateService updateService, IHostApplicationLifetime applicationLifetime, IOptions<AppSettings> appSettings) {
        _mainTaskbarIconWrapper = mainTaskbarIconWrapper;
        _logiDevices = ((LogiDeviceCollection)logiDeviceCollection).Devices;
        (_userSettings, _deviceManagers) = (userSettings, deviceManagers);
        Loc = loc;
        Loc.PropertyChanged += OnLanguageChanged;
        (_settingsWindowFactory, _updateService) = (settingsWindowFactory, updateService);
        _applicationLifetime = applicationLifetime;
        _presencePeriod = TimeSpan.FromSeconds(appSettings.Value.Native.PresencePeriod);
        alertManager.SetDevices(_logiDevices);
        _userSettings.PropertyChanged += UserSettingsPropertyChanged;
        _userSettings.DeviceSettingsChanged += UserSettingsDeviceSettingsChanged;
        ((ContextMenu)Application.Current.FindResource("SysTrayMenu")).DataContext = this;
    }
    [RelayCommand] private void ExitApplication() => _applicationLifetime.StopApplication();
    [RelayCommand] private void OpenSettings() => _settingsWindowFactory.Show();
    [RelayCommand] private async Task CheckForUpdatesAsync() => await _updateService.CheckForUpdatesAsync();
    [RelayCommand] private void ToggleNumericDisplay() {
        ToggleNumericDisplaySetting(_userSettings, MenuDevice?.DeviceId);
        OnPropertyChanged(nameof(NumericDisplay));
        OnPropertyChanged(nameof(MenuNumericDisplay));
    }
    internal static void ToggleNumericDisplaySetting(UserSettingsWrapper settings, string? deviceId) {
        if (deviceId != null) settings.SetDeviceNumericDisplayOverride(deviceId, !settings.GetDeviceNumericDisplay(deviceId));
        else settings.NumericDisplay = !settings.NumericDisplay;
    }
    [RelayCommand] private void ToggleAutoStart() => AutoStart = !AutoStart;
    [RelayCommand] private void DeviceClicked(object? sender) {
        LogiDeviceViewModel? logiDevice = sender switch {
            LogiDeviceViewModel device => device,
            MenuItem { DataContext: LogiDeviceViewModel device } => device,
            _ => null
        };
        if (logiDevice == null) return;
        bool selected = !logiDevice.IsChecked;
        if (selected) _userSettings.AddDevice(logiDevice.DeviceId);
        else _userSettings.RemoveDevice(logiDevice.DeviceId);
        logiDevice.IsChecked = selected;
    }
    [RelayCommand] private async Task RediscoverDevices() {
        CancellationToken cancellationToken = _presenceCts?.Token ?? CancellationToken.None;
        Task rediscoverTask = RunPresenceCheckAsync(cancellationToken);
        _manualRediscoverTask = rediscoverTask;
        try { await rediscoverTask; }
        finally { if (ReferenceEquals(_manualRediscoverTask, rediscoverTask)) _manualRediscoverTask = null; }
    }
    private async Task RunPresenceCheckAsync(CancellationToken cancellationToken) {
        if (!await _rediscoverSemaphore.WaitAsync(0, cancellationToken)) return;
        try {
            RediscoverDevicesEnabled = false;
            await Task.WhenAll(_deviceManagers.Select(manager => manager.RediscoverDevicesAsync(cancellationToken)));
        } catch (OperationCanceledException) { }
        catch (Exception ex) {
            Debug.WriteLine($"Manual device rediscover failed: {ex}");
        } finally {
            RediscoverDevicesEnabled = true;
            _rediscoverSemaphore.Release();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        _presenceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _presenceTask = Task.Run(() => PresenceLoopAsync(_presenceCts.Token), CancellationToken.None);
        _updateTask = Task.Run(() => AutoCheckForUpdatesAsync(_presenceCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }
    public void SetMenuDeviceContext(LogiDeviceViewModel? device) {
        MenuDevice = device;
        OnPropertyChanged(nameof(MenuDevice));
        OnPropertyChanged(nameof(AutoStart));
        OnPropertyChanged(nameof(MenuNumericDisplay));
        OnPropertyChanged(nameof(MenuNumericDisplayLabel));
    }
    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(MenuNumericDisplayLabel));
    private void UserSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(UserSettingsWrapper.NumericDisplay)) OnPropertyChanged(nameof(MenuNumericDisplay));
        if (e.PropertyName == nameof(UserSettingsWrapper.AutoStart)) OnPropertyChanged(nameof(AutoStart));
    }
    private void UserSettingsDeviceSettingsChanged(string deviceId) {
        if (MenuDevice == null || string.IsNullOrEmpty(deviceId) || deviceId == MenuDevice.DeviceId)
            OnPropertyChanged(nameof(MenuNumericDisplay));
    }
    public async Task StopAsync(CancellationToken cancellationToken) {
        _presenceCts?.Cancel();
        Task[] tasks = [
            _presenceTask ?? Task.CompletedTask, _updateTask ?? Task.CompletedTask, _manualRediscoverTask ?? Task.CompletedTask,
        ];
        try { await Task.WhenAll(tasks).WaitAsync(cancellationToken); } catch (OperationCanceledException) { }
        _presenceTask = null;
        _updateTask = null;
        _manualRediscoverTask = null;
        _presenceCts?.Dispose();
        _presenceCts = null;
        Loc.PropertyChanged -= OnLanguageChanged;
        _userSettings.PropertyChanged -= UserSettingsPropertyChanged;
        _userSettings.DeviceSettingsChanged -= UserSettingsDeviceSettingsChanged;
        _mainTaskbarIconWrapper.Dispose();
    }

    private async Task PresenceLoopAsync(CancellationToken cancellationToken) {
        while (!cancellationToken.IsCancellationRequested) {
            try {
                await Task.Delay(_presencePeriod, cancellationToken);
                foreach (IDeviceManager manager in _deviceManagers) {
                    try { await manager.CheckHealthAsync(cancellationToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException) {
                        Debug.WriteLine($"Device manager health check failed: {ex}");
                    }
                }
            } catch (OperationCanceledException) { }
        }
    }

    private async Task AutoCheckForUpdatesAsync(CancellationToken cancellationToken) {
        try {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            if (_userSettings.AutoCheckUpdates)
                await _updateService.CheckForUpdatesAsync(showAlreadyLatest: false, showFailures: false);
        } catch (OperationCanceledException) { }
        catch (Exception ex) {
            Debug.WriteLine($"Automatic update check failed: {ex}");
        }
    }
}
