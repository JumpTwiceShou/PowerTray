using System.Windows.Media;
namespace LGSTrayUI;
public class LogiDeviceIconFactory(
    IOptions<AppSettings> appSettings, UserSettingsWrapper userSettings, AlertStateService alertState) {
    private readonly AppSettings _appSettings = appSettings.Value;
    private readonly TrayToolTipMode _effectiveTrayToolTipMode = userSettings.EffectiveTrayToolTipMode;
    public LogiDeviceIcon CreateDeviceIcon(LogiDevice device, Action<LogiDeviceIcon>? config = null) {
        LogiDeviceIcon output = new(device, _appSettings, userSettings, alertState, _effectiveTrayToolTipMode);
        config?.Invoke(output);
        return output;
    }
}

public partial class LogiDeviceIcon : UserControl, IDisposable {
    private bool disposedValue;
    protected virtual void Dispose(bool disposing) {
        if (disposedValue) return;
        disposedValue = true;
        if (!disposing) return;
        lock (ActiveIcons) ActiveIcons.Remove(this);
        SubRef();
        _blink.Dispose();
        _device.PropertyChanged -= LogiDevicePropertyChanged;
        _userSettings.DeviceSettingsChanged -= UserSettingsDeviceSettingsChanged;
        CheckTheme.StaticPropertyChanged -= CheckThemePropertyChanged;
        TrayIconSettingsInteraction.Detach(taskbarIcon);
        TrayContextMenuPlacement.Detach(taskbarIcon);
        _customHover?.Dispose();
        BindingOperations.ClearBinding(taskbarIcon, TaskbarIcon.ToolTipTextProperty);
        taskbarIcon.ToolTipText = string.Empty;
        taskbarIcon.Dispose();
        BatteryIconDrawing.ReleaseFrames(taskbarIcon);
        _customTrayToolTipBorder = null;
    }

    public void Dispose() {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
    private static int _refCount;
    public static int RefCount => Volatile.Read(ref _refCount);
    public static void AddRef() => ChangeRef(1);
    public static void SubRef() => ChangeRef(-1);
    private static void ChangeRef(int change) {
        int count = Interlocked.Add(ref _refCount, change);
        RefCountChanged?.Invoke(count);
    }
    public static event Action<int>? RefCountChanged;
    private static readonly List<LogiDeviceIcon> ActiveIcons = [];
    private int _drawPending;
    private readonly LogiDevice _device;
    private readonly UserSettingsWrapper _userSettings;
    private readonly IconBlink _blink;
    private TrayToolTipRegistration _toolTipRegistration;
    private Border? _customTrayToolTipBorder;
    private TrayToolTipLifecycle? _customHover;
    internal TaskbarIcon TaskbarIconForTesting => taskbarIcon;
    internal TrayToolTipRegistration ToolTipRegistrationForTesting => _toolTipRegistration;
    public LogiDeviceIcon(LogiDevice device, AppSettings appSettings, UserSettingsWrapper userSettings,
        AlertStateService alertState, TrayToolTipMode effectiveTrayToolTipMode) {
        InitializeComponent();
        (_device, _userSettings) = (device, userSettings);
        AddRef();
        lock (ActiveIcons) ActiveIcons.Add(this);
        DataContext = device;
        taskbarIcon.DataContext = device;
        ConfigureTrayToolTip(effectiveTrayToolTipMode);
        _blink = new(alertState, () => alertState.IsBlinking(_device.DeviceId), DrawBatteryIcon);
        device.PropertyChanged += LogiDevicePropertyChanged;
        userSettings.DeviceSettingsChanged += UserSettingsDeviceSettingsChanged;
        CheckTheme.StaticPropertyChanged += CheckThemePropertyChanged;
        TrayIconSettingsInteraction.Attach(taskbarIcon);
        TrayContextMenuPlacement.Attach(taskbarIcon);
        DrawBatteryIcon();
    }

    private void ConfigureTrayToolTip(TrayToolTipMode mode) {
        _toolTipRegistration = TrayToolTipRegistration.For(mode);
        taskbarIcon.TrayToolTip = null;
        taskbarIcon.ToolTipText = string.Empty;
        if (_toolTipRegistration.UsesNativeText) {
            BindingOperations.SetBinding(taskbarIcon, TaskbarIcon.ToolTipTextProperty,
                new Binding(nameof(LogiDeviceViewModel.NativeToolTipString)) {
                    Mode = BindingMode.OneWay,
                });
            return;
        }
        if (_toolTipRegistration.UsesCustomContent) {
            if (Resources["PowerTrayCustomTrayToolTipContent"] is not Border customContent)
                throw new InvalidOperationException("The PowerTray custom tray tooltip resource is missing or invalid.");
            _customTrayToolTipBorder = customContent;
            ApplyCustomTrayToolTipTheme();
            taskbarIcon.TrayToolTip = customContent;
            _customHover = new(taskbarIcon, ApplyCustomTrayToolTipTheme);
        }
    }

    private void ApplyCustomTrayToolTipTheme() {
        if (!Dispatcher.CheckAccess()) {
            _ = Dispatcher.BeginInvoke(ApplyCustomTrayToolTipTheme);
            return;
        }
        if (_customTrayToolTipBorder == null || Application.Current == null) return;
        ThemeService.ApplyTrayMenuPalette(_customTrayToolTipBorder.Resources, CheckTheme.LightTheme);
        if (Application.Current.TryFindResource("TooltipBackgroundBrush") is Brush background)
            _customTrayToolTipBorder.Background = background;
        if (Application.Current.TryFindResource("BorderBrushSoft") is Brush border) _customTrayToolTipBorder.BorderBrush = border;
        if (Application.Current.TryFindResource("TextBrush") is Brush foreground)
            System.Windows.Documents.TextElement.SetForeground(_customTrayToolTipBorder, foreground);
    }

    public static bool ShowBalloonOnFirstIcon(string title, string body) {
        LogiDeviceIcon? icon;
        lock (ActiveIcons) icon = ActiveIcons.FirstOrDefault(x => !x.disposedValue);
        if (icon == null) return false;
        NotificationService.ShowBalloon(icon.taskbarIcon, title, body);
        return true;
    }
    private void UserSettingsDeviceSettingsChanged(string deviceId) {
        if (string.IsNullOrEmpty(deviceId) || deviceId == _device.DeviceId) DrawBatteryIcon();
    }
    private void CheckThemePropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(CheckTheme.LightTheme) or nameof(CheckTheme.ThemeMode)) ApplyCustomTrayToolTipTheme();
        if (e.PropertyName is nameof(CheckTheme.TaskbarLightTheme)) DrawBatteryIcon();
    }
    private void LogiDevicePropertyChanged(object? s, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(LogiDevice.BatteryPercentage) or nameof(LogiDevice.PowerSupplyStatus)
            or nameof(LogiDevice.DeviceType) or nameof(LogiDevice.DeviceId)) DrawBatteryIcon();
    }
    private void DrawBatteryIcon() {
        if (Interlocked.Exchange(ref _drawPending, 1) != 0) return;
        _ = Dispatcher.BeginInvoke(() => {
            Interlocked.Exchange(ref _drawPending, 0);
            if (disposedValue) return;
            if (_blink.ShowAlert) {
                BatteryIconDrawing.DrawAlert(taskbarIcon, _device);
                return;
            }
            if (_userSettings.GetDeviceNumericDisplay(_device.DeviceId)) BatteryIconDrawing.DrawNumeric(taskbarIcon, _device);
            else BatteryIconDrawing.DrawIcon(taskbarIcon, _device);
        });
    }
}
