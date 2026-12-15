namespace LGSTrayUI;
internal sealed class IconBlink : IDisposable {
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly AlertStateService _state;
    private readonly Action _refresh;
    public bool ShowAlert { get; private set; }

    public IconBlink(AlertStateService state, Func<bool> enabled, Action draw) {
        _state = state;
        _timer.Tick += (_, _) => {
            ShowAlert = !ShowAlert;
            draw();
        };
        _refresh = () => {
            _timer.IsEnabled = enabled();
            if (!_timer.IsEnabled) ShowAlert = false;
            draw();
        };
        state.Changed += _refresh;
        _timer.IsEnabled = enabled();
    }
    public void Dispose() {
        _state.Changed -= _refresh;
        _timer.Stop();
    }
}

public class MainTaskBarIcon : TaskbarIcon {
    public MainTaskBarIcon() : base() {
        ContextMenu = (System.Windows.Controls.ContextMenu)Application.Current.FindResource("SysTrayMenu");
        TrayContextMenuPlacement.Attach(this);
        TrayIconSettingsInteraction.Attach(this);
        BatteryIconDrawing.DrawUnknown(this);
    }
    protected override void Dispose(bool disposing) {
        base.Dispose(disposing);
        if (disposing) BatteryIconDrawing.ReleaseFrames(this);
    }
}

public class MainTaskbarIconWrapper : IDisposable {
    private readonly NotificationService _notificationService;
    private readonly IconBlink _blink;
    private MainTaskBarIcon? _taskbarIcon;
    private bool disposedValue;
    public MainTaskbarIconWrapper(AlertStateService alertState, NotificationService notificationService) {
        _blink = new(alertState, () => alertState.HasAnyBlinking, DrawMainIcon);
        _notificationService = notificationService;
        _notificationService.NotificationRequested += OnNotificationRequested;
        LogiDeviceIcon.RefCountChanged += OnDeviceIconRefCountChanged;
        CheckTheme.StaticPropertyChanged += OnThemeChanged;
        UpdateMainIconVisibility(LogiDeviceIcon.RefCount);
    }

    public void Dispose() {
        if (disposedValue) return;
        disposedValue = true;
        _blink.Dispose();
        _notificationService.NotificationRequested -= OnNotificationRequested;
        LogiDeviceIcon.RefCountChanged -= OnDeviceIconRefCountChanged;
        CheckTheme.StaticPropertyChanged -= OnThemeChanged;
        DisposeTaskbarIcon();
    }
    private void OnDeviceIconRefCountChanged(int refCount) =>
        Application.Current.Dispatcher.BeginInvoke(() => UpdateMainIconVisibility(refCount));
    private void UpdateMainIconVisibility(int deviceIconCount) {
        if (disposedValue) return;
        if (deviceIconCount > 0) {
            DisposeTaskbarIcon();
            return;
        }
        _taskbarIcon ??= new MainTaskBarIcon();
        DrawMainIcon();
    }

    private void DisposeTaskbarIcon() {
        if (_taskbarIcon == null) return;
        TrayIconSettingsInteraction.Detach(_taskbarIcon);
        TrayContextMenuPlacement.Detach(_taskbarIcon);
        _taskbarIcon.Dispose();
        _taskbarIcon = null;
    }
    private void OnThemeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) {
        if (e.PropertyName == nameof(CheckTheme.TaskbarLightTheme)) Application.Current.Dispatcher.BeginInvoke(DrawMainIcon);
    }
    private void DrawMainIcon() {
        if (_taskbarIcon == null) return;
        if (_blink.ShowAlert) {
            BatteryIconDrawing.DrawAlert(_taskbarIcon, new() { BatteryPercentage = 0 });
            return;
        }
        BatteryIconDrawing.DrawUnknown(_taskbarIcon);
    }

    private void OnNotificationRequested(string title, string body) {
        if (_taskbarIcon != null) {
            NotificationService.ShowBalloon(_taskbarIcon, title, body);
            return;
        }
        if (!LogiDeviceIcon.ShowBalloonOnFirstIcon(title, body)) {
            UpdateMainIconVisibility(0);
            if (_taskbarIcon != null) NotificationService.ShowBalloon(_taskbarIcon, title, body);
        }
    }
}
