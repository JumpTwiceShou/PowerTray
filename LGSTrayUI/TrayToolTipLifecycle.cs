using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ScreenPoint = System.Drawing.Point;
namespace LGSTrayUI;
internal sealed class TrayToolTipLifecycle : IDisposable {
    private enum Phase { Idle, Waiting, Opening, Visible }
    private static TrayToolTipLifecycle? _active;
    private readonly TaskbarIcon _owner;
    private readonly ToolTip _tip;
    private readonly Action _applyTheme;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private Phase _phase;
    private ScreenPoint _anchor;
    private IntPtr _foreground;
    private long _expires;

    public TrayToolTipLifecycle(TaskbarIcon owner, Action applyTheme) {
        (_owner, _tip, _applyTheme) = (owner, owner.TrayToolTipResolved, applyTheme);
        _tip.Background = _tip.BorderBrush = Brushes.Transparent;
        _tip.BorderThickness = _tip.Padding = new Thickness(0);
        _tip.Focusable = _tip.IsHitTestVisible = false;
        _tip.Opened += OnOpened;
        _tip.Closed += OnClosed;
        _timer.Tick += OnTick;
        owner.TrayMouseMove += OnTrayMove;
        owner.PreviewTrayToolTipOpen += OnPreviewOpen;
        owner.PreviewTrayToolTipClose += OnPreviewClose;
        owner.TrayLeftMouseDown += OnDismiss;
        owner.TrayRightMouseDown += OnDismiss;
        owner.TrayMiddleMouseDown += OnDismiss;
    }

    public static void DismissActive() => _active?.End();
    private bool CanOpen => !_owner.IsDisposed && _owner.ContextMenu?.IsOpen != true;

    // Explorer can send icon moves without NIN_POPUPOPEN. Only the most recently
    // hovered icon may arm a fallback. Further moves refresh its anchor, not its timer.
    private void OnTrayMove(object sender, RoutedEventArgs e) {
        if (!CanOpen || !GetCursorPos(out var point) || point.IsEmpty) return;
        _anchor = point;
        if (_active == this) return;
        DismissActive();
        _active = this;
        _phase = Phase.Waiting;
        _foreground = GetForegroundWindow();
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(SystemParameters.MouseHoverTime.TotalMilliseconds, 250, 500));
        _timer.Start();
    }

    private void OnPreviewOpen(object sender, RoutedEventArgs e) {
        // Hardcodet otherwise sets IsOpen inside the shell callback, even if WPF
        // still owns the previous PopupRoot during its asynchronous close.
        e.Handled = true;
        if (!CanOpen || !GetCursorPos(out var point) || point.IsEmpty) {
            End();
            return;
        }
        if (_active != this) DismissActive();
        if (_phase is Phase.Idle or Phase.Waiting) BeginOpen(point);
    }

    private void BeginOpen(ScreenPoint point) {
        _active = this;
        _phase = Phase.Opening;
        _anchor = point;
        _expires = Environment.TickCount64 + 10_000;
        _applyTheme();
        _tip.Opacity = 0;
        _timer.Interval = TimeSpan.FromMilliseconds(120);
        _timer.Start();
        QueueOpen();
    }

    private void QueueOpen() => _tip.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
        if (_phase != Phase.Opening || _tip.IsOpen || PresentationSource.FromVisual(_tip) != null) return;
        if (!CanOpen || !GetCursorPos(out var cursor) || !IsAtAnchor(cursor, _anchor, VisualTreeHelper.GetDpi(_tip).DpiScaleX)) {
            End();
            return;
        }
        try { _tip.IsOpen = true; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
            // A disappearing shell or display can invalidate PopupRoot during creation.
            End();
        }
    });

    private void OnPreviewClose(object sender, RoutedEventArgs e) {
        e.Handled = true;
        End();
    }

    private void OnOpened(object sender, RoutedEventArgs e) {
        // WPF can raise Opened before PopupRoot has its final screen coordinates.
        _tip.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => {
            if (_phase == Phase.Opening && _tip.IsOpen && GetCursorPos(out var cursor))
                TryReveal(cursor, VisualTreeHelper.GetDpi(_tip).DpiScaleX);
        });
    }

    private void OnTick(object? sender, EventArgs e) {
        var foreground = GetForegroundWindow();
        double scale = VisualTreeHelper.GetDpi(_tip).DpiScaleX;
        if (!CanOpen || !GetCursorPos(out var cursor) ||
            (_phase != Phase.Opening && foreground != IntPtr.Zero && _foreground != IntPtr.Zero && foreground != _foreground)) {
            End();
            return;
        }
        if (_phase == Phase.Waiting) {
            if (!IsAtAnchor(cursor, _anchor, scale)) { End(); return; }
            BeginOpen(cursor);
            return;
        }
        if (Environment.TickCount64 >= _expires) { End(); return; }
        if (_phase == Phase.Opening && !_tip.IsOpen) {
            // A display reset may remove the old host without delivering Closed.
            if (!IsAtAnchor(cursor, _anchor, scale)) End();
            else if (PresentationSource.FromVisual(_tip) == null) QueueOpen();
            return;
        }
        if (!_tip.IsOpen || !TryReveal(cursor, scale)) End();
    }

    private bool TryReveal(ScreenPoint cursor, double scale) {
        if (!IsAtAnchor(cursor, _anchor, scale) || PresentationSource.FromVisual(_tip) is not HwndSource source ||
            !GetWindowRect(source.Handle, out var bounds)) return false;
        if (!IsNearPointer(cursor, bounds, scale)) {
            // Correct an initial bad mouse placement while still transparent. A visible
            // popup jumping away later must be dismissed, never chased across screens.
            if (_phase != Phase.Opening || _tip.Placement != PlacementMode.Mouse ||
                !PlaceNearCursor(source.Handle, cursor, bounds, scale) ||
                !GetWindowRect(source.Handle, out bounds) || !IsNearPointer(cursor, bounds, scale)) return false;
        }
        if (_phase == Phase.Opening) {
            _foreground = GetForegroundWindow();
            _phase = Phase.Visible;
            _tip.Opacity = 1;
        }
        return true;
    }

    private static bool PlaceNearCursor(IntPtr handle, ScreenPoint cursor, ScreenRect bounds, double scale) {
        if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top ||
            SettingsWindowPlacement.GetWorkArea(MonitorFromPoint(cursor, 2)) is not { } area) return false;
        var size = new Size(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
        double gap = Math.Ceiling(8 * scale);
        double top = cursor.Y - size.Height - gap;
        if (top < area.Top) top = cursor.Y + gap;
        var target = WindowBoundsPolicy.Fit(new Rect(new Point(cursor.X - size.Width / 2, top), size), size, area);
        const uint noSizeNoZOrderNoActivate = 0x0001 | 0x0004 | 0x0010;
        return SetWindowPos(handle, IntPtr.Zero, (int)target.Left, (int)target.Top, 0, 0, noSizeNoZOrderNoActivate);
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => End();
    private void OnClosed(object sender, RoutedEventArgs e) {
        if (_phase == Phase.Opening) QueueOpen();
        else if (_phase == Phase.Visible && !_tip.IsOpen) End();
    }
    private void End() {
        if (_active != this) return;
        _active = null;
        _phase = Phase.Idle;
        _timer.Stop();
        _tip.Opacity = 0;
        if (_tip.IsOpen) Close(_tip);
    }

    public void Dispose() {
        End();
        _owner.TrayMouseMove -= OnTrayMove;
        _owner.PreviewTrayToolTipOpen -= OnPreviewOpen;
        _owner.PreviewTrayToolTipClose -= OnPreviewClose;
        _owner.TrayLeftMouseDown -= OnDismiss;
        _owner.TrayRightMouseDown -= OnDismiss;
        _owner.TrayMiddleMouseDown -= OnDismiss;
        _timer.Tick -= OnTick;
        _tip.Opened -= OnOpened;
        _tip.Closed -= OnClosed;
        CloseAndDetach(_tip, () => _owner.TrayToolTip = null);
    }

    internal static bool IsAtAnchor(ScreenPoint cursor, ScreenPoint anchor, double scale) =>
        !cursor.IsEmpty && Math.Abs((long)cursor.X - anchor.X) <= 6 * scale && Math.Abs((long)cursor.Y - anchor.Y) <= 6 * scale;

    internal static bool IsNearPointer(ScreenPoint cursor, ScreenRect bounds, double scale) {
        double margin = 48 * scale;
        return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top &&
            cursor.X >= bounds.Left - margin && cursor.X <= bounds.Right + margin &&
            cursor.Y >= bounds.Top - margin && cursor.Y <= bounds.Bottom + margin;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct ScreenRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out ScreenRect rect);
    private static void Close(ToolTip toolTip) {
        try { toolTip.IsOpen = false; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
            // WPF may already be tearing down PopupRoot during device removal.
        }
    }
    internal static void CloseAndDetach(ToolTip? toolTip, Action detachFromIcon) {
        ArgumentNullException.ThrowIfNull(detachFromIcon);
        if (toolTip != null) {
            Close(toolTip);
            toolTip.Content = null;
            toolTip.DataContext = null;
        }
        detachFromIcon();
    }
}
