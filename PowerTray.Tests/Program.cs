using static LGSTrayPrimitives.PowerSupplyStatus;
using Hardcodet.Wpf.TaskbarNotification;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

static void TestXmlEscaping() {
    LogiDevice device = new() {
        DeviceId = "id&1", DeviceName = "Logi <Mouse> & \"Test\"", DeviceType = DeviceType.Mouse, BatteryPercentage = 86,
        BatteryVoltage = 4.2, BatteryMileage = -1, PowerSupplyStatus = POWER_SUPPLY_STATUS_DISCHARGING,
    };
    string xml = device.GetXmlData();
    Check(xml.Contains("<device_id>id&amp;1</device_id>"));
    Check(xml.Contains("<device_name>Logi &lt;Mouse&gt; &amp; &quot;Test&quot;</device_name>"));
    Check(xml.Contains("<battery_percent>86.00</battery_percent>"));
    device.DeviceName = "Mouse\0\uD800&🐭";
    var parsed = System.Xml.Linq.XDocument.Parse(device.GetXmlData());
    Check(parsed.Root?.Element("device_name")?.Value == "Mouse\uFFFD\uFFFD&🐭");
}

static void TestLastUpdateDoesNotWriteDeviceMetadataToConsole() {
    LogiDevice device = new() { DeviceName = "Private device name", BatteryPercentage = 42, };
    TextWriter originalOutput = Console.Out;
    using StringWriter capturedOutput = new();
    try {
        Console.SetOut(capturedOutput);
        device.LastUpdate = DateTimeOffset.UtcNow;
    } finally { Console.SetOut(originalOutput); }
    Check(capturedOutput.ToString().Length == 0);
}

static void TestBattery1F20Decode() {
    var decoded = Battery1F20.Decode(0x10, 0x5A, 0x01)
        ?? throw new InvalidOperationException("Valid 1F20 ADC payload should decode.");
    Check(decoded is { batteryPercentage: 100, status: POWER_SUPPLY_STATUS_DISCHARGING });
    Check(Battery1F20.Decode(0x10, 0x5A, 0x00) == null);
}

static void TestBattery1001LookupBoundaries() {
    Check(Battery1001.LookupBatPercent(4186) == 100);
    Check(Battery1001.LookupBatPercent(3537) == 1);
    Check(Battery1001.LookupBatPercent(3536) == 0);
}

static void TestHidppBatteryNotificationDecode() {
    byte[] capturedDischarging = [
        0x11, 0x01, 0x06, 0x00, 0x26, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];
    Check(HidppBatteryNotificationCodec.TryDecode(capturedDischarging, 0x01, 0x1004, 0x06, out var unplugged));
    Check(unplugged.Battery is { batteryPercentage: 38, status: POWER_SUPPLY_STATUS_DISCHARGING });

    byte[] capturedCharging = capturedDischarging.ToArray();
    capturedCharging[6] = 0x01;
    capturedCharging[7] = 0x01;
    Check(HidppBatteryNotificationCodec.TryDecode(capturedCharging, 0x01, 0x1004, 0x06, out var pluggedIn));
    Check(pluggedIn.Battery?.status == POWER_SUPPLY_STATUS_CHARGING);

    byte[] responseFrame = capturedCharging.ToArray();
    responseFrame[3] = 0x1A;
    Check(!HidppBatteryNotificationCodec.TryDecode(responseFrame, 0x01, 0x1004, 0x06, out _));
    Check(!HidppBatteryNotificationCodec.TryDecode(capturedCharging, 0x02, 0x1004, 0x06, out _));
    Check(!HidppBatteryNotificationCodec.TryDecode(capturedCharging, 0x01, 0x1004, 0x07, out _));
    Check(!HidppBatteryNotificationCodec.TryDecode(capturedCharging, 0x01, 0x9999, 0x06, out _));
    Check(!HidppBatteryNotificationCodec.TryDecode([0x11, 0x01, 0x06, 0x00, 0x26, 0x04], 0x01, 0x1004, 0x06, out _));
    Check(!HidppBatteryNotificationCodec.TryDecode([0x12, 0x01, 0x06, 0x00, 0x26, 0x04, 0x01], 0x01, 0x1004, 0x06, out _));
    Check(HidppBatteryNotificationCodec.TryDecode([0x10, 0x02, 0x07, 0x00, 0x00, 0x14, 0x01], 0x02, 0x1000, 0x07, out var statusOnly));
    BatteryUpdateReturn statusOnlyBattery = statusOnly.Battery
        ?? throw new InvalidOperationException("The 0x1000 charging notification should contain status data.");
    BatteryUpdateReturn preserved = HidppBatteryNotificationCodec.PreserveKnownPercentage(0x1000, statusOnlyBattery,
        new BatteryUpdateReturn(55, POWER_SUPPLY_STATUS_DISCHARGING, -1));
    Check(preserved is { batteryPercentage: 55, status: POWER_SUPPLY_STATUS_CHARGING });
    Check(Battery1000.Decode(0, 3).batteryPercentage == 100);
    Check(HidppBatteryNotificationCodec.TryDecode([0x11, 0x03, 0x07, 0x00, 0x0F, 0x53, 0x80], 0x03, 0x1001, 0x07, out var voltageEvent));
    Check(voltageEvent.Battery is { batteryMVolt: 3923, batteryPercentage: 70, status: POWER_SUPPLY_STATUS_CHARGING });
    Check(HidppBatteryNotificationCodec.TryDecode([0x11, 0x04, 0x08, 0x00, 0x10, 0x5A, 0x03], 0x04, 0x1F20, 0x08, out var adcEvent));
    Check(adcEvent.Battery is { batteryMVolt: 4186, status: POWER_SUPPLY_STATUS_CHARGING });
    Check(HidppBatteryNotificationCodec.TryDecode([0x11, 0x04, 0x08, 0x00, 0x10, 0x5A, 0x00], 0x04, 0x1F20, 0x08, out var inactiveAdc) &&
        inactiveAdc.Battery == null);
}

static void TestHidDeviceInfoX64AbiLayout() {
    Check(Environment.Is64BitProcess);
    Check(Marshal.SizeOf<HidDeviceInfo>() == 72);
    (string Field, int Offset)[] layout = [
        ("Path", 0), ("VendorId", 8), ("ProductId", 10), ("SerialNumber", 16), ("ReleaseNumber", 24),
        ("ManufacturerString", 32), ("ProductString", 40), ("UsagePage", 48), ("Usage", 50),
        ("InterfaceNumber", 52), ("Next", 56), ("BusType", 64)];
    foreach (var (name, offset) in layout)
        Check(Marshal.OffsetOf<HidDeviceInfo>(name).ToInt32() == offset, $"{name} should be at {offset}.");
}

static void TestNativeIdentityDiagnosticsRedaction() {
    byte[] deviceInfoRaw = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77];
    byte[] deviceInfoParams = [
        0x00, 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x00, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x00, 0x01];
    byte[] serialRaw = [0x20, 0x21, 0x22, 0x23];
    byte[] serialParams = [0x12, 0x34, 0x56, 0x78];
    var identity = HidppDeviceIdentity.FromDeviceInformation("Test Device", 0x0AAA, 0x01, 3,
        "receiver-stable-id", "endpoint-alias", deviceInfoRaw, deviceInfoParams, serialRaw, serialParams);
    string json = JsonSerializer.Serialize(identity.ToDiagnostic());
    foreach (string raw in new[] { "12345678", "11223344556677", "20212223" })
        Check(!json.Contains(raw, StringComparison.OrdinalIgnoreCase), "Raw device identifiers must not be exported.");
    Check(json.Contains("SerialNumberHash", StringComparison.Ordinal));
}

static void TestUpdaterAssetSelectionAndChecksum() {
    string[] assets = [
        "PowerTraySetup.exe", "PowerTraySetup.exe.sha256", "PowerTraySetup-full.exe", "PowerTraySetup-full.exe.sha256",
        "PowerTray-diagnostics.exe", "other.exe",
    ];
    Check(UpdateService.SelectInstallerAssetName(assets, InstallerEdition.Light) == "PowerTraySetup.exe");
    Check(UpdateService.SelectInstallerAssetName(assets, InstallerEdition.Full) == "PowerTraySetup-full.exe");
    Check(UpdateService.SelectInstallerAssetName(["other.exe"], InstallerEdition.Light) == null);
    string hash = new('a', 64);
    Check(UpdateService.TryParseSha256Checksum($"{hash}  PowerTraySetup.exe", "PowerTraySetup.exe", out string parsedHash));
    Check(parsedHash == hash);
    Check(!UpdateService.TryParseSha256Checksum($"{hash}  other.exe", "PowerTraySetup.exe", out _));
}

static void TestHttpServerLoopbackFallback() {
    HttpServerSettings settings = new() { Port = 12321, Addr = "0.0.0.0", AllowRemote = false, };
    Check(settings.UrlPrefix == "http://localhost:12321", "HTTP server should fall back to loopback unless remote binding is explicit.");
    settings.AllowRemote = true;
    settings.AccessToken = new string('x', 32);
    Check(settings.UrlPrefix == "http://localhost:12321", "Legacy remote settings must remain loopback-only.");
    Check(settings is { IsRemoteAccessConfigured: false, RequiresAuthentication: false });
    Check(settings.IsAuthorized(null));
    foreach (var addr in new[] { "2001:db8::1", "[[::1]]", "[::1]", "::1" }) {
        settings.Addr = addr;
        string host = addr is "[::1]" or "::1" ? "[::1]" : "localhost";
        Check(settings.UrlPrefix == $"http://{host}:12321", addr);
    }
}

static void TestHidHotplugRegistrationPolicy() {
    Check(HidHotplugRegistrationPolicy.IsAvailable(0, 1));
    Check(!HidHotplugRegistrationPolicy.IsAvailable(1, 1));
    Check(!HidHotplugRegistrationPolicy.IsAvailable(0, 0));
}

static void TestTrayToolTipSeparators() {
    Check(LogiDeviceViewModel.FormatToolTipDetail("测试", "39.00%") == "测试，39.00%");
    Check(LogiDeviceViewModel.FormatToolTipDetail("G502", "39.00%") == "G502, 39.00%");
    Check(LogiDeviceViewModel.FormatToolTipDetail("マウス", "39.00%") == "マウス，39.00%");
    Check(LogiDeviceViewModel.FormatToolTipDetail("Ｇ５０２", "39.00%") == "Ｇ５０２，39.00%");

    Version hardcodetVersion = typeof(TaskbarIcon).Assembly.GetName().Version
        ?? throw new InvalidOperationException("Hardcodet assembly version should be available.");
    Check(hardcodetVersion >= new Version(2, 0, 0, 0));
}

static void TestTrayToolTipModesAndSettingsMigration() {
    Check(TrayToolTipModePolicy.Parse(null) == TrayToolTipMode.PowerTrayCustom);
    Check(TrayToolTipModePolicy.Parse("invalid") == TrayToolTipMode.PowerTrayCustom);
    Check(TrayToolTipModePolicy.Serialize((TrayToolTipMode)999) == nameof(TrayToolTipMode.PowerTrayCustom));

    PowerTrayUserSettings missingField = JsonSerializer.Deserialize<PowerTrayUserSettings>("{}")
        ?? throw new InvalidOperationException("Missing-field settings fixture should deserialize.");
    UserSettingsWrapper.NormalizeSettingsForTesting(missingField);
    Check(missingField is { SchemaVersion: 2, TrayToolTipMode: nameof(TrayToolTipMode.PowerTrayCustom) });

    PowerTrayUserSettings invalid = new() { SchemaVersion = 1, TrayToolTipMode = "not-a-mode" };
    UserSettingsWrapper.NormalizeSettingsForTesting(invalid);
    Check(invalid.TrayToolTipMode == nameof(TrayToolTipMode.PowerTrayCustom));

    foreach (TrayToolTipMode mode in Enum.GetValues<TrayToolTipMode>()) {
        PowerTrayUserSettings legal = new() { TrayToolTipMode = TrayToolTipModePolicy.Serialize(mode) };
        UserSettingsWrapper.NormalizeSettingsForTesting(legal);
        Check(TrayToolTipModePolicy.Parse(legal.TrayToolTipMode) == mode, $"The legal tooltip mode {mode} should round-trip through settings normalization.");
        TrayToolTipRegistration registration = TrayToolTipRegistration.For(mode);
        int implementations = (registration.UsesNativeText ? 1 : 0) + (registration.UsesCustomContent ? 1 : 0);
        Check(implementations == (mode == TrayToolTipMode.Disabled ? 0 : 1), $"Tooltip mode {mode} must activate exactly one hover implementation.");
        Check(registration.SubscribesCustomOpenEvent == registration.UsesCustomContent);
    }

    const TrayToolTipMode custom = TrayToolTipMode.PowerTrayCustom, native = TrayToolTipMode.WindowsNative;
    TrayToolTipModeChangeDecision Decide(TrayToolTipMode saved, TrayToolTipMode next) =>
        TrayToolTipModeChangePolicy.Evaluate(custom, saved, next);
    Check(Decide(custom, native) is { ShouldSave: true, ShouldPromptForRestart: true });
    Check(Decide(native, native) is { ShouldSave: false, ShouldPromptForRestart: false });
    Check(Decide(native, custom) is { ShouldSave: true, ShouldPromptForRestart: false });
}

static void TestNativeTrayToolTipLength() {
    Check(NativeTrayToolTipText.Limit(new string('a', 127)).Length == 127);
    Check(NativeTrayToolTipText.Limit(new string('a', 128)).Length == 127);
    Check(NativeTrayToolTipText.Limit(new string('测', 200)).Length == 127);
    string surrogateBoundary = new string('a', 126) + "😀" + "z";
    string truncated = NativeTrayToolTipText.Limit(surrogateBoundary);
    Check(truncated.Length == 126);
    Check(!truncated.Any(char.IsSurrogate));
    string longCustomText = new string('x', 512);
    TrayToolTipRegistration custom = TrayToolTipRegistration.For(TrayToolTipMode.PowerTrayCustom);
    Check(custom.UsesCustomContent && !custom.UsesNativeText && longCustomText.Length == 512);
}

static void TestLocalizationCatalogs() {
    IReadOnlyDictionary<string, string> zh = LocalizationService.GetCatalogForTesting("zh-CN");
    IReadOnlyDictionary<string, string> en = LocalizationService.GetCatalogForTesting("en-US");
    IReadOnlyDictionary<string, string> ja = LocalizationService.GetCatalogForTesting("ja-JP");

    static IEnumerable<string> Placeholders(string value) => Regex.Matches(value, @"\{\d+(?:[^{}]*)\}").Select(m => m.Value);
    string[] zhKeys = zh.Keys.Order(StringComparer.Ordinal).ToArray();
    Check(zhKeys.SequenceEqual(en.Keys.Order(StringComparer.Ordinal)));
    Check(zhKeys.SequenceEqual(ja.Keys.Order(StringComparer.Ordinal)));
    Check(!zhKeys.Any(key => key.StartsWith("BatteryStatus", StringComparison.Ordinal)));

    foreach (string key in zhKeys) {
        foreach (var catalog in new[] { zh, en, ja }) {
            Check(!string.IsNullOrWhiteSpace(catalog[key]), key);
            Check(Placeholders(zh[key]).SequenceEqual(Placeholders(catalog[key])), key);
        }
    }
    Check(ja["Alias"] == "カスタムデバイス名");
    Check(ja["Port9010Status"].Contains("接続可能", StringComparison.Ordinal));
    Check(ja["ConfirmForgetDeviceBody"].EndsWith("続行しますか？", StringComparison.Ordinal));
    Check(zh["TrayToolTipDescription"].Contains("Windows 11", StringComparison.Ordinal) &&
        zh["TrayToolTipDescription"].Contains("屏幕左上角", StringComparison.Ordinal) &&
        zh["TrayToolTipDescription"].Contains("Windows 原生悬浮或关闭悬浮", StringComparison.Ordinal));
    Check(en["TrayToolTipDescription"].Contains("top-left", StringComparison.OrdinalIgnoreCase) &&
        en["TrayToolTipDescription"].Contains("disable hover", StringComparison.OrdinalIgnoreCase));
    Check(ja["TrayToolTipDescription"].Contains("画面左上", StringComparison.Ordinal) &&
        ja["TrayToolTipDescription"].Contains("無効", StringComparison.Ordinal));
    using var sandbox = new TestSettings();
    File.WriteAllText(PowerTrayConstants.SettingsPath, "{\"Language\":\"ja-JP\"}");
    Check(LocalizationService.TranslateBootstrap("SettingsLoadErrorTitle") == ja["SettingsLoadErrorTitle"]);
    File.WriteAllText(PowerTrayConstants.SettingsPath, "{not-json");
    Check(!string.IsNullOrWhiteSpace(LocalizationService.TranslateBootstrap("SettingsLoadErrorTitle")));
}

static async Task TestBatteryPollingLoopRecoversAfterUnexpectedFailureAsync() {
    using CancellationTokenSource cancellation = new();
    int updateAttempts = 0, recordedErrors = 0;
    await BatteryPollingLoop.RunAsync(
        _ => Task.CompletedTask,
        _ => {
            updateAttempts++;
            if (updateAttempts == 1) throw new InvalidDataException("transient parser failure");
            cancellation.Cancel();
            return Task.CompletedTask;
        },
        TimeSpan.Zero,
        exception => {
            Check(exception is InvalidDataException);
            recordedErrors++;
        }, cancellation.Token);
    Check(updateAttempts == 2);
    Check(recordedErrors == 1);
}

static void TestAdaptiveBatteryPollingPolicy() {
    AdaptiveBatteryPollingSettings settings = new(600, 300, 60, 60, 20);
    TimeSpan Interval(bool known, double percent, PowerSupplyStatus status) =>
        AdaptiveBatteryPollingPolicy.GetPollInterval(settings, new(known, percent, status));
    const PowerSupplyStatus discharging = POWER_SUPPLY_STATUS_DISCHARGING;
    Check(Interval(false, 0, POWER_SUPPLY_STATUS_UNKNOWN) == TimeSpan.FromSeconds(600));
    Check(Interval(true, 80, discharging) == TimeSpan.FromSeconds(300));
    Check(Interval(true, 80, POWER_SUPPLY_STATUS_NOT_CHARGING) == TimeSpan.FromSeconds(300));
    Check(Interval(true, 80, POWER_SUPPLY_STATUS_CHARGING) == TimeSpan.FromSeconds(60));
    Check(Interval(true, 100, POWER_SUPPLY_STATUS_FULL) == TimeSpan.FromSeconds(600));
    Check(Interval(true, 20, discharging) == TimeSpan.FromSeconds(60));
    Check(Interval(true, 20.01, discharging) == TimeSpan.FromSeconds(300));
    settings = new(30, 300, 300, 300, 20);
    Check(Interval(true, 80, discharging) == TimeSpan.FromSeconds(30));
    settings = new(int.MaxValue, -1, -1, -1, int.MaxValue);
    Check(Interval(true, 80, discharging) == TimeSpan.FromSeconds(30));
}

static async Task TestAdaptiveBatteryPollScheduleReschedulesAsync() {
    AdaptiveBatteryPollSchedule schedule = new();
    AdaptiveBatteryPollingSettings settings = new(600, 300, 60, 60, 20);
    DateTimeOffset lastActivity = DateTimeOffset.Now;
    AdaptiveBatteryPollingState batteryState = new(true, 80, POWER_SUPPLY_STATUS_DISCHARGING);
    Task waitTask = schedule.WaitUntilDueAsync(
        () => lastActivity,
        () => AdaptiveBatteryPollingPolicy.GetPollInterval(settings, batteryState),
        CancellationToken.None);

    lastActivity = DateTimeOffset.Now.AddSeconds(-61);
    batteryState = new AdaptiveBatteryPollingState(true, 80, POWER_SUPPLY_STATUS_CHARGING);
    schedule.Reschedule();
    await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
}

static void TestMessagePipeDiagnosticsPolicy() {
#if DEBUG
    Check(MessagePipeDiagnosticsPolicy.CaptureStackTrace, "Debug builds should retain MessagePipe subscription stack traces for diagnostics.");
#else
    Check(!MessagePipeDiagnosticsPolicy.CaptureStackTrace, "Release builds must disable MessagePipe subscription stack traces to avoid production overhead.");
#endif
}

static void TestRestartWaitArgumentParsing() {
    Check(RestartWaitArguments.TryExtract(["--settings"], out RestartWaitTarget? noTarget, out string[] ordinaryArgs));
    Check(noTarget == null && ordinaryArgs.SequenceEqual(["--settings"]));

    string[] restartArgs = [
        RestartWaitArguments.WaitForExitArgument, "123", RestartWaitArguments.WaitStartTimeArgument, "456", "--settings",
    ];
    Check(RestartWaitArguments.TryExtract(restartArgs, out RestartWaitTarget? target, out string[] remaining));
    Check(target == new RestartWaitTarget(123, 456) && remaining.SequenceEqual(["--settings"]));
    Check(!RestartWaitArguments.TryExtract([RestartWaitArguments.WaitForExitArgument, "123"], out _, out _));
    Check(
        !RestartWaitArguments.TryExtract([RestartWaitArguments.WaitForExitArgument, "-1", RestartWaitArguments.WaitStartTimeArgument, "1"], out _, out _));
    using Process current = Process.GetCurrentProcess();
    string executablePath = Environment.ProcessPath
        ?? throw new InvalidOperationException("The test executable path should be available.");
    ProcessStartInfo startInfo = RestartWaitArguments.CreateStartInfo(executablePath, current, reopenSettings: true);
    Check(!startInfo.UseShellExecute);
    Check(Path.IsPathFullyQualified(startInfo.FileName));
    Check(startInfo.ArgumentList.Contains(RestartWaitArguments.WaitForExitArgument) &&
           startInfo.ArgumentList.Contains(RestartWaitArguments.WaitStartTimeArgument) &&
           startInfo.ArgumentList.Contains("--settings"));
}

static void TestRestartWaitProcessHandle() {
    using var child = StartChild("--restart-wait-child", redirect: false);
    long childStartTime = child.StartTime.ToUniversalTime().Ticks;
    Check(RestartWaitArguments.WaitForPriorInstance(new(child.Id, childStartTime + 1), TimeSpan.FromMilliseconds(100)));

    RestartWaitTarget target = new(child.Id, childStartTime);
    Check(RestartWaitArguments.WaitForPriorInstance(target, TimeSpan.FromSeconds(5)));
    Check(child.HasExited);
}

static void TestTrayToolTipDisposalLifecycle() => RunSta(() => {
    Check(TrayToolTipLifecycle.IsAtAnchor(new(1898, 1055), new(1900, 1050), 1));
    Check(TrayToolTipLifecycle.IsAtAnchor(new(-232, 1350), new(-240, 1350), 1.5));
    Check(!TrayToolTipLifecycle.IsAtAnchor(new(-200, 1350), new(-240, 1350), 1.5));
    Check(!TrayToolTipLifecycle.IsAtAnchor(default, new(1, 2), 1));
    var corner = new TrayToolTipLifecycle.ScreenRect { Right = 300, Bottom = 80 };
    Check(!TrayToolTipLifecycle.IsNearPointer(new(1800, 1050), corner, 1));
    Check(!TrayToolTipLifecycle.IsNearPointer(new(0, 0), default, 1));
    var secondary = new TrayToolTipLifecycle.ScreenRect { Left = -540, Right = -90, Top = 1200, Bottom = 1320 };
    Check(TrayToolTipLifecycle.IsNearPointer(new(-140, 1380), secondary, 1.5));
    Check(!TrayToolTipLifecycle.IsNearPointer(new(110, 1380), secondary, 1.5));
    ToolTip toolTip = new() { Content = new object(), DataContext = new object() };
    bool detached = false;
    TrayToolTipLifecycle.CloseAndDetach(toolTip, () => {
        Check(toolTip is { IsOpen: false, Content: null, DataContext: null });
        detached = true;
    });
    Check(detached);
    bool nullDetached = false;
    TrayToolTipLifecycle.CloseAndDetach(null, () => nullDetached = true);
    Check(nullDetached);
});

static Task TestProductionTrayToolTipModeLifecycle() => RunChild("--tooltip-lifecycle-child", 30);

static void InvokeNativeTrayMouse(TaskbarIcon taskbarIcon, string message) {
    Type mouseEventType = typeof(TaskbarIcon).Assembly.GetType("Hardcodet.Wpf.TaskbarNotification.Interop.MouseEvent",
        throwOnError: true)!;
    object mouseEvent = Enum.Parse(mouseEventType, message);
    MethodInfo onMouseEvent = typeof(TaskbarIcon).GetMethod("OnMouseEvent", BindingFlags.Instance | BindingFlags.NonPublic
    ) ?? throw new InvalidOperationException("Hardcodet TaskbarIcon.OnMouseEvent should be available for interaction testing.");
    onMouseEvent.Invoke(taskbarIcon, [mouseEvent]);
}

// Opt in on an interactive desktop with a stationary cursor. Never move the user's pointer.
static void TestTrayHoverWithoutShellOpen(TaskbarIcon icon, TrayToolTipMode mode) {
    static void WaitForHover() {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        try { System.Windows.Threading.Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
    }
    InvokeNativeTrayMouse(icon, "MouseMove");
    WaitForHover();
    bool visible = icon.TrayToolTipResolved is { IsOpen: true, Opacity: 1 };
    Check(visible == (mode == TrayToolTipMode.PowerTrayCustom), $"Unexpected hover for {mode} without NIN_POPUPOPEN.");
    if (!visible) return;
    var tip = icon.TrayToolTipResolved;
    bool closed = false, reopenedTooSoon = false;
    tip.Closed += (_, _) => closed = true;
    tip.Opened += (_, _) => reopenedTooSoon |= !closed;
    var change = typeof(TaskbarIcon).GetMethod("OnToolTipChange", BindingFlags.Instance | BindingFlags.NonPublic)!;
    for (int i = 0; i < 8; i++) {
        change.Invoke(icon, [false]);
        change.Invoke(icon, [true]);
        Check(!tip.IsOpen, "The shell callback must never synchronously attach a closing PopupRoot.");
    }
    WaitForHover();
    Check(closed && !reopenedTooSoon && tip.IsOpen && tip.Opacity == 1, "The last hover must reopen after WPF closes the prior window.");
    TrayToolTipLifecycle.DismissActive();
    InvokeNativeTrayMouse(icon, "MouseMove");
    icon.RaiseEvent(new RoutedEventArgs(TaskbarIcon.PreviewTrayToolTipCloseEvent));
    WaitForHover();
    Check(!icon.TrayToolTipResolved.IsOpen, "Shell close must also cancel a pending hover.");
}

static void TestProductionTrayToolTipModeLifecycleCore(bool interactiveHover) => RunSta(() => {
    Application? application = null;
    try {
        application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, };
        application.Resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri("/PowerTray;component/NotifyIconResources.xaml", UriKind.Relative),
        });
        ThemeService.ApplyCurrentResources();
        ContextMenu sharedTrayMenu = (ContextMenu)application.FindResource("SysTrayMenu");
        sharedTrayMenu.DataContext = null;
        int settingsOpenCount = 0;
        CommunityToolkit.Mvvm.Input.RelayCommand openSettingsCommand = new(() => settingsOpenCount++);
        using MainTaskBarIcon mainIcon = new();
        Check(mainIcon.DoubleClickCommand == null);
        sharedTrayMenu.DataContext = new { OpenSettingsCommand = openSettingsCommand };
        BindingOperations.GetBindingExpression(mainIcon, TaskbarIcon.DoubleClickCommandProperty)?.UpdateTarget();
        Check(ReferenceEquals(mainIcon.DoubleClickCommand, openSettingsCommand));
        InvokeNativeTrayMouse(mainIcon, "IconDoubleClick");
        Check(settingsOpenCount == 1);
        TrayIconSettingsInteraction.Detach(mainIcon);
        Check(mainIcon.DoubleClickCommand == null);
        TrayIconSettingsInteraction.Attach(mainIcon);
        double ordinaryComboWidth = (double)application.Resources["UISettingsComboWidth"];
        double trayToolTipComboWidth = (double)application.Resources["UITrayToolTipModeComboWidth"];
        Check(Math.Abs(trayToolTipComboWidth - ordinaryComboWidth - 28 * ThemeService.CurrentScale) < 0.001);
        foreach (TrayToolTipMode mode in Enum.GetValues<TrayToolTipMode>()) {
            using var sandbox = new TestSettings();
            PowerTrayUserSettings persisted = new() {
                Language = "zh-CN", ThemeMode = "light", TrayToolTipMode = TrayToolTipModePolicy.Serialize(mode),
            };
            File.WriteAllText(PowerTrayConstants.SettingsPath, JsonSerializer.Serialize(persisted));
            UserSettingsWrapper settings = new();
            Check(settings.EffectiveTrayToolTipMode == mode, $"The icon factory should freeze {mode} as the process-effective mode.");
            var liveThemeService = mode == TrayToolTipMode.PowerTrayCustom ? new ThemeService(settings) : null;
            AlertStateService alertState = new();
            LogiDeviceIconFactory iconFactory = new(Options.Create(new AppSettings()), settings, alertState);
            LocalizationService localization = new(settings);
            using LogiDeviceViewModel device = new(iconFactory, settings, localization);
            device.UpdateState(new InitMessage($"test-{mode}", $"测试设备 {mode} 😀", true, DeviceType.Mouse));
            device.UpdateState(new UpdateMessage(device.DeviceId, 73, POWER_SUPPLY_STATUS_CHARGING, 4010, DateTimeOffset.UtcNow));
            Check(device.DisplayToolTipString == LogiDeviceViewModel.FormatToolTipDetail(device.BaseDisplayName, "73%"));
            Check(device.NativeToolTipString.Contains("4.01 V", StringComparison.Ordinal));
            Check(!device.DisplayToolTipString.Contains("充电中", StringComparison.Ordinal));
            Check(!device.DisplayToolTipString.Contains(" · ", StringComparison.Ordinal));
            device.IsChecked = true;
            LogiDeviceIcon firstIcon = device.TaskbarIconForTesting
                ?? throw new InvalidOperationException($"Mode {mode} should create a tray icon through the production ViewModel path.");
            TaskbarIcon taskbarIcon = firstIcon.TaskbarIconForTesting;
            TrayToolTipRegistration registration = firstIcon.ToolTipRegistrationForTesting;
            ToolTip? resolvedCustomToolTip = null;
            BindingOperations.GetBindingExpression(taskbarIcon, TaskbarIcon.DoubleClickCommandProperty)?.UpdateTarget();
            Check(ReferenceEquals(taskbarIcon.DoubleClickCommand, openSettingsCommand), mode.ToString());
            int previousSettingsOpenCount = settingsOpenCount;
            InvokeNativeTrayMouse(taskbarIcon, "IconDoubleClick");
            Check(settingsOpenCount == previousSettingsOpenCount + 1, mode.ToString());
            switch (mode) {
                case TrayToolTipMode.Disabled:
                    Check(taskbarIcon.TrayToolTip == null);
                    Check(string.IsNullOrEmpty(taskbarIcon.ToolTipText));
                    Check(!registration.SubscribesCustomOpenEvent);
                    break;
                case TrayToolTipMode.WindowsNative:
                    BindingOperations.GetBindingExpression(taskbarIcon, TaskbarIcon.ToolTipTextProperty)?.UpdateTarget();
                    Check(taskbarIcon.TrayToolTip == null);
                    Check(!string.IsNullOrWhiteSpace(taskbarIcon.ToolTipText));
                    Check(taskbarIcon.ToolTipText.Length <= NativeTrayToolTipText.MaximumUtf16CodeUnits);
                    Check(!registration.SubscribesCustomOpenEvent);
                    break;
                case TrayToolTipMode.PowerTrayCustom:
                    Check(taskbarIcon.TrayToolTip != null);
                    Check(string.IsNullOrEmpty(taskbarIcon.ToolTipText));
                    Check(registration.SubscribesCustomOpenEvent);
                    Border customSurface = taskbarIcon.TrayToolTip as Border
                        ?? throw new InvalidOperationException("PowerTrayCustom mode should expose the production tooltip surface.");
                    var line = (Grid)customSurface.Child;
                    var customText = (TextBlock)line.Children[0];
                    var charge = (TextBlock)line.Children[1];
                    void CheckPalette(bool dark) {
                        Color background = dark ? Color.FromRgb(0x1B, 0x1F, 0x26) : Colors.White;
                        Color border = dark ? Color.FromRgb(0x34, 0x3B, 0x46) : Color.FromRgb(0xD7, 0xDE, 0xE8);
                        Color foreground = dark ? Color.FromRgb(0xF3, 0xF4, 0xF6) : Color.FromRgb(0x11, 0x18, 0x27);
                        Check(customSurface.Background is SolidColorBrush bg && bg.Color == background);
                        Check(customSurface.BorderBrush is SolidColorBrush edge && edge.Color == border);
                        Check(customText.Foreground is SolidColorBrush fg && fg.Color == foreground);
                    }
                    CheckPalette(false);
                    settings.ThemeMode = "dark";
                    CheckPalette(true);
                    settings.ThemeMode = "light";
                    CheckPalette(false);
                    settings.ThemeMode = "dark";
                    customSurface.Background = Brushes.White;
                    customSurface.BorderBrush = Brushes.White;
                    System.Windows.Documents.TextElement.SetForeground(customSurface, Brushes.Black);
                    var opening = new RoutedEventArgs(TaskbarIcon.PreviewTrayToolTipOpenEvent);
                    taskbarIcon.RaiseEvent(opening);
                    Check(opening.Handled, "Do not let the shell re-open a WPF popup that is still closing.");
                    TrayToolTipLifecycle.DismissActive();
                    CheckPalette(true);
                    resolvedCustomToolTip = taskbarIcon.TrayToolTipResolved;
                    Check(resolvedCustomToolTip is { Focusable: false, IsHitTestVisible: false });
                    void Drain() => application.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Drain();
                    Check(line.Children.Count == 2 && charge.Text == "73%");
                    foreach (var name in new[] { "PRO X2 SUPERSTRIKE Wireless Mouse", "PRO X 2 Lightspeed Gaming Headset", "办公鼠标", new string('测', 100) }) {
                        settings.SetDeviceAlias(device.DeviceId, name);
                        Drain();
                        customSurface.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        customSurface.Arrange(new Rect(customSurface.DesiredSize));
                        var natural = new TextBlock { Text = name, FontFamily = customText.FontFamily, FontSize = customText.FontSize };
                        TextOptions.SetTextFormattingMode(natural, TextFormattingMode.Display);
                        natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Check(customText.Text == name && customSurface.ActualHeight <= 40 && customSurface.ActualWidth <= 480);
                        Check(name.Length == 100 ? customText.ActualWidth < natural.DesiredSize.Width
                            : customText.ActualWidth + 1 >= natural.DesiredSize.Width, "Only oversized aliases should be trimmed.");
                        Check(charge.ActualWidth > 0 && charge.TranslatePoint(new(), line).X >= customText.ActualWidth);
                        Check(System.Windows.Automation.AutomationProperties.GetName(customSurface) ==
                            LogiDeviceViewModel.FormatToolTipDetail(name, "73%"));
                    }
                    device.UpdateState(new UpdateMessage(device.DeviceId, 4.75, POWER_SUPPLY_STATUS_DISCHARGING, 0, DateTimeOffset.UtcNow));
                    Drain();
                    Check(charge.Text == $"{4.75:0.##}%" && charge.Foreground == customSurface.FindResource("TrayMenuResolvedCriticalBrush"));
                    device.UpdateState(new UpdateMessage(device.DeviceId, -1, POWER_SUPPLY_STATUS_DISCHARGING, 0, DateTimeOffset.UtcNow));
                    Drain();
                    Check(charge.Text == localization["BatteryUnknown"]);
                    GC.KeepAlive(liveThemeService);
                    break;
            }
            device.MarkOffline();
            Check(device.TaskbarIconForTesting == null, $"Mode {mode} must remove the tray icon through the production OFFLINE path.");
            Check(firstIcon.TaskbarIconForTesting.DoubleClickCommand == null, $"Mode {mode} must detach the settings command during icon disposal.");
            if (resolvedCustomToolTip != null) {
                Check(resolvedCustomToolTip is { IsOpen: false, Content: null, DataContext: null });
            }
            device.MarkPresence();
            LogiDeviceIcon recreatedIcon = device.TaskbarIconForTesting
                ?? throw new InvalidOperationException($"Mode {mode} should recreate the tray icon when the device returns online.");
            Check(!ReferenceEquals(firstIcon, recreatedIcon), $"Mode {mode} should create a fresh icon after OFFLINE recovery.");
            if (interactiveHover) TestTrayHoverWithoutShellOpen(recreatedIcon.TaskbarIconForTesting, mode);
        }
        DeviceUpdateRegressionTests.RunOnDispatcher();
    } finally { application?.Shutdown(); }
}, timeoutSeconds: 30);

static void TestLowBatteryAlertIcons() {
    HashSet<string> fingerprints = [];
    foreach (DeviceType deviceType in new[] { DeviceType.Mouse, DeviceType.Keyboard, DeviceType.Headset }) {
        LogiDevice device = new() {
            DeviceType = deviceType, BatteryPercentage = 5, PowerSupplyStatus = POWER_SUPPLY_STATUS_DISCHARGING,
        };
        using System.Drawing.Bitmap bitmap = BatteryIconDrawing.CreateAlertBitmap(device);
        int alertRedPixels = 0, devicePixels = 0;
        for (int y = 0; y < bitmap.Height; y++) {
            for (int x = 0; x < bitmap.Width; x++) {
                System.Drawing.Color pixel = bitmap.GetPixel(x, y);
                bool isAlertRed = pixel.A > 0 && pixel.R >= 0xD0 && pixel.G <= 0x40 && pixel.B <= 0x50;
                if (isAlertRed) alertRedPixels++;
                else if (pixel.A > 0) devicePixels++;
            }
        }
        Check(alertRedPixels > 0, $"{deviceType} alert icon should contain a red battery layer.");
        Check(devicePixels > 0, $"{deviceType} alert icon should retain its themed device glyph.");
        using MemoryStream encoded = new();
        bitmap.Save(encoded, System.Drawing.Imaging.ImageFormat.Png);
        fingerprints.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(encoded.ToArray())));
    }
    Check(fingerprints.Count == 3);
}

static void CheckTrayPalette(SolidColorBrush background, SolidColorBrush foreground, bool light) {
    Check(background.Color == (light ? Colors.White : Color.FromRgb(0x18, 0x1B, 0x21)));
    Check(foreground.Color == (light ? Color.FromRgb(0x11, 0x18, 0x27) : Color.FromRgb(0xF3, 0xF4, 0xF6)));
}

static void TestTrayMenuPaletteUsesApplicationThemeColors() {
    ResourceDictionary resources = new();
    SolidColorBrush frozenTarget = new(Colors.White);
    frozenTarget.Freeze();
    resources["TrayMenuResolvedBackgroundBrush"] = frozenTarget;
    foreach (bool light in new[] { false, true }) {
        ThemeService.ApplyTrayMenuPalette(resources, light);
        var background = (SolidColorBrush)resources["TrayMenuResolvedBackgroundBrush"];
        Check(!ReferenceEquals(background, frozenTarget));
        CheckTrayPalette(background, (SolidColorBrush)resources["TrayMenuResolvedForegroundBrush"], light);
    }
}

static void TestTrayMenuDictionaryDoesNotShadowApplicationPalette() => RunSta(() => {
    Application application = new();
    ThemeService.ApplyTrayMenuPalette(application.Resources, light: false);
    application.Resources["UIFontFamily"] = new FontFamily("Segoe UI");
    application.Resources["UIMenuFontSize"] = 12.5;
    ResourceDictionary dictionary = new() { Source = new Uri("/PowerTray;component/NotifyIconResources.xaml", UriKind.Relative) };
    application.Resources.MergedDictionaries.Add(dictionary);
    Check(!dictionary.Contains("TrayMenuResolvedBackgroundBrush"));
    Check(!dictionary.Contains("TrayMenuResolvedForegroundBrush"));
    ContextMenu menu = (ContextMenu)dictionary["SysTrayMenu"];
    SolidColorBrush BrushFor(string part) => (SolidColorBrush)menu.TryFindResource($"TrayMenuResolved{part}Brush");
    CheckTrayPalette(BrushFor("Background"), BrushFor("Foreground"), light: false);
    SolidColorBrush frozenBackground = new(Colors.White);
    frozenBackground.Freeze();
    menu.Resources["TrayMenuResolvedBackgroundBrush"] = frozenBackground;
    TrayContextMenuPlacement.RefreshThemeResources(menu, light: false);
    var darkBackground = BrushFor("Background");
    var darkForeground = BrushFor("Foreground");
    MenuItem devicesMenu = (MenuItem)menu.Items[0];
    menu.ApplyTemplate();
    devicesMenu.ApplyTemplate();
    Check(devicesMenu.MaxHeight == 112);
    ScrollViewer CreateDeviceScrollViewer(int itemCount) {
        MenuItem testMenu = new() {
            Style = (Style)dictionary["TrayMenuItemStyle"], MaxHeight = devicesMenu.MaxHeight,
            ItemsSource = Enumerable.Range(1, itemCount).Select(index => $"Device {index}").ToArray(),
        };
        testMenu.ApplyTemplate();
        return testMenu.Template.FindName("SubmenuScrollViewer", testMenu) as ScrollViewer
            ?? throw new InvalidOperationException("Tray submenu template must expose its scroll viewer for validation.");
    }

    for (int count = 0; count <= 5; count++) {
        var viewer = CreateDeviceScrollViewer(count);
        Check(viewer.MaxHeight == 112);
        var expected = count < 5 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        Check(viewer.VerticalScrollBarVisibility == expected, $"Device count {count}");
    }
    ScrollBar trayScrollBar = new() { Style = (Style)dictionary["TrayMenuScrollBarStyle"] };
    Check(trayScrollBar.Width == 9);
    Check(ReferenceEquals(trayScrollBar.Template, dictionary["TrayMenuVerticalScrollBarTemplate"]));
    Check(!ReferenceEquals(darkBackground, frozenBackground));
    CheckTrayPalette(darkBackground, darkForeground, light: false);
    Check(((SolidColorBrush)menu.Background).Color == darkBackground.Color);
    Check(((SolidColorBrush)devicesMenu.Foreground).Color == darkForeground.Color);
    TrayContextMenuPlacement.RefreshThemeResources(menu, light: true);
    var lightBackground = BrushFor("Background");
    var lightForeground = BrushFor("Foreground");
    CheckTrayPalette(lightBackground, lightForeground, light: true);
    Check(((SolidColorBrush)menu.Background).Color == lightBackground.Color);
    Check(((SolidColorBrush)devicesMenu.Foreground).Color == lightForeground.Color);
    application.Shutdown();
});

static async Task TestDeferredOfflineGateDelaysOffline() {
    List<string> emitted = [];
    using DeferredOfflineGate gate = new();
    gate.BeginDeferral("testHotplug", TimeSpan.FromMilliseconds(40));
    bool deferred = gate.TryDefer(new DeviceOfflineMessage("device-1"), message => emitted.Add(message.deviceId));
    Check(deferred, "Offline message should be deferred during the grace window.");
    Check(emitted.Count == 0);
    await Task.Delay(120);
    Check(emitted.Count == 1 && emitted[0] == "device-1", "Deferred offline message should be emitted after the grace window.");
}

static async Task TestDeferredOfflineGateCancelsOffline() {
    List<string> emitted = [];
    using DeferredOfflineGate gate = new();
    gate.BeginDeferral("testHotplug", TimeSpan.FromMilliseconds(80));
    bool deferred = gate.TryDefer(new DeviceOfflineMessage("device-2"), message => emitted.Add(message.deviceId));
    bool cancelled = gate.Cancel("device-2");
    Check(deferred);
    Check(cancelled, "Pending deferred offline message should be cancellable by device id.");
    await Task.Delay(160);
    Check(emitted.Count == 0, "Cancelled deferred offline message should never be emitted.");
}

static void TestDeferredOfflineGatePassesThroughOutsideGraceWindow() {
    List<string> emitted = [];
    using DeferredOfflineGate gate = new();
    bool deferred = gate.TryDefer(new DeviceOfflineMessage("device-3"), message => emitted.Add(message.deviceId));
    Check(!deferred, "Offline message should not be deferred outside the grace window.");
    Check(emitted.Count == 0);
}

static async Task TestRediscoverySchedulerPreservesRequestDuringActivePass() {
    TaskCompletionSource firstPassEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource releaseFirstPass = new(TaskCreationOptions.RunContinuationsAsynchronously);
    SemaphoreSlim passLock = new(1, 1);
    List<string> reasons = [];
    using RediscoveryScheduler scheduler = new(async (reason, _, cancellationToken) => {
        await passLock.WaitAsync(cancellationToken);
        try {
            lock (reasons) reasons.Add(reason);
            if (reason == "active") {
                firstPassEntered.TrySetResult();
                await releaseFirstPass.Task.WaitAsync(cancellationToken);
            }
            return false;
        } finally { passLock.Release(); }
    }, CancellationToken.None, [TimeSpan.Zero]);
    Task active = scheduler.RunNowAsync("active", CancellationToken.None);
    await firstPassEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Task queued = scheduler.ScheduleLatest(TimeSpan.Zero, "queued");
    releaseFirstPass.TrySetResult();
    await Task.WhenAll(active, queued).WaitAsync(TimeSpan.FromSeconds(2));
    Check(reasons.SequenceEqual(["active", "queued"]));
}

static async Task TestRediscoveryArrivalBurstRunsEveryBoundedAttempt() {
    Check(RediscoveryScheduler.DefaultRetrySchedule.Select(d => d.TotalMilliseconds)
        .SequenceEqual([0d, 300, 1000, 2500, 5000]));
    List<bool> retryModes = [];
    using RediscoveryScheduler scheduler = new((_, retryIncompleteOnly, _) => {
        retryModes.Add(retryIncompleteOnly);
        if (retryModes.Count == 1) throw new InvalidOperationException("transient arrival race");
        return Task.FromResult(false);
    }, CancellationToken.None, [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]);
    await scheduler.RestartArrivalBurst("arrival").WaitAsync(TimeSpan.FromSeconds(2));
    Check(retryModes.Count == 3,
        "Arrival recovery must retain every bounded attempt even when an early pass fails or sees no incomplete session.");
    Check(retryModes.SequenceEqual([false, true, true]));
}

static async Task TestRediscoveryIncompleteRetryStopsAfterRecovery() {
    List<bool> retryModes = [];
    using RediscoveryScheduler scheduler = new((_, retryIncompleteOnly, _) => {
        retryModes.Add(retryIncompleteOnly);
        return Task.FromResult(retryModes.Count < 2);
    }, CancellationToken.None, [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]);
    await scheduler.RunIncompleteRetryAsync("emptySession", CancellationToken.None);
    Check(retryModes.Count == 2, "Incomplete-session recovery should stop once every session has a known device.");
    Check(retryModes.All(retryOnly => retryOnly), "Incomplete-session recovery must never refresh healthy sessions.");
}

static void TestHidSessionRecoveryPolicy() {
    // Only confirmed direct devices bypass the receiver grace period.
    Check(HidSessionRecoveryPolicy.ShouldBypassOfflineDeferral(false, [0x00]));
    Check(HidSessionRecoveryPolicy.ShouldBypassOfflineDeferral(false, [0xFF]));
    Check(!HidSessionRecoveryPolicy.ShouldBypassOfflineDeferral(true, [0xFF]));
    Check(!HidSessionRecoveryPolicy.ShouldBypassOfflineDeferral(false, [0x01, 0x02]));
    Check(HidSessionRecoveryPolicy.ShouldEmitBypassedOffline(false, false));
    Check(HidSessionRecoveryPolicy.ShouldEmitBypassedOffline(true, true));
    Check(!HidSessionRecoveryPolicy.ShouldEmitBypassedOffline(true, false));
}

static void TestRediscoveryPassPrioritizesCreatedSessions() {
    string[] sessions = ["reused-a", "created-a", "reused-b", "created-b"];
    IReadOnlyList<string> ordered = RediscoveryPassPolicy.PrioritizeCreated(sessions, ["created-a", "created-b"]);
    Check(ordered.SequenceEqual(["created-a", "created-b", "reused-a", "reused-b"]));
    Check(ReferenceEquals(sessions, RediscoveryPassPolicy.PrioritizeCreated(sessions, Array.Empty<string>())));
}

static void TestHidCommandAttemptPolicy() {
    Check(HidCommandAttemptPolicy.GetAttempts(false, 1) == 1);
    Check(HidCommandAttemptPolicy.GetAttempts(false, null) == 2);
    Check(HidCommandAttemptPolicy.GetAttempts(true, 1) == 2, "C54D short-report recovery");
    // Exclude optimistic cache probes and receiver-register traffic.
    Check(HidCommandAttemptPolicy.ShouldUseC54dRecovery(true, true, true, true, 7, 0x10, 0x01));
    Check(!HidCommandAttemptPolicy.ShouldUseC54dRecovery(false, true, true, true, 7, 0x10, 0x01));
    Check(!HidCommandAttemptPolicy.ShouldUseC54dRecovery(true, true, true, true, 7, 0x10, 0xFF));
}

static void TestDeviceTransportPolicy() {
    Check(DeviceTransportPolicy.GetPresenceConfirmationAttempts(1) == 2);
    Check(DeviceTransportPolicy.GetPresenceConfirmationAttempts(3) == 3);
    Check(!DeviceTransportPolicy.ShouldSignalOffline(1, 3));
    Check(!DeviceTransportPolicy.ShouldSignalOffline(2, 3));
    Check(DeviceTransportPolicy.ShouldSignalOffline(3, 3));

    BatteryUpdateReturn unchanged = new(50, POWER_SUPPLY_STATUS_DISCHARGING, 3900);
    Check(!DeviceTransportPolicy.ShouldPublishUpdate(false, false, unchanged, unchanged));
    Check(DeviceTransportPolicy.ShouldPublishUpdate(false, true, unchanged, unchanged),
        "Offline recovery must publish even when battery data is unchanged.");
    Check(DeviceTransportPolicy.ShouldPublishUpdate(true, false, unchanged, unchanged));
}

static void TestNativeSettingsValidation() {
    Check(new NativeDeviceManagerSettings() is {
        PresencePeriod: 15, PollPeriod: 600, DischargingPollPeriod: 300,
        ChargingPollPeriod: 60, LowBatteryPollPeriod: 60, LowBatteryPollThreshold: 20
    });
    NativeDeviceManagerSettings settings = new() {
        RetryTime = -1, PollPeriod = int.MaxValue, DischargingPollPeriod = int.MaxValue, ChargingPollPeriod = int.MaxValue,
        LowBatteryPollPeriod = int.MaxValue, LowBatteryPollThreshold = int.MaxValue, PresencePeriod = 1,
        ConsecutiveFailureThreshold = 99, DisabledDevices = ["", "  ", "g733", "G733"],
    };
    Check(settings is {
        RetryTime: 1, PollPeriod: 86400, DischargingPollPeriod: 86400, ChargingPollPeriod: 86400,
        LowBatteryPollPeriod: 86400, LowBatteryPollThreshold: 100, PresencePeriod: 15, ConsecutiveFailureThreshold: 10
    });
    Check(settings.DisabledDevices.SequenceEqual(["g733"], StringComparer.OrdinalIgnoreCase));
}

static void TestCenturionFrameValidation() {
    byte[] payload = [0x01, 0x02, 0x03];
    byte[] frame = CenturionFrameCodec.BuildFrame(CenturionFrameCodec.ReportId, null, payload);
    Check(CenturionFrameCodec.TryExtractPayload(frame, out byte reportId, out byte? address, out byte[] extracted));
    Check(reportId == CenturionFrameCodec.ReportId && address == null && extracted.SequenceEqual(payload));

    byte[] malformed = (byte[])frame.Clone();
    malformed[1] = 63;
    Check(!CenturionFrameCodec.TryExtractPayload(malformed, out _, out _, out _));
    AssertThrows<ArgumentOutOfRangeException>(() => CenturionFrameCodec.BuildFrame(CenturionFrameCodec.AddressedReportId, 1, new byte[61]), "Oversized addressed payloads must be rejected.");
}

static void TestCenturionConnectionNotificationDecode() {
    const byte bridge = 3, normal = CenturionFrameCodec.ReportId, addressed = CenturionFrameCodec.AddressedReportId;
    static CenturionConnectionState? Decode(byte[] frame, byte report = normal, byte? address = null) =>
        CenturionConnectionNotificationCodec.TryDecode(frame, report, address, bridge, out var state) ? state : null;
    static byte[] Frame(params byte[] payload) => CenturionFrameCodec.BuildFrame(normal, null, payload);
    var connected = Frame(bridge, 0, 0, 1);
    Check(Decode(connected) == CenturionConnectionState.Connected);
    Check(Decode(Frame(bridge, 0, 0, 0)) == CenturionConnectionState.Disconnected);
    Check(Decode(Frame(bridge, 0, 0xA0, 2)) == CenturionConnectionState.Connected, "Ignore the type nibble.");
    Check(Decode(Frame(4, 0, 0, 1)) == null, "Wrong bridge");
    Check(Decode(Frame(bridge, 1, 0, 1)) == null, "Solicited response");
    byte[] frame = CenturionFrameCodec.BuildFrame(addressed, 0x2A, [bridge, 0, 0, 1]);
    Check(Decode(frame, addressed, 0x2A) == CenturionConnectionState.Connected);
    Check(Decode(frame, addressed, 0x2B) == null);
    Check(Decode(connected, addressed) == null);
    Check(Decode(Frame(bridge, 0x10, 0, 1)) == null, "Wrong function");
    Check(Decode(Frame(bridge, 0, 0)) == null, "Truncated payload");
}

static void TestCenturionBridgeNotificationDecode() {
    const byte bridge = 3, battery = 5, normal = CenturionFrameCodec.ReportId, addressed = CenturionFrameCodec.AddressedReportId;
    static byte[] Frame(byte length, byte sender, byte function, byte? address = null) =>
        CenturionFrameCodec.BuildFrame(address.HasValue ? addressed : normal, address,
            [bridge, 0x10, 0, length, sender, battery, function, 84, 84, 0]);
    Check(CenturionBridgeNotificationCodec.TryDecode(Frame(6, 0xFF, 0), normal, null, bridge, out var notification));
    Check(notification is { FeatureIndex: battery, Function: 0 } && notification.Data is [84, 84, 0]);
    Check(!CenturionBridgeNotificationCodec.TryDecode(Frame(6, 0, 0x0A), normal, null, bridge, out _));
    Check(!CenturionBridgeNotificationCodec.TryDecode(Frame(7, 0xFF, 0), normal, null, bridge, out _));
    Check(!CenturionBridgeNotificationCodec.TryDecode(Frame(6, 0xFF, 0, 0x2A), addressed, 0x2B, bridge, out _));
}

static void TestCenturionFeatureMetadataDecode() {
    IReadOnlyList<CenturionFeatureDescriptor> bulk = CenturionFeatureSetCodec.DecodeEntries(
        [0x02, 0x01, 0x04, 0x02, 0x01, 0x01, 0x08, 0x01, 0x05],
        0x05);
    Check(bulk.Count == 2 &&
        bulk[0] == new CenturionFeatureDescriptor(0x0104, 0x05, 0x02, 0x01) &&
        bulk[1] == new CenturionFeatureDescriptor(0x0108, 0x06, 0x01, 0x05));

    IReadOnlyList<CenturionFeatureDescriptor> last = CenturionFeatureSetCodec.DecodeEntries([0x00, 0x06, 0x36, 0x00, 0x01], 0x09);
    Check(last.Count == 1 && last[0] == new CenturionFeatureDescriptor(0x0636, 0x09, 0x00, 0x01));
}

static void TestCenturionReadOnlyDeviceInfoDecode() {
    Check(CenturionDeviceInfoCodec.TryDecodeHardware(
            [0x02, 0x07, 0x0A, 0xF7],
            out CenturionHardwareInfo? hardware) &&
        hardware == new CenturionHardwareInfo(0x02, 0x07, 0x0AF7),
        "Centurion hardware information should decode model, revision, and product id.");
    Check(CenturionDeviceInfoCodec.TryDecodeFirmware(
            [0x01, 0x00, 0x02, 0x07, 0x03, (byte)'A', (byte)'B', (byte)'C'],
            out CenturionFirmwareInfo? firmware) &&
        firmware == new CenturionFirmwareInfo(0x01, "ABC", "2.07"));
    Check(!CenturionDeviceInfoCodec.TryDecodeFirmware([0x01, 0x00, 0x02, 0x07, 0x08, (byte)'A'], out _));
}

static void TestCenturionEndpointCandidatePolicy() {
    HidEndpointInfo unknownCenturion = new("unknown-centurion", Guid.NewGuid(), 0x046D, 0x0C01, 0x0100, "Logitech",
        "Future Centurion Device", null, "path-hash", "opened", 0xFFA0, 0x01, 3, HidppMessageType.CENTURION);
    Check(KnownLogitechDevices.IsCenturionEndpointCandidate(unknownCenturion));
    Check(!KnownLogitechDevices.TryGetCenturionReportId(unknownCenturion.ProductId, out _));
    Check(KnownLogitechDevices.TryGetCenturionReportId(0x0AF7, out byte proX2ReportId) &&
        proX2ReportId == CenturionFrameCodec.ReportId &&
        KnownLogitechDevices.TryGetCenturionReportId(0x0B18, out byte g522ReportId) &&
        g522ReportId == CenturionFrameCodec.AddressedReportId);
    Check(!KnownLogitechDevices.IsCenturionEndpointCandidate(unknownCenturion with { UsagePage = 0xFF00, }));
}

static void TestDiagnosticsPrivacyScope() {
    Guid containerId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    HidEndpointInfo logitech = new("logitech-path", containerId, 0x046D, 0xC547, 0x0100, "Logitech", "Receiver",
        "serial-hash", "path-hash", "openFailed", 0xFF00, 0x01, 2, HidppMessageType.NONE);
    HidEndpointInfo otherVendor = new("other-path", Guid.NewGuid(), 0x1234, 0x5678, 0x0100, "Other", "Security Key",
        "other-serial", "other-path-hash", "openFailed", 0xF1D0, 0x01, 1, HidppMessageType.NONE);

    NativeDiagnosticsStore.BeginDiscovery([logitech, otherVendor]);
    string json = NativeDiagnosticsStore.GetJson();
    Check(!json.Contains(containerId.ToString("N"), StringComparison.OrdinalIgnoreCase));
    Check(!json.Contains("Security Key", StringComparison.OrdinalIgnoreCase));
    Check(json.Contains("containerIdHash", StringComparison.OrdinalIgnoreCase));
    Check(json.Contains("groupKeyHash", StringComparison.OrdinalIgnoreCase));
}

static async Task TestDirectionalNamedPipeIpcAsync() {
    ServiceCollection uiServices = new();
    uiServices.AddLGSMessagePipe(hostAsServer: true);
    ServiceCollection hidServices = new();
    hidServices.AddLGSMessagePipe(hostAsServer: false);
    await using ServiceProvider uiProvider = uiServices.BuildServiceProvider();
    await using ServiceProvider hidProvider = hidServices.BuildServiceProvider();

    var uiSubscriber = uiProvider.GetRequiredService<IDistributedSubscriber<IPCMessageType, IPCMessage>>();
    var uiPublisher = uiProvider.GetRequiredService<IDistributedPublisher<IPCMessageRequestType, IPCRequestMessage>>();
    var hidPublisher = hidProvider.GetRequiredService<IDistributedPublisher<IPCMessageType, IPCMessage>>();
    var hidSubscriber = hidProvider.GetRequiredService<IDistributedSubscriber<IPCMessageRequestType, IPCRequestMessage>>();

    TaskCompletionSource<IPCMessage> heartbeatReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource<IPCRequestMessage> requestReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    await using IAsyncDisposable messageSubscription = await uiSubscriber.SubscribeAsync(IPCMessageType.HEARTBEAT,
        message => heartbeatReceived.TrySetResult(message));
    await using IAsyncDisposable requestSubscription = await hidSubscriber.SubscribeAsync(
        IPCMessageRequestType.NATIVE_HEALTH_CHECK_REQUEST,
        request => requestReceived.TrySetResult(request));

    HeartbeatMessage heartbeat = new(1234, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "running");
    NativeHealthCheckRequestMessage request = new("directional-ipc-test");
    await hidPublisher.PublishAsync(IPCMessageType.HEARTBEAT, heartbeat);
    await uiPublisher.PublishAsync(IPCMessageRequestType.NATIVE_HEALTH_CHECK_REQUEST, request);

    IPCMessage receivedHeartbeat = await heartbeatReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
    IPCRequestMessage receivedRequest = await requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(receivedHeartbeat is HeartbeatMessage);
    Check(receivedRequest is NativeHealthCheckRequestMessage);
}

static void TestIpcSessionAuthentication() {
    IpcSessionContext.SetToken(new string('a', 64));

    InitMessage valid = new("device-1", "Test", true, DeviceType.Mouse);
    IpcSessionContext.Sign(IPCMessageType.INIT, valid);
    Check(!string.IsNullOrEmpty(valid.authTag));
    Check(!valid.authTag.Equals(new string('a', 64), StringComparison.OrdinalIgnoreCase));
    Check(IpcSessionContext.Validate(IPCMessageType.INIT, valid));
    Check(!IpcSessionContext.Validate(IPCMessageType.INIT, valid));

    UpdateMessage tampered = new("device-1", 50, POWER_SUPPLY_STATUS_DISCHARGING, 3900, DateTimeOffset.UtcNow);
    IpcSessionContext.Sign(IPCMessageType.UPDATE, tampered);
    tampered.batteryPercentage = 5;
    Check(!IpcSessionContext.Validate(IPCMessageType.UPDATE, tampered));

    DeviceOfflineMessage wrongType = new("device-1");
    IpcSessionContext.Sign(IPCMessageType.OFFLINE, wrongType);
    Check(!IpcSessionContext.Validate(IPCMessageType.INIT, wrongType));

    (IPCMessageRequestType Type, IPCRequestMessage Request)[] requests = [
        (IPCMessageRequestType.NATIVE_DIAGNOSTICS_REQUEST, new NativeDiagnosticsRequestMessage("diagnostics")),
        (IPCMessageRequestType.NATIVE_REDISCOVER_REQUEST, new NativeRediscoverRequestMessage("rediscover")),
        (IPCMessageRequestType.NATIVE_HEALTH_CHECK_REQUEST, new NativeHealthCheckRequestMessage("health")),
        (IPCMessageRequestType.BATTERY_UPDATE_REQUEST, new BatteryUpdateRequestMessage())
    ];
    foreach (var (type, request) in requests) {
        IpcSessionContext.Sign(type, request);
        Check(IpcSessionContext.Validate(type, request), type.ToString());
    }
    NativeRediscoverResponseMessage rediscoverResponse = new("rediscover-response");
    IpcSessionContext.Sign(IPCMessageType.NATIVE_REDISCOVER_RESPONSE, rediscoverResponse);
    Check(IpcSessionContext.Validate(IPCMessageType.NATIVE_REDISCOVER_RESPONSE, rediscoverResponse));

    // These bytes encode the original union discriminants and integer field keys.
    string fields = "9DA178" + string.Concat(Enumerable.Repeat("C0", 9)) + "A16E07A174";
    IPCMessage offline = new DeviceOfflineMessage("x") { nonce = "n", issuedAtUnixMilliseconds = 7, authTag = "t" };
    IPCRequestMessage health = new NativeHealthCheckRequestMessage("x") { nonce = "n", issuedAtUnixMilliseconds = 7, authTag = "t" };
    Check(Convert.ToHexString(MessagePack.MessagePackSerializer.Serialize(offline)) == "9202" + fields &&
        Convert.ToHexString(MessagePack.MessagePackSerializer.Serialize(health)) == "9203" + fields,
        "Event and request envelopes must retain their legacy MessagePack layout.");

    IpcSessionContext.Sign(IPCMessageType.OFFLINE, offline);
    byte[] serialized = MessagePack.MessagePackSerializer.Serialize(offline);
    int accepted = 0;
    Parallel.For(0, 32, _ => {
        var copy = MessagePack.MessagePackSerializer.Deserialize<IPCMessage>(serialized);
        if (IpcSessionContext.Validate(IPCMessageType.OFFLINE, copy)) Interlocked.Increment(ref accepted);
    });
    Check(accepted == 1);
    IpcSessionContext.Sign(IPCMessageType.OFFLINE, offline);
    IpcSessionContext.CreateAndSetToken();
    Check(!IpcSessionContext.Validate(IPCMessageType.OFFLINE, offline));

    InitMessage malformed = new("device-2", "Malformed", true, DeviceType.Mouse);
    malformed.nonce = null!;
    malformed.authTag = null!;
    Check(!IpcSessionContext.Validate(IPCMessageType.INIT, malformed));

    foreach (long invalid in new[] { long.MinValue, long.MaxValue }) {
        InitMessage extreme = new(invalid < 0 ? "device-3" : "device-4",
            invalid < 0 ? "Minimum timestamp" : "Maximum timestamp", true, DeviceType.Mouse);
        IpcSessionContext.Sign(IPCMessageType.INIT, extreme);
        extreme.issuedAtUnixMilliseconds = invalid;
        Check(!IpcSessionContext.Validate(IPCMessageType.INIT, extreme), $"Timestamp {invalid}");
    }
}

static async Task TestUpdaterDetachedSignatureVerificationAsync() {
    byte[] checksumBytes = System.Text.Encoding.UTF8.GetBytes("PowerTray signed checksum fixture\n");
    using System.Security.Cryptography.ECDsa signer =
        System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    string fixturePublicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
    byte[] signatureBytes = signer.SignData(checksumBytes, System.Security.Cryptography.HashAlgorithmName.SHA256,
        System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    Check(await UpdateService.VerifyChecksumSignatureAsync(checksumBytes, signatureBytes, fixturePublicKey));
    checksumBytes[0] ^= 0x01;
    Check(!await UpdateService.VerifyChecksumSignatureAsync(checksumBytes, signatureBytes, fixturePublicKey));
    Check(!await UpdateService.VerifyChecksumSignatureAsync(checksumBytes, signatureBytes),
        "A signature from a non-production key must not validate against the pinned release key.");
}

static async Task TestUpdaterFileHashVerificationAsync() {
    string path = Path.Combine(Path.GetTempPath(), $"PowerTray-update-test-{Guid.NewGuid():N}.bin");
    try {
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([1, 2, 3, 4])).ToLowerInvariant();
        Check(await UpdateService.VerifyFileHashAsync(path, expected));
        await File.WriteAllBytesAsync(path, [1, 2, 3, 5]);
        Check(!await UpdateService.VerifyFileHashAsync(path, expected));
    } finally { if (File.Exists(path)) File.Delete(path); }
}

static void TestUpdaterTrustedHosts() {
    Check(UpdateService.IsTrustedDownloadUri("https://github.com/JumpTwiceShou/PowerTray/releases/download/v1/PowerTraySetup.exe"), "GitHub HTTPS release URLs should be trusted.");
    Check(UpdateService.IsTrustedDownloadUri("https://release-assets.githubusercontent.com/example"), "GitHub release asset CDN should be trusted.");
    Check(!UpdateService.IsTrustedDownloadUri("http://github.com/example"), "HTTP update URLs must be rejected.");
    Check(!UpdateService.IsTrustedDownloadUri("https://github.com.evil.example/file"), "Lookalike update hosts must be rejected.");
    Check(!UpdateService.IsTrustedDownloadUri("https://user@github.com/file"), "Update URLs with embedded credentials must be rejected.");
}

static void TestEndpointReceiverIdentityValidation() {
    Guid containerId = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
    HidEndpointInfo invalidSerial = new("path", containerId, 0x046D, 0xC547, 0x0100, "Logitech", "Receiver",
        string.Empty, "path-hash", "opened", 0xFF00, 0x01, 2, HidppMessageType.SHORT);
    Check(invalidSerial.ReceiverStableId == $"container:{containerId:N}");

    HidEndpointInfo validSerial = new("path", containerId, 0x046D, 0xC547, 0x0100, "Logitech", "Receiver",
        "serial-hash", "path-hash", "opened", 0xFF00, 0x01, 2, HidppMessageType.SHORT);
    Check(validSerial.ReceiverStableId == "serial:serial-hash");
}

static void TestHidDeviceIndexCache() {
    HidDeviceIndexCache.ClearForTests();
    try {
        Guid containerId = Guid.Parse("a5b4c3d2-e1f0-4a5b-8c7d-6e5f4a3b2c1d");
        HidEndpointInfo first = new("path-a", containerId, 0x046D, 0xCAFE, 0x0100, "Logitech", "Device",
            "stable-serial", "path-hash-a", "opened", 0xFF00, 0x01, 2, HidppMessageType.SHORT);
        var movedPath = first with { Path = "path-b", PathHash = "path-hash-b" };
        HidEndpointInfo differentDevice = first with {
            Path = "path-c", SerialNumberHash = "different-serial", PathHash = "path-hash-c",
        };
        HidEndpointInfo invalidIndexDevice = first with { ProductId = 0xCAFF, SerialNumberHash = "invalid-index", };
        HidEndpointInfo unstableIdentity = first with { ContainerId = Guid.Empty, SerialNumberHash = null, };
        Check(HidDeviceIndexCache.RememberDirect(first, 0xFF));
        Check(HidDeviceIndexCache.TryGetDirect(movedPath, out byte cachedIndex) && cachedIndex == 0xFF);
        Check(!HidDeviceIndexCache.TryGetDirect(differentDevice, out _));
        Check(!HidDeviceIndexCache.RememberDirect(invalidIndexDevice, 0x01) &&
            !HidDeviceIndexCache.TryGetDirect(invalidIndexDevice, out _));
        Check(!HidDeviceIndexCache.RememberDirect(unstableIdentity, 0x00) &&
            !HidDeviceIndexCache.TryGetDirect(unstableIdentity, out _));
        Check(HidDeviceIndexCache.RememberReceiverSlot(first, 0x03) &&
            HidDeviceIndexCache.RememberReceiverSlot(movedPath, 0x01));
        Check(HidDeviceIndexCache.GetReceiverSlots(first).SequenceEqual([(byte)0x01, (byte)0x03]));
        Check(!HidDeviceIndexCache.TryGetDirect(first, out _));
        Check(!HidDeviceIndexCache.RememberReceiverSlot(first, 0x00) &&
            !HidDeviceIndexCache.RememberReceiverSlot(first, 0xFF));
        Check(!HidDeviceIndexCache.RememberReceiverSlot(unstableIdentity, 0x01));
        Check(HidDeviceIndexCache.RememberDirect(first, 0x00) && HidDeviceIndexCache.GetReceiverSlots(first).Count == 0);
    } finally { HidDeviceIndexCache.ClearForTests(); }
}

static void TestPersistentReceiverIdentity() {
    string tempDirectory = Path.Combine(Path.GetTempPath(), "PowerTray.Tests", Guid.NewGuid().ToString("N"));
    string storePath = Path.Combine(tempDirectory, "identities.json");
    Environment.SetEnvironmentVariable("POWERTRAY_TEST_IDENTITY_STORE", storePath);
    PersistentDeviceIdentityStore.ResetForTests();
    try {
        static HidppDeviceIdentity Read(byte slot, string path) => HidppDeviceIdentity.FromDeviceInformation(
            "Test Device", 0xC547, slot, 2, "receiver:stable", path, null, null, null, null);
        var first = Read(1, "path-a");
        Check(first.Identifier == Read(1, "path-b").Identifier);
        Check(first.Identifier != Read(2, "path-a").Identifier);
        Check(first.Source == "receiverPairingSlot");
    } finally {
        PersistentDeviceIdentityStore.ResetForTests();
        Environment.SetEnvironmentVariable("POWERTRAY_TEST_IDENTITY_STORE", null);
        if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true);
    }
}

static void TestSettingsFileStore() {
    string tempDirectory = Path.Combine(Path.GetTempPath(), $"PowerTray-settings-test-{Guid.NewGuid():N}");
    string settingsPath = Path.Combine(tempDirectory, "settings.json");
    try {
        SettingsFileStore.WriteAtomic(settingsPath, "{\"generation\":1}");
        SettingsFileStore.WriteAtomic(settingsPath, "{\"generation\":2}");
        Check(File.ReadAllText(settingsPath).Contains("\"generation\":2", StringComparison.Ordinal));
        Check(File.Exists(settingsPath + ".bak"));
        Check(File.ReadAllText(settingsPath + ".bak").Contains("\"generation\":1", StringComparison.Ordinal));
        Parallel.For(0, 32, index => SettingsFileStore.WriteAtomic(settingsPath, $"{{\"generation\":{index}}}"));
        using JsonDocument finalSettings = JsonDocument.Parse(File.ReadAllText(settingsPath));
        Check(finalSettings.RootElement.TryGetProperty("generation", out _));
        Check(Directory.GetFiles(tempDirectory, "settings.json.*.tmp").Length == 0);
        SettingsSaveCoordinator coordinator = new();
        int currentGeneration = 1;
        string? persistedContent = null;
        using ManualResetEventSlim firstSnapshotCaptured = new(false);
        using ManualResetEventSlim allowFirstSnapshotToContinue = new(false);
        Task firstSave = Task.Run(() => coordinator.Save(() => {
                int capturedGeneration = Volatile.Read(ref currentGeneration);
                firstSnapshotCaptured.Set();
                allowFirstSnapshotToContinue.Wait();
                return $"{{\"generation\":{capturedGeneration}}}";
            },
            content => persistedContent = content));
        Check(firstSnapshotCaptured.Wait(TimeSpan.FromSeconds(5)));
        Volatile.Write(ref currentGeneration, 2);
        Task secondSave = Task.Run(() => coordinator.Save(
            () => $"{{\"generation\":{Volatile.Read(ref currentGeneration)}}}",
            content => persistedContent = content));
        Check(SpinWait.SpinUntil(() => coordinator.RequestedRevision >= 2, TimeSpan.FromSeconds(5)));
        allowFirstSnapshotToContinue.Set();
        Task.WaitAll(firstSave, secondSave);
        Check(!coordinator.HasPendingSave);
        AssertThrows<IOException>(() => coordinator.Save(() => "retry", _ => throw new IOException("fixture")),
            "An interrupted write must surface its error.");
        Check(coordinator.HasPendingSave);
        coordinator.Save(() => "retry", _ => { });
        Check(!coordinator.HasPendingSave);
        Check(persistedContent?.Contains("\"generation\":2", StringComparison.Ordinal) == true);
    } finally { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); }
}

static void TestCrashLogWriter() {
    string tempDirectory = Path.Combine(Path.GetTempPath(), $"PowerTray-crashlog-test-{Guid.NewGuid():N}");
    try {
        InvalidOperationException exception = new("crash fixture");
        Check(CrashLogWriter.TryWrite(exception, tempDirectory, new DateTimeOffset(2026, 7, 25, 12, 34, 56, TimeSpan.Zero)));
        string[] logs = Directory.GetFiles(tempDirectory, "crashlog_*.log");
        Check(logs.Length == 1);
        Check(File.ReadAllText(logs[0]).Contains("crash fixture", StringComparison.Ordinal));
        Check(!CrashLogWriter.TryWrite(exception, "\0"));
    } finally { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); }
}

static void AssertThrows<TException>(Action action, string message) where TException : Exception {
    try { action(); } catch (TException) {
        return;
    }

    throw new InvalidOperationException(message);
}

bool Selected(string name) => args.Contains(name, StringComparer.Ordinal);
if (Selected("--measure-performance")) PerformanceMeasurements.Run();
else if (Selected("--tooltip-lifecycle-child")) {
    try {
        TestTrayToolTipDisposalLifecycle();
        TestProductionTrayToolTipModeLifecycleCore(Selected("--interactive-hover"));
        Console.WriteLine("Isolated production tooltip lifecycle passed.");
    } catch (Exception ex) {
        Console.Error.WriteLine(ex);
        Environment.ExitCode = 1;
    }
} else if (Selected("--restart-wait-child")) Thread.Sleep(400);
else if (Selected("--ipc-transport")) await NamedPipeTransportTests.RunAsync();
else if (Selected("--diagnostics-unconfigured-child")) await FourReviewRegressionTests.TestUnconfiguredDiagnosticsAsync();
else if (Selected("--review-regressions")) await FourReviewRegressionTests.RunAsync();
else if (Selected("--congested-alert-cycle-child")) await CongestedAlertCycleTests.RunChildAsync();
else if (Selected("--congested-alert-cycle")) await CongestedAlertCycleTests.RunAsync();
else if (Selected("--centurion-shutdown")) await CenturionShutdownTests.RunAsync();
else if (Selected("--ipc-deadlines")) await IpcRequestDeadlineTests.RunAsync();
else if (Selected("--ui-152")) Ui152Tests.Run();
else {
    static void Run(params Action[] checks) => Array.ForEach(checks, check => check());
    Run(TestXmlEscaping, TestLastUpdateDoesNotWriteDeviceMetadataToConsole, TestBattery1F20Decode,
        TestBattery1001LookupBoundaries, TestHidppBatteryNotificationDecode, TestHidDeviceInfoX64AbiLayout,
        TestNativeIdentityDiagnosticsRedaction, TestUpdaterAssetSelectionAndChecksum, TestHttpServerLoopbackFallback,
        TestHidHotplugRegistrationPolicy, TestTrayToolTipSeparators, TestTrayToolTipModesAndSettingsMigration,
        TestNativeTrayToolTipLength, TestLocalizationCatalogs);
    await TestBatteryPollingLoopRecoversAfterUnexpectedFailureAsync();
    TestAdaptiveBatteryPollingPolicy();
    await TestAdaptiveBatteryPollScheduleReschedulesAsync();
    Run(TestMessagePipeDiagnosticsPolicy, TestRestartWaitArgumentParsing, TestRestartWaitProcessHandle);
    await TestProductionTrayToolTipModeLifecycle();
    Run(TestLowBatteryAlertIcons, TestTrayMenuPaletteUsesApplicationThemeColors,
        TestTrayMenuDictionaryDoesNotShadowApplicationPalette);
    await TestDeferredOfflineGateDelaysOffline();
    await TestDeferredOfflineGateCancelsOffline();
    TestDeferredOfflineGatePassesThroughOutsideGraceWindow();
    await TestRediscoverySchedulerPreservesRequestDuringActivePass();
    await TestRediscoveryArrivalBurstRunsEveryBoundedAttempt();
    await TestRediscoveryIncompleteRetryStopsAfterRecovery();
    Run(TestHidSessionRecoveryPolicy, TestRediscoveryPassPrioritizesCreatedSessions, TestHidCommandAttemptPolicy,
        TestDeviceTransportPolicy, TestNativeSettingsValidation, TestCenturionFrameValidation,
        TestCenturionConnectionNotificationDecode, TestCenturionBridgeNotificationDecode,
        TestCenturionFeatureMetadataDecode, TestCenturionReadOnlyDeviceInfoDecode,
        TestCenturionEndpointCandidatePolicy, TestDiagnosticsPrivacyScope);
    await TestDirectionalNamedPipeIpcAsync();
    await NamedPipeTransportTests.RunAsync();
    await CenturionShutdownTests.RunAsync();
    await IpcRequestDeadlineTests.RunAsync();
    TestIpcSessionAuthentication();
    await FourReviewRegressionTests.RunAsync();
    await CongestedAlertCycleTests.RunAsync();
    await TestUpdaterDetachedSignatureVerificationAsync();
    await TestUpdaterFileHashVerificationAsync();
    await IntegrationInputTests.RunAsync();
    Run(TestUpdaterTrustedHosts, TestEndpointReceiverIdentityValidation, TestHidDeviceIndexCache,
        TestPersistentReceiverIdentity, TestSettingsFileStore, TestCrashLogWriter);

    Console.WriteLine("PowerTray.Tests passed.");
}
