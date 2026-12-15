using System.Windows.Media;
namespace LGSTrayUI;
public static partial class ThemeWindowInterop {
    private const int DwmwaUseImmersiveDarkMode = 20, DwmwaUseImmersiveDarkModeBefore20h1 = 19;
    private const int DwmwaCaptionColor = 35, DwmwaTextColor = 36;
    internal static void Attach(Window window) {
        window.SourceInitialized += (_, _) => Apply(window);
        CheckTheme.StaticPropertyChanged += Changed;
        window.Closed += (_, _) => CheckTheme.StaticPropertyChanged -= Changed;
        void Changed(object? sender, PropertyChangedEventArgs e) {
            if (e.PropertyName is nameof(CheckTheme.LightTheme) or nameof(CheckTheme.ThemeMode))
                window.Dispatcher.BeginInvoke(() => Apply(window));
        }
    }

    public static void Apply(Window window) {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int enabled = CheckTheme.LightTheme ? 0 : 1;
        int attribute = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? DwmwaUseImmersiveDarkMode
            : DwmwaUseImmersiveDarkModeBefore20h1;
        _ = DwmSetWindowAttribute(hwnd, attribute, ref enabled, sizeof(int));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || window.WindowStyle == WindowStyle.None) return;
        SetColor(DwmwaCaptionColor, window.Background);
        SetColor(DwmwaTextColor, window.TryFindResource("TextBrush") as Brush);

        void SetColor(int key, Brush? brush) {
            // DWM uses a COLORREF (0x00BBGGRR). -1 restores the system color.
            int value = !SystemParameters.HighContrast && brush is SolidColorBrush { Color: { A: 255 } color }
                ? color.R | (color.G << 8) | (color.B << 16) : -1;
            _ = DwmSetWindowAttribute(hwnd, key, ref value, sizeof(int));
        }
    }
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);
}
