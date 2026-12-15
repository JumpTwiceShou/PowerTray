using System.Windows.Threading;

internal static class PerformanceMeasurements {
    // Optional Release benchmark. Each UI update is drained through the real
    // dispatcher before the next one arrives, including queued tray drawing.
    internal static void Run() => RunSta(MeasureOnDispatcher);
    private static void MeasureOnDispatcher() {
        using var sandbox = new TestSettings();
        Application application = new() { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try {
            application.Resources.MergedDictionaries.Add(new ResourceDictionary {
                Source = new Uri("/PowerTray;component/NotifyIconResources.xaml", UriKind.Relative),
            });
            ThemeService.ApplyCurrentResources();
            UserSettingsWrapper settings = new();
            Measure("Set existing global threshold", 128, i => settings.DefaultThresholdPercent = 15);
            Measure("Change global threshold", 128, i => settings.DefaultThresholdPercent = 15 + i % 2);
            using var provider = CreateProvider(events: false);
            LocalizationService loc = new(settings);
            AlertStateService alertState = new();
            using AlertManager alerts = new(settings, alertState, new NotificationService(loc), new SystemStateService());
            var options = Options.Create(new AppSettings());
            LogiDeviceIconFactory icons = new(options, settings, alertState);
            using LogiDeviceCollection devices = new(settings, new LogiDeviceViewModelFactory(icons, settings, loc),
                provider.GetRequiredService<ISubscriber<IPCMessage>>(), options, alerts);
            alerts.SetDevices(devices.Devices);
            var bus = provider.GetRequiredService<IPublisher<IPCMessage>>();
            bus.Publish(new InitMessage("mouse", "Mouse", true, DeviceType.Mouse));
            bus.Publish(new InitMessage("keyboard", "Keyboard", true, DeviceType.Keyboard));
            void Drain() => application.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Drain();
            devices.Devices[0].IsChecked = true;
            Drain();
            void Update(int percentage) {
                bus.Publish(new UpdateMessage("mouse", percentage, PowerSupplyStatus.POWER_SUPPLY_STATUS_DISCHARGING,
                    3900, DateTimeOffset.UtcNow));
                Drain();
                if (devices.GetDevices()[0].BatteryPercentage != percentage)
                    throw new InvalidOperationException("Snapshot did not reflect the dispatched update.");
            }
            Measure("Battery update, same tray artwork (52/53%)", 128, i => Update(52 + i % 2));
            Measure("Battery update, different tray artwork (49/50%)", 128, i => Update(49 + i % 2));
            foreach (int count in new[] { 64, 4096 }) {
                UpdateMessage[] messages = new UpdateMessage[count];
                void Prepare() {
                    _ = IpcSessionContext.CreateAndSetToken();
                    for (int i = 0; i < count; i++) {
                        messages[i] = new("mouse", 52, PowerSupplyStatus.POWER_SUPPLY_STATUS_DISCHARGING, 3900, DateTimeOffset.UtcNow);
                        IpcSessionContext.Sign(IPCMessageType.UPDATE, messages[i]);
                    }
                }
                Measure($"Validate {count} distinct signed messages", count, i => {
                    if (!IpcSessionContext.Validate(IPCMessageType.UPDATE, messages[i]))
                        throw new InvalidOperationException("Valid signed update rejected.");
                }, Prepare);
            }
        } finally { application.Shutdown(); }
    }

    private static void Measure(string name, int operations, Action<int> action, Action? prepare = null) {
        double[] samples = new double[7];
        for (int sample = -1; sample < samples.Length; sample++) {
            prepare?.Invoke();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < operations; i++) action(i);
            if (sample >= 0) samples[sample] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / operations;
        }
        Array.Sort(samples);
        Console.WriteLine($"{name,-48} {samples[samples.Length / 2],10:F3} us/op  ({operations} operations, median of 7)");
    }
}
