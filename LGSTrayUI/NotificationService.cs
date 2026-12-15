namespace LGSTrayUI;
public sealed class NotificationService(LocalizationService loc) {
    public event Action<string, string>? NotificationRequested;
    public void ShowLowBattery(LogiDeviceViewModel device) =>
        Show(loc["LowBatteryTitle"], string.Format(loc["LowBatteryBody"], device.DisplayName, device.BatteryPercentage));
    public void ShowTest(LogiDeviceViewModel device) =>
        Show(loc["TestNotificationTitle"], string.Format(loc["TestNotificationBody"], device.DisplayName));
    public void ShowTest() => Show(loc["TestNotificationTitle"], loc["TestNotificationGenericBody"]);
    public void Show(string title, string body) => NotificationRequested?.Invoke(title, body);
    public static void ShowBalloon(TaskbarIcon icon, string title, string body) =>
        Application.Current.Dispatcher.BeginInvoke(() => icon.ShowBalloonTip(title, body, BalloonIcon.Info));
}
