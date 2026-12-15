using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

internal static class DeviceUpdateRegressionTests {
    internal static void RunOnDispatcher() {
        using var sandbox = new TestSettings();
        string path = PowerTrayConstants.SettingsPath;
        File.WriteAllText(path, "{");
        File.WriteAllText(path + ".bak", """
            {"language":"ja-JP","devices":{"history":null},"globalAlerts":{"quietHoursStart":"25:12","quietHoursEnd":"07:45"}}
            """);
        UserSettingsWrapper settings = new();
        Check(settings.Language == "ja-JP" && settings.QuietHoursStart == "23:00" && settings.QuietHoursEnd == "07:45");
        Check(File.ReadAllText(path + ".broken") == "{" && settings.GetDeviceSettings("history") != null,
            "Preserve the damaged primary and recover a legacy null device entry.");
        var previousBackup = File.ReadAllText(path + ".bak");
        _ = new UserSettingsWrapper();
        Check(File.ReadAllText(path + ".bak") == previousBackup);
        settings.SetDevicePauseUntilNextLaunch("history");
        settings.RestoreDeviceDefaults("history");
        Check(!settings.IsPausedUntilNextLaunch("history"));
        settings.SetDevicePauseUntilNextLaunch("history");
        settings.RemoveDeviceHistory("history");
        Check(!settings.IsPausedUntilNextLaunch("history") && !settings.Snapshot.Devices.ContainsKey("history"));
        settings.DefaultWindowsNotification = false;
        using var provider = CreateProvider(events: false);
        var options = Options.Create(new AppSettings());
        LocalizationService loc = new(settings);
        AlertStateService state = new();
        using AlertManager alerts = new(settings, state, new NotificationService(loc), new SystemStateService());
        LogiDeviceIconFactory icons = new(options, settings, state);
        using LogiDeviceCollection devices = new(settings, new LogiDeviceViewModelFactory(icons, settings, loc),
            provider.GetRequiredService<ISubscriber<IPCMessage>>(), options, alerts);
        alerts.SetDevices(devices.Devices);
        var bus = provider.GetRequiredService<IPublisher<IPCMessage>>();
        void Drain() => Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        void Update(double percent) {
            bus.Publish(new UpdateMessage("target", percent, PowerSupplyStatus.POWER_SUPPLY_STATUS_DISCHARGING,
                3900, DateTimeOffset.UtcNow));
            Drain();
        }
        bus.Publish(new InitMessage(" ", "Empty ID", true, DeviceType.Keyboard));
        bus.Publish(new InitMessage("target", "Mouse", true, DeviceType.Mouse));
        Drain();
        var device = devices.Devices.Single();
        device.IsChecked = true;
        Update(52);
        var icon = device.TaskbarIconForTesting!.TaskbarIconForTesting;
        var originalImage = icon.Icon;
        var snapshot = devices.GetDevices();
        bool sawOldSnapshot = false;
        device.PropertyChanged += (_, args) => {
            if (args.PropertyName == nameof(device.BatteryPercentage) && device.BatteryPercentage == 53)
                sawOldSnapshot = ReferenceEquals(snapshot, devices.GetDevices());
        };
        Update(53);
        Check(sawOldSnapshot && snapshot[0].BatteryPercentage == 52 && devices.GetDevices()[0].BatteryPercentage == 53);
        Check(originalImage != null && ReferenceEquals(originalImage, icon.Icon));
        Update(49);
        Check(!ReferenceEquals(originalImage, icon.Icon));
        Update(50);
        Check(ReferenceEquals(originalImage, icon.Icon));
        settings.SetDeviceNumericDisplayOverride("target", true);
        Drain();
        var numeric = icon.Icon;
        Check(!ReferenceEquals(originalImage, numeric));
        Update(51);
        Check(!ReferenceEquals(numeric, icon.Icon));
        foreach (double invalid in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -1, 101 }) {
            Update(invalid);
            Check(devices.GetDevices()[0].BatteryPercentage == -1 && !state.IsBlinking("target")
                && device.BatteryText == "—" && !device.IsCritical && !device.IsLow);
        }
        Update(0);
        Check(state.IsBlinking("target") && devices.GetDevices()[0].BatteryPercentage == 0
            && device.BatteryText == "0%" && device.IsCritical);
        bus.Publish(new DeviceOfflineMessage("target"));
        Drain();
        Check(devices.GetDevices().Count == 0 && !state.IsBlinking("target") && device.TaskbarIconForTesting == null);
        using var updates = new UpdateService(loc, new HttpClient(new BlockingHandler()));
        VerifyTrayMenu(new NotifyIconViewModel(null!, devices, settings, [], loc, null!, alerts, updates, null!, options), settings);
        SettingsViewModel viewModel = new(settings, devices, loc, new NotificationService(loc), alerts,
            new SystemStateService(), updates, null!, null!, new(), new(), options);
        VerifySettingsNavigation(viewModel, settings, devices, Update);
        VerifyDiagnostics(viewModel);
        TestUpdaterShutdown(loc);
    }

    private static void VerifyTrayMenu(NotifyIconViewModel vm, UserSettingsWrapper settings) {
        var menu = (ContextMenu)Application.Current.FindResource("SysTrayMenu");
        var device = vm.LogiDevices.Single();
        var devices = (MenuItem)menu.Items[0];
        var items = menu.Items.OfType<MenuItem>();
        void Drain() => menu.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        void Click(MenuItem item) {
            typeof(MenuItem).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(item, null);
            Drain();
        }
        menu.Opacity = 0;
        menu.StaysOpen = true;
        try {
            vm.SetMenuDeviceContext(device);
            TrayContextMenuPlacement.RefreshThemeResources(menu, CheckTheme.LightTheme);
            menu.IsOpen = true;
            Drain();
            var numeric = items.Single(i => i.Command == vm.ToggleNumericDisplayCommand);
            var startup = items.Single(i => i.Command == vm.ToggleAutoStartCommand);
            Check(startup.IsCheckable && startup.IsChecked == settings.AutoStart);
            Check(numeric.IsChecked && numeric.Header as string == vm.Loc["MenuNumericIconDevice"]);
            bool global = settings.NumericDisplay;
            Click(numeric);
            Check(menu.IsOpen && !numeric.IsChecked && !settings.GetDeviceNumericDisplay(device.DeviceId)
                && settings.NumericDisplay == global);
            settings.SetDeviceNumericDisplayOverride(device.DeviceId, true);
            Drain();
            Check(numeric.IsChecked, "Clicking must preserve the binding to the current device.");
            devices.IsSubmenuOpen = true;
            Drain();
            var row = (MenuItem)devices.ItemContainerGenerator.ContainerFromIndex(0);
            Check(row.IsChecked && row.CommandParameter == device && device.BatteryText == vm.Loc["Offline"]);
            Click(row);
            Check(devices.IsSubmenuOpen && !device.IsChecked && !row.IsChecked);
            Click(row);
            Check(row.IsChecked && device.IsChecked && settings.SelectedDevices.Contains(device.DeviceId));
            devices.IsSubmenuOpen = false;
            // WPF raises Closed after the shell's menu fade has completed.
            var closed = new DispatcherFrame();
            void OnClosed(object sender, RoutedEventArgs args) => closed.Continue = false;
            menu.Closed += OnClosed;
            menu.IsOpen = false;
            if (closed.Continue) Dispatcher.PushFrame(closed);
            menu.Closed -= OnClosed;
            Drain();
            Check(vm.MenuDevice == null && numeric.IsChecked == global
                && numeric.Header as string == vm.Loc["MenuNumericIconGlobal"]);
        } finally {
            menu.IsOpen = false;
            menu.ClearValue(UIElement.OpacityProperty);
            menu.ClearValue(ContextMenu.StaysOpenProperty);
        }
    }

    private static void TestUpdaterShutdown(LocalizationService loc) {
        BlockingHandler handler = new();
        using UpdateService updates = new(loc, new HttpClient(handler));
        Task pending = updates.CheckForUpdatesAsync(false, false);
        Check(handler.Started && !pending.IsCompleted);
        Check(updates.CheckForUpdatesAsync(false, false).IsCompletedSuccessfully && handler.Calls == 1);
        updates.Dispose();
        // The check resumes on WPF after cancellation.
        var frame = new DispatcherFrame();
        var dispatcher = Dispatcher.CurrentDispatcher;
        var completion = pending.WaitAsync(TimeSpan.FromSeconds(3));
        _ = completion.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        completion.GetAwaiter().GetResult();
        Check(handler.Canceled);
    }

    private static void VerifyDiagnostics(SettingsViewModel viewModel) {
        var device = viewModel.DeviceItems.Single();
        device.Alias = "private-alias-fixture";
        Check(device.DisplayName == "private-alias-fixture");
        device.FollowGlobalThreshold = false;
        device.ThresholdPercent = 22;
        device.Refresh();
        Check(device.IsEditingThreshold && device.ThresholdPercent == 22);
        device.CommitThresholdPercent();
        Check(!device.IsEditingThreshold && device.ThresholdPercent == 22);
        var build = typeof(SettingsViewModel).GetMethod("BuildDiagnosticsJson",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        foreach (string payload in new[] { "{", "[]", """{"recentEvents":[{"message":"ok"}],"extra":"not-for-export"}""" }) {
            var response = new NativeDiagnosticsResponseMessage("request", payload, "summary");
            var json = (string)build.Invoke(viewModel, [response, null])!;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var row = root.GetProperty("recognizedDevices")[0];
            Check(row.GetProperty("hasAlias").GetBoolean() && row.GetProperty("deviceIdHash").GetString()?.Length == 16 &&
                !json.Contains("private-alias-fixture") && !json.Contains("\"target\"") && !json.Contains("not-for-export"),
                "Diagnostics must avoid exporting aliases, raw IDs or unrelated helper fields.");
            Check(root.GetProperty("appSettings").GetProperty("alertSummary").GetProperty("deviceSettings")[0]
                .GetProperty("hasCustomThreshold").GetBoolean());
            Check(root.GetProperty("hidEnumeration").GetArrayLength() == 0 &&
                root.GetProperty("system").TryGetProperty("gHubRunning", out _));
            Check(payload.Contains("recentEvents") ? root.GetProperty("recentEvents").GetArrayLength() == 1 :
                root.TryGetProperty("nativeDiagnosticsError", out _));
        }
    }

    private static void VerifyTabStops(DependencyObject root) {
        if (root is Control { IsVisible: true, Focusable: true, IsTabStop: true } control)
            Check(control.FocusVisualStyle == null, $"Unexpected focus outline on {control.GetType().Name} {control.Name}");
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            VerifyTabStops(VisualTreeHelper.GetChild(root, i));
    }

    private static void VerifySettingsNavigation(SettingsViewModel viewModel, UserSettingsWrapper settings,
        LogiDeviceCollection devices, Action<double> update) {
        Check(AppResources.Get<byte[]>("defaultAppsettings").Length > 0);
        foreach (var language in new[] { "en-US", "zh-CN", "ja-JP" }) {
            var catalog = LocalizationService.GetCatalogForTesting(language);
            Check(catalog.Count >= 136 && catalog.Values.All(s => !string.IsNullOrWhiteSpace(s)),
                $"Every shipped translation must be present in {language}.");
            using var readme = new StreamReader(AppResources.Open($"Diagnostics.{language}.txt"));
            Check(readme.ReadToEnd().Contains("nativeDiscovery"));
        }
        var dialog = new ThemedMessageBox(null, "Body", "Heading",
            [new("OK", "ok", IsDefault: true), new("Cancel", "cancel", IsCancel: true)], null);
        try {
            dialog.Measure(new Size(480, 640));
            var choices = ((WrapPanel)dialog.FindName("Actions")).Children.Cast<Button>().ToList();
            Check(choices.Count == 2 && choices[0].IsDefault && choices[1].IsCancel &&
                ((TextBlock)dialog.FindName("Details")).Visibility == Visibility.Collapsed);
        } finally { dialog.Close(); }
        var window = new SettingsWindow { DataContext = viewModel, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        try {
            window.Show();
            var navigation = window.SettingsNavigation;
            var pages = window.SettingsPages.Children.Cast<FrameworkElement>().ToArray();
            Check(pages.Length == 4 && navigation.Items.Count == 4);
            Check(window.TrayToolTipModeComboBox is { Focusable: true, IsTabStop: true }
                && window.UiScaleSlider is { Focusable: true, IsTabStop: true });
            var diagnostics = window.DiagnosticsText;
            var item = viewModel.DeviceItems.Single();
            Check(item.IsExpanded && item.IsOffline && !item.ShowBatteryMetadata);
            item.Device.IsChecked = false;
            foreach (int index in new[] { 0, 1, 2, 3, 0, 2, 3, 1, 3, 0 }) {
                if (index == 3) viewModel.DiagnosticSummary = string.Concat(Enumerable.Repeat(new string('W', 512) + "\n", 48));
                navigation.SelectedIndex = index;
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Check(pages.Where(p => p.Visibility == Visibility.Visible).SequenceEqual([pages[index]]), $"Page {index}");
                VerifyTabStops(window);
                if (index == 2) {
                    var card = (ContentPresenter)window.DeviceCards.ItemContainerGenerator.ContainerFromIndex(0);
                    var header = (ToggleButton)card.ContentTemplate.FindName("DeviceToggle", card);
                    var alias = (TextBox)card.ContentTemplate.FindName("AliasInput", card);
                    var meter = (ProgressBar)header.Template.FindName("Meter", header);
                    Check(!meter.IsVisible && alias.IsVisible);
                    header.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                    update(double.NaN);
                    Check(item.IsOnline && !item.IsExpanded && !alias.IsVisible && !meter.IsVisible && !item.IsCritical);
                    update(5);
                    Check(item.IsCritical && meter.Foreground == window.FindResource("CriticalBrush"));
                    update(settings.DefaultThresholdPercent);
                    Check(meter.IsVisible && item.IsLow && !item.IsCritical && meter.Value == settings.DefaultThresholdPercent
                        && meter.Foreground == window.FindResource("LowBrush"));
                    update(100);
                    Check(!item.IsLow && meter.Value == 100 && !item.IsExpanded && meter.Foreground == window.FindResource("OnlineBrush"));
                    header.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                    window.UpdateLayout();
                    VerifyDeviceControls(card, item);
                    VerifyPauseControls(window, item, settings);
                    devices.OnOfflineMessage(new DeviceOfflineMessage(item.DeviceId));
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Check(!item.IsPaused && !meter.IsVisible && alias.IsVisible && item.IsExpanded);
                }
                if (index == 3) Check(diagnostics.ExtentWidth > diagnostics.ViewportWidth && diagnostics.ExtentHeight > diagnostics.ViewportHeight,
                    $"Content {diagnostics.ExtentWidth}x{diagnostics.ExtentHeight}, viewport {diagnostics.ViewportWidth}x{diagnostics.ViewportHeight}");
            }
            var scale = window.UiScaleSlider;
            var labels = window.ScaleLabels.Children.OfType<TextBlock>().ToArray();
            Check(labels.Length == 4 && labels[1].FontWeight == FontWeights.Bold);
            scale.SetCurrentValue(Slider.ValueProperty, 2.8);
            Check(settings.UiScaleMode == "standard");
            scale.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Check(settings.UiScaleMode == "maximum" && scale.Value == 3 && labels[3].FontWeight == FontWeights.Bold &&
                labels[1].FontWeight != FontWeights.Bold);
            viewModel.DefaultThresholdPercent = 25;
            viewModel.CommitDefaultThresholdPercent();
            Check(settings.DefaultThresholdPercent == 25);
            window.MinWidth = window.MinHeight = 0;
            window.Width = 680;
            window.Height = 520;
            navigation.SelectedIndex = 2;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            VerifyPauseControls(window, item, settings);
            navigation.SelectedIndex = 3;
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Check(window.SettingsNavigation.ActualWidth < 80 && diagnostics.ViewportHeight > 40,
                "A constrained desktop must leave the diagnostic report readable.");
        } finally { window.Close(); }
    }

    private static void VerifyPauseControls(SettingsWindow window, DeviceSettingsItemViewModel item, UserSettingsWrapper settings) {
        var card = (ContentPresenter)window.DeviceCards.ItemContainerGenerator.ContainerFromIndex(0);
        Button Find(string name) => (Button)card.ContentTemplate.FindName(name, card);
        var hour = Find("PauseHour");
        var next = Find("PauseNextLaunch");
        var resume = Find("Resume");
        Rect Bounds(Button b) => new(b.TranslatePoint(new Point(), window), b.RenderSize);
        var original = (Bounds(hour), Bounds(next));
        void Click(Button button) {
            Check(button.IsVisible && button.IsEnabled);
            button.Command.Execute(null);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Check(original == (Bounds(hour), Bounds(next)), "Pause choices moved when the pause state changed.");
            Check(resume.IsVisible == item.IsPaused);
        }
        Check(!resume.IsVisible && !item.IsPaused);
        Click(hour);
        var first = settings.GetPauseUntil(item.DeviceId) ?? throw new InvalidOperationException("Missing pause deadline.");
        Check(item.IsTimedPause && !item.IsPausedUntilNextLaunch);
        Check(hour.ToolTip as string == item.Loc["ExtendOneHour"] && !Bounds(next).IntersectsWith(Bounds(resume)));
        Click(hour);
        Check(settings.GetPauseUntil(item.DeviceId) == first.AddHours(1));
        Click(next);
        Check(item.IsPausedUntilNextLaunch && !item.IsTimedPause && hour.ToolTip as string == item.Loc["PauseOneHour"]);
        Click(resume);
        Check(!item.IsPaused);
    }

    private static void VerifyDeviceControls(ContentPresenter card, DeviceSettingsItemViewModel item) {
        T Find<T>(string name) where T : FrameworkElement => (T)card.ContentTemplate.FindName(name, card);
        var threshold = Find<Slider>("ThresholdSlider");
        var defaults = Find<CheckBox>("DefaultThreshold");
        Check(defaults.IsChecked == true && !threshold.IsEnabled);
        defaults.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Check(item.IsCustomThreshold && threshold.IsEnabled);
        defaults.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        var alerts = Find<CheckBox>("DefaultAlerts");
        var notification = Find<CheckBox>("NotificationToggle");
        var blink = Find<CheckBox>("BlinkToggle");
        alerts.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Check(notification.IsEnabled && blink.IsEnabled);
        var switches = new[] { Find<CheckBox>("PercentToggle"), notification, blink }
            .Select(c => (Border)c.Template.FindName("Switch", c)).ToArray();
        var offsets = switches.Select(c => c.TranslatePoint(new Point(), card)).ToArray();
        Check(offsets.All(p => Math.Abs(p.X - offsets[0].X) < 1) && offsets[0].Y < offsets[1].Y && offsets[1].Y < offsets[2].Y,
            "Device switches must share one right edge and occupy separate rows.");
        alerts.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Check(!notification.IsEnabled && !blink.IsEnabled && !threshold.IsEnabled);
    }

    private sealed class BlockingHandler : HttpMessageHandler {
        public int Calls;
        public bool Started => Calls != 0;
        public bool Canceled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            Calls++;
            try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
            finally { Canceled = token.IsCancellationRequested; }
            throw new InvalidOperationException("The fixture only terminates through cancellation.");
        }
    }
}
