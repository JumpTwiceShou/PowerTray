using System.IO.Compression;
using System.Text.Json.Nodes;
using LGSTrayCore.HttpServer;
namespace LGSTrayUI;
public sealed partial class SettingsViewModel : ObservableObject, IDataErrorInfo {
    private readonly UserSettingsWrapper _settings;
    private readonly LogiDeviceCollection _deviceCollection;
    private readonly NotificationService _notifications;
    private readonly AlertManager _alertManager;
    private readonly SystemStateService _systemState;
    private readonly UpdateService _updateService;
    private readonly ApplicationRestartService _applicationRestartService;
    private readonly NativeDiagnosticsClient _nativeDiagnosticsClient;
    private readonly NativeBackendStatus _nativeBackendStatus;
    private readonly HttpServerStatus _httpServerStatus;
    private readonly AppSettings _appSettings;
    private double _uiScaleValue;
    private int? _defaultThresholdDraft;
    private bool _lastGHubRunning, _lastPort9010Reachable;
    private string _quietStartDraft, _quietEndDraft;
    public LocalizationService Loc { get; }
    public ObservableCollection<DeviceSettingsItemViewModel> DeviceItems { get; } = [];
    public IReadOnlyList<LanguageOption> LanguageOptions { get; } = [
        new("en-US", "English"), new("zh-CN", "简体中文"), new("ja-JP", "日本語")
    ];
    public IReadOnlyList<TrayToolTipModeOption> TrayToolTipModeOptions => [
        new(TrayToolTipMode.Disabled, Loc["TrayToolTipModeDisabled"]),
        new(TrayToolTipMode.WindowsNative, Loc["TrayToolTipModeWindowsNative"]),
        new(TrayToolTipMode.PowerTrayCustom, Loc["TrayToolTipModePowerTrayCustom"]),
    ];
    public IReadOnlyList<UiScaleOption> UiScaleOptions { get; } = [
        new(0, "small", 0.94, "UiScaleSmall"), new(1, "standard", 1.00, "UiScaleStandard"),
        new(2, "large", 1.12, "UiScaleLarge"), new(3, "maximum", 1.25, "UiScaleMaximum"),
    ];
    [ObservableProperty] private string _gHubStatus = string.Empty;
    [ObservableProperty] private string _port9010Status = string.Empty;
    [ObservableProperty] private string _diagnosticSummary = string.Empty;
    public string CurrentVersion => AppResources.Version ?? "Missing";
    public SettingsViewModel(UserSettingsWrapper settings, ILogiDeviceCollection deviceCollection,
        LocalizationService loc, NotificationService notifications, AlertManager alertManager,
        SystemStateService systemState, UpdateService updateService,
        ApplicationRestartService applicationRestartService, NativeDiagnosticsClient nativeDiagnosticsClient,
        NativeBackendStatus nativeBackendStatus, HttpServerStatus httpServerStatus, IOptions<AppSettings> appSettings) {
        _settings = settings;
        _deviceCollection = (LogiDeviceCollection)deviceCollection;
        (_notifications, _alertManager, _systemState) = (notifications, alertManager, systemState);
        (_updateService, _applicationRestartService) = (updateService, applicationRestartService);
        (_nativeDiagnosticsClient, _nativeBackendStatus) = (nativeDiagnosticsClient, nativeBackendStatus);
        (_httpServerStatus, _appSettings) = (httpServerStatus, appSettings.Value);
        Loc = loc;
        _uiScaleValue = CurrentUiScaleOption.Index;
        _quietStartDraft = _settings.QuietHoursStart;
        _quietEndDraft = _settings.QuietHoursEnd;
        _deviceCollection.Devices.CollectionChanged += OnDevicesChanged;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        RefreshDeviceItems();
        ObserveTask(RefreshDiagnosticsAsync(), "initial diagnostics refresh");
    }
    public string Language { get => _settings.Language; set => _settings.Language = value; }
    public TrayToolTipMode SavedTrayToolTipMode => _settings.SavedTrayToolTipMode;
    public bool IsTrayToolTipModeRestartPending => _settings.IsTrayToolTipModeRestartPending;
    public void ApplyTrayToolTipModeFromUser(TrayToolTipMode mode, Window owner) {
        ArgumentNullException.ThrowIfNull(owner);
        TrayToolTipModeChangeDecision decision = TrayToolTipModeChangePolicy.Evaluate(_settings.EffectiveTrayToolTipMode,
            _settings.SavedTrayToolTipMode, mode);
        if (!decision.ShouldSave) return;
        _settings.SavedTrayToolTipMode = mode;
        if (!decision.ShouldPromptForRestart) return;
        string choice = ThemedMessageBox.ShowOptions(owner, Loc["TrayToolTipRestartBody"], Loc["TrayToolTipRestartTitle"], [
                new ThemedDialogOption(Loc["RestartNow"], "restart-now", IsDefault: true),
                new ThemedDialogOption(Loc["RestartLater"], "restart-later", IsCancel: true),
            ], Loc["TrayToolTipRestartDetail"]);
        if (choice == "restart-now") _ = _applicationRestartService.TryRestart(owner);
    }
    public string ThemeMode { get => _settings.ThemeMode; set => _settings.ThemeMode = value; }
    public double UiScaleValue {
        get => _uiScaleValue;
        set {
            double normalized = Math.Clamp(value, UiScaleOptions[0].Index, UiScaleOptions[^1].Index);
            if (Math.Abs(_uiScaleValue - normalized) < 0.0001) return;
            _uiScaleValue = normalized;
            OnPropertyChanged();
        }
    }
    public string SelectedUiScaleCode => CurrentUiScaleOption.Code;
    public bool IsSmallScale => SelectedUiScaleCode == "small";
    public bool IsStandardScale => SelectedUiScaleCode == "standard";
    public bool IsLargeScale => SelectedUiScaleCode == "large";
    public bool IsMaximumScale => SelectedUiScaleCode == "maximum";
    public double WindowWidth => GetWindowSize().Width;
    public double WindowHeight => GetWindowSize().Height;
    public double WindowMinWidth => WindowWidth;
    public double WindowMinHeight => Math.Min(WindowHeight, 620);
    public void CommitUiScaleValue() {
        UiScaleOption option = UiScaleOptions.OrderBy(x => Math.Abs(x.Index - _uiScaleValue)).First();
        if (Math.Abs(_uiScaleValue - option.Index) >= 0.0001) {
            _uiScaleValue = option.Index;
            OnPropertyChanged(nameof(UiScaleValue));
        }
        if (_settings.UiScaleMode == option.Code) return;
        _settings.UiScaleMode = option.Code;
    }
    public bool AutoStart { get => _settings.AutoStart; set => _settings.AutoStart = value; }
    public bool AutoCheckUpdates { get => _settings.AutoCheckUpdates; set => _settings.AutoCheckUpdates = value; }
    public bool NumericDisplay { get => _settings.NumericDisplay; set => _settings.NumericDisplay = value; }
    public int DefaultThresholdPercent {
        get => _defaultThresholdDraft ?? _settings.DefaultThresholdPercent;
        set {
            int threshold = Math.Clamp(value, 1, 100);
            if (DefaultThresholdPercent == threshold) return;
            _defaultThresholdDraft = threshold;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultThresholdPercentText));
        }
    }
    public string DefaultThresholdPercentText => $"{DefaultThresholdPercent}%";
    public void CommitDefaultThresholdPercent() {
        if (_defaultThresholdDraft is not int threshold) return;
        _defaultThresholdDraft = null;
        if (_settings.DefaultThresholdPercent != threshold) _settings.DefaultThresholdPercent = threshold;
        else OnPropertyChanged(nameof(DefaultThresholdPercent));
    }
    public bool DefaultWindowsNotification {
        get => _settings.DefaultWindowsNotification;
        set => _settings.DefaultWindowsNotification = value;
    }
    public bool DefaultTrayBlink { get => _settings.DefaultTrayBlink; set => _settings.DefaultTrayBlink = value; }
    public bool QuietHoursEnabled { get => _settings.QuietHoursEnabled; set => _settings.QuietHoursEnabled = value; }
    public string QuietHoursStart {
        get => _quietStartDraft;
        set => SetTime(ref _quietStartDraft, value, v => _settings.QuietHoursStart = v);
    }
    public string QuietHoursEnd {
        get => _quietEndDraft;
        set => SetTime(ref _quietEndDraft, value, v => _settings.QuietHoursEnd = v);
    }
    private void SetTime(ref string draft, string value, Action<string> save,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "") {
        draft = value;
        if (TimeOfDayInput.TryNormalize(value, out var normalized)) save(draft = normalized);
        OnPropertyChanged(name);
        OnPropertyChanged(name + "Error");
    }
    public string QuietHoursStartError => this[nameof(QuietHoursStart)];
    public string QuietHoursEndError => this[nameof(QuietHoursEnd)];
    public string Error => string.Empty;
    public string this[string columnName] => columnName switch {
        nameof(QuietHoursStart) when !TimeOfDayInput.TryNormalize(QuietHoursStart, out _) => Loc["TimeValidationError"],
        nameof(QuietHoursEnd) when !TimeOfDayInput.TryNormalize(QuietHoursEnd, out _) => Loc["TimeValidationError"],
        _ => string.Empty,
    };
    public bool SuppressNotificationsWhenFullscreen {
        get => _settings.SuppressNotificationsWhenFullscreen;
        set => _settings.SuppressNotificationsWhenFullscreen = value;
    }
    [RelayCommand] private async Task RefreshDiagnosticsAsync() {
        _lastGHubRunning = _systemState.IsGHubRunning();
        _lastPort9010Reachable = await _systemState.IsPort9010ReachableAsync();
        RefreshStatusText();
        DiagnosticSummary = BuildDiagnostics();
    }
    [RelayCommand] private async Task ExportDiagnosticsAsync() {
        await RefreshDiagnosticsAsync();
        NativeDiagnosticsResponseMessage? nativeResponse = await _nativeDiagnosticsClient.RequestAsync(TimeSpan.FromSeconds(2));
        string? nativeError = nativeResponse == null ? Loc["HidNoResponse"] : nativeResponse.error;
        string diagnosticsJson = BuildDiagnosticsJson(nativeResponse, ref nativeError);
        string summary = BuildDiagnostics(true, nativeResponse, nativeError);
        string readme = BuildDiagnosticsReadme();
        SaveFileDialog dialog = new() {
            Filter = "Zip archives (*.zip)|*.zip|All files (*.*)|*.*",
            FileName = $"PowerTray-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
        };
        if (dialog.ShowDialog() != true) return;
        try {
            using FileStream file = File.Create(dialog.FileName);
            using ZipArchive archive = new(file, ZipArchiveMode.Create);
            WriteZipEntry(archive, "summary.txt", summary);
            WriteZipEntry(archive, "diagnostics.json", diagnosticsJson);
            WriteZipEntry(archive, "readme.txt", readme);
            DiagnosticSummary = summary;
            _notifications.Show(Loc["DiagnosticsExported"], dialog.FileName);
        } catch (Exception ex) { _notifications.Show(Loc["DiagnosticsExportFailed"], ex.Message); }
    }
    [RelayCommand] private async Task CheckForUpdatesAsync() => await _updateService.CheckForUpdatesAsync();
    [RelayCommand] private void TestNotification() => _notifications.ShowTest();
    [RelayCommand] private void TestBlinkAll() =>
        _alertManager.TestBlinkAll(_deviceCollection.Devices.Where(device => device.IsChecked && device.IsOnline));
    [RelayCommand] private void StopBlink() => _alertManager.StopBlinking();
    private static void ObserveTask(Task task, string context) => _ = task.ContinueWith(completed => {
            if (completed.IsFaulted && completed.Exception != null)
                Debug.WriteLine($"Settings {context} failed: {completed.Exception.GetBaseException()}");
        }, TaskScheduler.Default);
    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshDeviceItems();
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(UserSettingsWrapper.Snapshot)) {
            DiagnosticSummary = BuildDiagnostics();
            return;
        }
        RefreshBindings();
    }
    private void RefreshDeviceItems() {
        var existing = DeviceItems.ToDictionary(item => item.Device);
        int index = 0;
        foreach (var device in _deviceCollection.Devices.Where(x => x.DeviceName != LogiDevice.NOT_FOUND)) {
            if (!existing.TryGetValue(device, out var item))
                DeviceItems.Insert(index, new(device, _settings, Loc, _notifications, _alertManager, RemoveDeviceHistory) {
                    IsExpanded = DeviceItems.Count == 0
                });
            else if (!ReferenceEquals(DeviceItems[index], item)) DeviceItems.Move(DeviceItems.IndexOf(item), index);
            index++;
        }
        while (DeviceItems.Count > index) {
            DeviceItems[^1].Dispose();
            DeviceItems.RemoveAt(DeviceItems.Count - 1);
        }
        DiagnosticSummary = BuildDiagnostics();
    }

    private void RemoveDeviceHistory(DeviceSettingsItemViewModel item) {
        // A modal confirmation can pump a reconnect before it returns.
        if (item.IsOnline || !_deviceCollection.Devices.Contains(item.Device)) return;
        _deviceCollection.RemoveHistoricalDevice(item.DeviceId);
        _settings.RemoveDeviceHistory(item.DeviceId);
    }
    private void RefreshBindings() {
        _uiScaleValue = CurrentUiScaleOption.Index;
        RefreshStatusText();
        OnPropertyChanged(string.Empty);
        foreach (DeviceSettingsItemViewModel item in DeviceItems) item.Refresh();
        DiagnosticSummary = BuildDiagnostics();
    }
    private UiScaleOption CurrentUiScaleOption =>
        UiScaleOptions.FirstOrDefault(x => x.Code.Equals(_settings.UiScaleMode, StringComparison.OrdinalIgnoreCase))
        ?? UiScaleOptions[1];
    private (double Width, double Height) GetWindowSize() {
        (double width, double height) = CurrentUiScaleOption.Code switch {
            "small" => (880.0, 670.0),
            "large" => (990.0, 785.0),
            "maximum" => (1100.0, 875.0),
            _ => (880.0, 700.0),
        };
        Rect workArea = SystemParameters.WorkArea;
        return (CapToWorkArea(width, workArea.Width), CapToWorkArea(height, workArea.Height));
    }

    private static double CapToWorkArea(double desired, double available) {
        if (available <= 0) return desired;
        double cap = Math.Max(360.0, available - 32.0);
        return Math.Round(Math.Min(desired, cap));
    }
    private void RefreshStatusText() {
        GHubStatus = _lastGHubRunning ? Loc["Yes"] : Loc["No"];
        Port9010Status = _lastPort9010Reachable ? Loc["Yes"] : Loc["No"];
    }
    private static readonly JsonSerializerOptions DiagnosticJson = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true
    };
    private string BuildDiagnostics(bool export = false, NativeDiagnosticsResponseMessage? native = null, string? error = null) {
        StringBuilder sb = new();
        void Line(string key, string value) => sb.AppendLine($"{Loc[key]}: {value}");
        sb.AppendLine(Loc["DiagnosticsTitle"]);
        Line("ReleaseVersion", CurrentVersion);
        Line("DiagnosticsGenerated", DateTimeOffset.Now.ToString("o"));
        Line("CurrentLanguage", Language);
        if (!export) Line("Theme", ThemeMode);
        Line("GHubStatus", GHubStatus);
        Line("Port9010Status", Port9010Status);
        if (export) {
            sb.AppendLine(string.Format(Loc["NativeDiagnostics"], Loc[native == null ? "Unavailable" : "Available"]));
            if (!string.IsNullOrWhiteSpace(error)) sb.AppendLine(string.Format(Loc["NativeDiagnosticsError"], error));
            if (!string.IsNullOrWhiteSpace(native?.summaryText)) sb.AppendLine(native.summaryText);
        } else {
            sb.AppendLine().AppendLine(Loc["AlertSummary"]);
            sb.AppendLine(JsonSerializer.Serialize(AlertSummary(), DiagnosticJson));
        }
        sb.AppendLine().AppendLine(Loc[export ? "RecognizedDevices" : "DiagnosticsDevices"] + ":");
        foreach (var d in _deviceCollection.Devices) {
            if (export) sb.Append("- ");
            sb.Append($"{HashForDiagnostics(d.DeviceId)} | {d.DeviceName} | {d.DeviceType} | {d.BatteryPercentage:0.00}% | {d.PowerSupplyStatus}");
            sb.AppendLine(export ? "" : $" | {d.LastUpdate:o}");
        }
        return sb.ToString();
    }

    private string BuildDiagnosticsJson(NativeDiagnosticsResponseMessage? response, ref string? error) {
        JsonObject? hid = null;
        if (!string.IsNullOrWhiteSpace(response?.diagnosticsJson)) {
            try { hid = JsonNode.Parse(response.diagnosticsJson) as JsonObject ?? throw new JsonException(); } catch (JsonException) { error = Loc["HidJsonParseFailed"]; }
        }
        var backend = _nativeBackendStatus.Snapshot;
        var http = _httpServerStatus.Snapshot;
        var native = _appSettings.Native;
        var server = _appSettings.HTTPServer;
        // Explicit allow-list. Never serialize settings, device models or the entire helper response.
        var root = new Dictionary<string, object> {
            ["schemaVersion"] = 2, ["generatedAt"] = DateTimeOffset.Now.ToString("o"), ["appVersion"] = CurrentVersion,
            ["system"] = new {
                windowsVersion = Environment.OSVersion.VersionString, osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription,
                Environment.Is64BitProcess, currentLanguage = Language, gHubRunning = _lastGHubRunning, port9010Reachable = _lastPort9010Reachable
            },
            ["appSettings"] = new {
                installerEdition = UpdateService.GetInstalledInstallerEdition().ToString(),
                nativeEnabled = native.Enabled, nativePollPeriodSeconds = native.PollPeriod,
                nativeDischargingPollPeriodSeconds = native.DischargingPollPeriod,
                nativeChargingPollPeriodSeconds = native.ChargingPollPeriod,
                nativeLowBatteryPollPeriodSeconds = native.LowBatteryPollPeriod,
                nativeLowBatteryPollThresholdPercent = native.LowBatteryPollThreshold,
                nativeRetryTimeSeconds = native.RetryTime, ghubEnabled = _appSettings.GHub.Enabled,
                httpEnabled = server.Enabled, httpPort = server.Port, Language, theme = ThemeMode,
                NumericDisplay, AutoCheckUpdates, alertSummary = AlertSummary()
            },
            ["recognizedDevices"] = _deviceCollection.Devices.Select(d => new {
                deviceIdHash = HashForDiagnostics(d.DeviceId), d.DeviceName, d.HasAlias, deviceType = d.DeviceType.ToString(),
                d.HasBattery, d.IsOnline, d.BatteryPercentage, powerSupplyStatus = d.PowerSupplyStatus.ToString(),
                d.BatteryVoltage, lastUpdate = d.LastUpdate == DateTimeOffset.MinValue ? null : d.LastUpdate.ToString("o")
            }),
            ["nativeBackend"] = new {
                backend.State, backend.HelperProcessId, helperStartedAt = backend.HelperStartedAt?.ToString("o"),
                lastHeartbeatAt = backend.LastHeartbeatAt?.ToString("o"), backend.LastError, backend.RestartCount,
                lastSuccessfulCommandAt = backend.LastSuccessfulCommandAt?.ToString("o")
            },
            ["httpServer"] = new {
                http.State, startedAt = http.StartedAt?.ToString("o"), http.LastError, http.RestartCount,
                remoteBinding = server.RequiresAuthentication
            }
        };
        foreach (var key in new[] { "hidEnumeration", "unsupportedHidDevices", "nativeDiscovery", "recentEvents" })
            root[key] = hid?[key] as JsonArray ?? new JsonArray();
        if (!string.IsNullOrWhiteSpace(error)) root["nativeDiagnosticsError"] = error;
        return JsonSerializer.Serialize(root, DiagnosticJson);
    }
    private object AlertSummary() => new {
        _settings.UiScaleMode, globalThresholdPercent = _settings.DefaultThresholdPercent,
        globalWindowsNotification = _settings.DefaultWindowsNotification, globalTrayBlink = _settings.DefaultTrayBlink,
        _settings.QuietHoursEnabled, _settings.SuppressNotificationsWhenFullscreen,
        selectedDeviceCount = _settings.SelectedDevices.Count(), deviceSettingsCount = _settings.Snapshot.Devices.Count,
        deviceSettings = _settings.Snapshot.Devices.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => new {
            deviceIdHash = HashForDiagnostics(x.Key), hasAlias = !string.IsNullOrWhiteSpace(x.Value.Alias),
            hasCustomThreshold = x.Value.ThresholdPercent.HasValue, hasCustomWindowsNotification = x.Value.WindowsNotification.HasValue,
            hasCustomTrayBlink = x.Value.TrayBlink.HasValue, hasCustomNumericDisplay = x.Value.NumericDisplay.HasValue,
            isPaused = x.Value.PauseUntil.HasValue, lastDeviceType = x.Value.LastDeviceType?.ToString()
        })
    };
    private string BuildDiagnosticsReadme() {
        using StreamReader reader = new(AppResources.Open($"Diagnostics.{Language}.txt"));
        return reader.ReadToEnd().TrimEnd();
    }
    private static void WriteZipEntry(ZipArchive archive, string entryName, string content) {
        ZipArchiveEntry entry = archive.CreateEntry(entryName);
        using Stream entryStream = entry.Open();
        using StreamWriter writer = new(entryStream, new UTF8Encoding(false));
        writer.Write(content);
    }
    private static string HashForDiagnostics(string? value) {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }


}
public sealed record LanguageOption(string Code, string NativeName) { public override string ToString() => NativeName; }
public sealed record TrayToolTipModeOption(TrayToolTipMode Mode, string Name) { public override string ToString() => Name; }

public sealed record UiScaleOption(int Index, string Code, double Scale, string LabelKey);

public sealed partial class DeviceSettingsItemViewModel : ObservableObject, IDisposable {
    private readonly LogiDeviceViewModel _device;
    private readonly UserSettingsWrapper _settings;
    private readonly NotificationService _notifications;
    private readonly AlertManager _alertManager;
    private readonly Action<DeviceSettingsItemViewModel> _removeHistory;
    private int? _thresholdDraft;
    public LocalizationService Loc { get; }
    internal LogiDeviceViewModel Device => _device;
    [ObservableProperty] private bool _isExpanded;
    public string DeviceGlyph => _device.DeviceGlyph;
    public string DeviceId => _device.DeviceId;
    public string OriginalName => _device.OriginalNameDisplay;
    public string DisplayName => _device.BaseDisplayName;
    public bool ShowOriginalName => _device.ShowOriginalName;
    public bool IsOnline => _device.IsOnline;
    public bool IsOffline => !_device.IsOnline;
    public bool ShowBatteryMetadata => _device.ShowBatteryMetadata;
    public string BatteryText => _device.BatteryText;
    public double BatteryLevel => ShowBatteryMetadata ? _device.BatteryPercentage : 0;
    public bool IsLow => _device.IsLow;
    public bool IsCritical => _device.IsCritical;
    private bool HasUpdate => ShowBatteryMetadata && _device.LastUpdate != DateTimeOffset.MinValue;
    public string LastUpdateText => HasUpdate ? _device.LastUpdate.ToString("yyyy-MM-dd HH:mm") : "";
    public string UpdateTime => HasUpdate ? string.Format(Loc["UpdatedAt"], _device.LastUpdate.ToString("HH:mm")) : "";
    public bool IsPaused => _settings.IsDevicePaused(DeviceId, DateTimeOffset.Now);
    public bool IsPausedUntilNextLaunch => _settings.IsPausedUntilNextLaunch(DeviceId);
    public bool IsTimedPause => IsPaused && !IsPausedUntilNextLaunch;
    public string PauseHourAction => Loc[IsTimedPause ? "ExtendOneHour" : "PauseOneHour"];
    public string PauseText {
        get {
            if (IsPausedUntilNextLaunch) return Loc["PausedUntilNextLaunch"];
            var now = DateTimeOffset.Now;
            if (_settings.GetPauseUntil(DeviceId)?.ToLocalTime() is not { } until || until <= now) return "";
            return string.Format(Loc["PausedUntil"], until.ToString(until.Date == now.Date ? "HH:mm" : "g"));
        }
    }
    public bool IsEditingThreshold => _thresholdDraft.HasValue;
    public bool FollowGlobalThreshold {
        get => !_settings.HasDeviceThreshold(DeviceId);
        set {
            if (FollowGlobalThreshold == value) return;
            _settings.SetDeviceThreshold(DeviceId, value ? null : _settings.DefaultThresholdPercent);
        }
    }
    public bool IsCustomThreshold => !FollowGlobalThreshold;
    public bool FollowGlobalNumericDisplay {
        get => !_settings.HasDeviceNumericDisplayOverride(DeviceId);
        set {
            if (FollowGlobalNumericDisplay == value) return;
            _settings.SetDeviceNumericDisplayOverride(DeviceId, value ? null : _settings.NumericDisplay);
        }
    }
    public bool IsCustomNumericDisplay => !FollowGlobalNumericDisplay;
    public bool NumericDisplay {
        get => _settings.GetDeviceNumericDisplay(DeviceId);
        set => _settings.SetDeviceNumericDisplayOverride(DeviceId, value);
    }
    public DeviceSettingsItemViewModel(LogiDeviceViewModel device, UserSettingsWrapper settings,
        LocalizationService loc, NotificationService notifications, AlertManager alertManager,
        Action<DeviceSettingsItemViewModel> removeHistory) {
        (_device, _settings) = (device, settings);
        Loc = loc;
        (_notifications, _alertManager, _removeHistory) = (notifications, alertManager, removeHistory);
        _device.PropertyChanged += OnDeviceChanged;
    }

    // A display refresh also covers language and per-device settings changes.
    private void OnDeviceChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is null or "" or nameof(_device.BaseDisplayName) or nameof(_device.LastUpdate)
            or nameof(_device.BatteryPercentage) or nameof(_device.DeviceId) or nameof(_device.IsOnline)
            or nameof(_device.DeviceType)) Refresh();
    }
    public void Dispose() => _device.PropertyChanged -= OnDeviceChanged;
    public string Alias {
        get => _settings.GetDeviceSettings(DeviceId, OriginalName).Alias;
        set => _settings.SetDeviceAlias(DeviceId, value);
    }
    public int ThresholdPercent {
        get => _thresholdDraft ?? _settings.GetThreshold(DeviceId);
        set {
            int threshold = Math.Clamp(value, 1, 100);
            if (ThresholdPercent == threshold) return;
            _thresholdDraft = threshold;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThresholdPercentText));
        }
    }

    public void CommitThresholdPercent() {
        if (_thresholdDraft is not int threshold) return;
        _thresholdDraft = null;
        if (_settings.GetThreshold(DeviceId) != threshold) _settings.SetDeviceThreshold(DeviceId, threshold);
        else Refresh();
    }
    public string ThresholdPercentText => $"{ThresholdPercent}%";
    public bool WindowsNotification {
        get => _settings.GetWindowsNotificationEnabled(DeviceId);
        set => _settings.SetDeviceWindowsNotification(DeviceId, value);
    }
    public bool FollowGlobalNotifications {
        get {
            DeviceAlertSettings settings = _settings.GetDeviceSettings(DeviceId);
            return !settings.WindowsNotification.HasValue && !settings.TrayBlink.HasValue;
        }
        set {
            if (FollowGlobalNotifications == value) return;
            bool notification = WindowsNotification;
            bool blink = TrayBlink;
            _settings.SetDeviceNotificationOverrides(DeviceId, value ? null : notification, value ? null : blink);
        }
    }
    public bool IsCustomNotifications => !FollowGlobalNotifications;
    public bool TrayBlink {
        get => _settings.GetTrayBlinkEnabled(DeviceId);
        set => _settings.SetDeviceTrayBlink(DeviceId, value);
    }
    [RelayCommand] private void TestNotification() => _notifications.ShowTest(_device);
    [RelayCommand] private void TestBlink() => _alertManager.TestBlink(_device);
    [RelayCommand] private void RestoreDefaults() => _settings.RestoreDeviceDefaults(DeviceId);
    [RelayCommand] private void RemoveHistory() {
        string result = ThemedMessageBox.ShowOptions(string.Format(Loc["ConfirmForgetDeviceBody"], DisplayName),
            Loc["ConfirmForgetDeviceTitle"], [
                new(Loc["Cancel"], "cancel", IsDefault: true, IsCancel: true),
                new(Loc["RemoveHistory"], "forget", IsDestructive: true),
            ]);
        if (result != "forget") return;
        _removeHistory(this);
    }
    [RelayCommand] private void PauseOneHour() {
        DateTimeOffset now = DateTimeOffset.Now;
        DateTimeOffset baseTime = _settings.GetPauseUntil(DeviceId) is { } pauseUntil && pauseUntil > now ? pauseUntil : now;
        var until = baseTime.UtcDateTime < DateTime.MaxValue.AddHours(-1) && baseTime.DateTime < DateTime.MaxValue.AddHours(-1)
            ? baseTime.AddHours(1) : DateTimeOffset.MaxValue;
        _settings.SetDevicePauseUntil(DeviceId, until);
    }
    [RelayCommand] private void PauseUntilNextLaunch() => _settings.SetDevicePauseUntilNextLaunch(DeviceId);
    [RelayCommand] private void ResumeAlerts() => _settings.SetDevicePauseUntil(DeviceId, null);
    public void Refresh() => OnPropertyChanged(string.Empty);
}
