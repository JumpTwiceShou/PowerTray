using System.Windows.Controls.Primitives;
namespace LGSTrayUI;
internal static class TrayContextMenuPlacement {
    public static void Attach(TaskbarIcon taskbarIcon) => taskbarIcon.PreviewTrayContextMenuOpen += OnPreviewTrayContextMenuOpen;
    public static void Detach(TaskbarIcon taskbarIcon) => taskbarIcon.PreviewTrayContextMenuOpen -= OnPreviewTrayContextMenuOpen;
    private static void OnPreviewTrayContextMenuOpen(object sender, RoutedEventArgs e) {
        if (sender is not TaskbarIcon taskbarIcon || taskbarIcon.ContextMenu is not { } menu) return;
        e.Handled = true;
        void Open() {
            TrayToolTipLifecycle.DismissActive();
            if (menu.IsOpen) menu.IsOpen = false;
            if (menu.DataContext is NotifyIconViewModel vm) vm.SetMenuDeviceContext(taskbarIcon.DataContext as LogiDeviceViewModel);
            RefreshThemeResources(menu, CheckTheme.LightTheme);
            var (cursor, area) = GetCursorPlacementMetrics();
            Point location = CalculateMenuLocation(cursor, area, MeasureMenu(menu));
            menu.PlacementTarget = null;
            menu.Placement = PlacementMode.Absolute;
            menu.HorizontalOffset = location.X;
            menu.VerticalOffset = location.Y;
            menu.IsOpen = true;
            PromoteMenu(menu);
        }
        if (taskbarIcon.Dispatcher.CheckAccess()) Open();
        else taskbarIcon.Dispatcher.BeginInvoke(Open);
    }

    // The shared popup is detached while closed and can miss application resource changes.
    internal static void RefreshThemeResources(ContextMenu menu, bool light) {
        ThemeService.ApplyTrayMenuPalette(menu.Resources, light);
        if (Application.Current?.TryFindResource("UITrayWidth") is double width) menu.Width = width;
    }
    private static Size MeasureMenu(ContextMenu menu) {
        menu.ApplyTemplate();
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(double.IsNaN(menu.Width) ? menu.DesiredSize.Width : menu.Width, menu.DesiredSize.Height);
    }

    private static Point CalculateMenuLocation(Point cursor, Rect workArea, Size menuSize) {
        const double gap = 2;
        double anchorX = Math.Clamp(cursor.X, workArea.Left, workArea.Right);
        double anchorY = Math.Clamp(cursor.Y, workArea.Top, workArea.Bottom);
        double maxLeft = Math.Max(workArea.Left, workArea.Right - menuSize.Width);
        double left = anchorX + gap;
        if (left + menuSize.Width > workArea.Right) left = anchorX - menuSize.Width - gap;
        left = Math.Clamp(left, workArea.Left, maxLeft);
        double maxTop = Math.Max(workArea.Top, workArea.Bottom - menuSize.Height);
        double top = anchorY - menuSize.Height - gap;
        if (top < workArea.Top && anchorY + menuSize.Height + gap <= workArea.Bottom) top = anchorY + gap;
        top = Math.Clamp(top, workArea.Top, maxTop);
        return new Point(left, top);
    }

    private static (Point Cursor, Rect Area) GetCursorPlacementMetrics() {
        if (!GetCursorPos(out var cursor)) return (new(), SystemParameters.WorkArea);
        Point position = new(cursor.X, cursor.Y);
        try {
            var monitor = MonitorFromPoint(cursor, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor == IntPtr.Zero) return (position, SystemParameters.WorkArea);
            var work = SettingsWindowPlacement.GetWorkArea(monitor);
            if (GetDpiForMonitor(monitor, 0, out uint x, out uint y) == 0 && x > 0 && y > 0) {
                double sx = 96d / x, sy = 96d / y;
                position = new(position.X * sx, position.Y * sy);
                if (work is { } r) work = new Rect(r.X * sx, r.Y * sy, r.Width * sx, r.Height * sy);
            }
            return (position, work ?? SystemParameters.WorkArea);
        } catch { return (position, SystemParameters.WorkArea); }
    }

    private static void PromoteMenu(ContextMenu menu) {
        try {
            var handle = (PresentationSource.FromVisual(menu) as HwndSource)?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero) {
                using var process = Process.GetCurrentProcess();
                handle = process.MainWindowHandle;
            }
            if (handle != IntPtr.Zero) SetForegroundWindow(handle);
        } catch { /* Foreground promotion only assists click-away dismissal. */ }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
}
