using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
namespace LGSTrayUI;
public static partial class BatteryIconDrawing {
    private static readonly Color AlertColor = Color.FromArgb(0xE8, 0x11, 0x23);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
    private static readonly ConditionalWeakTable<TaskbarIcon, Frames> IconFrames = new();
    private static readonly int ImageSize;
    static BatteryIconDrawing() {
        int dpi;
        try {
            using RegistryKey? registry = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\ThemeManager", false);
            string? configuredDpi = registry?.GetValue("LastLoadedDPI")?.ToString();
            if (!int.TryParse(configuredDpi, out dpi) || dpi <= 0) dpi = 96;
        } catch { dpi = 96; }

        ImageSize = (int)Math.Clamp(Math.Round(dpi / 3.0), 16, 256);
    }
    private readonly record struct Artwork(bool Light, string? Number, string? Meter, string? Shape, bool Alert);
    private static Artwork Layers(LogiDevice device, bool alert) {
        bool light = CheckTheme.TaskbarLightTheme;
        string shape = device.DeviceType switch {
            DeviceType.Keyboard => light ? "Keyboard" : "Keyboard_dark",
            DeviceType.Headset => light ? "Headset" : "Headset_dark",
            _ => light ? "Mouse" : "Mouse_dark",
        };
        string meter = device.BatteryPercentage switch {
            _ when device.PowerSupplyStatus == PowerSupplyStatus.POWER_SUPPLY_STATUS_CHARGING =>
                light ? "Charging" : "Charging_dark",
            < 0 => light ? "Missing" : "Missing_dark",
            < 10 => "Indicator_10",
            < 50 => "Indicator_30",
            < 85 => "Indicator_50",
            _ => "Indicator_100",
        };
        return new(light, null, meter, shape, alert);
    }
    private static Artwork Numeric(LogiDevice device) =>
        new(CheckTheme.TaskbarLightTheme, device.BatteryPercentage < 0 ? "?" : $"{device.BatteryPercentage:f0}", null, null, false);
    public static void DrawUnknown(TaskbarIcon taskbarIcon) => DrawIcon(taskbarIcon, new LogiDevice());
    public static void DrawIcon(TaskbarIcon taskbarIcon, LogiDevice device) => Draw(taskbarIcon, Layers(device, false));
    public static void DrawAlert(TaskbarIcon taskbarIcon, LogiDevice device) => Draw(taskbarIcon, Layers(device, true));
    public static void DrawNumeric(TaskbarIcon taskbarIcon, LogiDevice device) => Draw(taskbarIcon, Numeric(device));
    // One displayed frame and one spare cover both halves of a blinking icon.
    // Each target owns its handles until eviction or removal from the shell.
    private sealed record Frame(Artwork Key, Icon Image);
    private sealed class Frames {
        public Frame? Displayed;
        public Frame? Spare;
    }
    private static void Draw(TaskbarIcon target, Artwork key) {
        target.Dispatcher.VerifyAccess();
        if (target.IsDisposed) return;
        Frames frames = IconFrames.GetOrCreateValue(target);
        if (frames.Displayed?.Key == key && ReferenceEquals(frames.Displayed.Image, target.Icon)) return;
        Frame? next = frames.Spare;
        if (next?.Key == key) target.Icon = next.Image;
        else {
            using Bitmap bitmap = CreateBitmap(key, ImageSize);
            next = new Frame(key, CreateManagedIcon(bitmap));
            try { target.Icon = next.Image; }
            catch { next.Image.Dispose(); throw; }
            frames.Spare?.Image.Dispose();
        }
        frames.Spare = frames.Displayed;
        frames.Displayed = next;
    }

    internal static void ReleaseFrames(TaskbarIcon target) {
        if (!IconFrames.TryGetValue(target, out Frames? frames)) return;
        IconFrames.Remove(target);
        frames.Displayed?.Image.Dispose();
        frames.Spare?.Image.Dispose();
    }
    internal static Bitmap CreateNumericBitmap(LogiDevice device, int size) => CreateBitmap(Numeric(device), size);
    internal static Bitmap CreateAlertBitmap(LogiDevice device) => CreateBitmap(Layers(device, true), ImageSize);
    private static Bitmap CreateBitmap(Artwork artwork, int size) {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 16);
        Bitmap bitmap = new(size, size);
        try {
            using Graphics graphics = Graphics.FromImage(bitmap);
            ConfigureGraphics(graphics);
            if (artwork.Number is string number) DrawNumber(graphics, number, artwork.Light, size);
            else DrawLayers(graphics, artwork, size);
            return bitmap;
        } catch {
            bitmap.Dispose();
            throw;
        }
    }

    private static void DrawNumber(Graphics graphics, string displayString, bool light, int size) {
        using FontFamily family = new("Segoe UI");
        using GraphicsPath glyphs = new();
        using StringFormat format = StringFormat.GenericTypographic;
        glyphs.AddString(displayString, family, (int)System.Drawing.FontStyle.Regular, size * 0.8f, PointF.Empty, format);
        RectangleF bounds = glyphs.GetBounds();
        float padding = Math.Max(1.5f, size / 16f);
        float scale = Math.Min(1f, Math.Min((size - 2 * padding) / bounds.Width, (size - 2 * padding) / bounds.Height));
        using Matrix transform = new();
        transform.Translate(-bounds.Left, -bounds.Top);
        transform.Scale(scale, scale, MatrixOrder.Append);
        transform.Translate((size - bounds.Width * scale) / 2f, (size - bounds.Height * scale) / 2f, MatrixOrder.Append);
        glyphs.Transform(transform);
        using SolidBrush brush = new(light ? Color.FromArgb(0x11, 0x11, 0x11) : Color.FromArgb(0xEE, 0xEE, 0xEE));
        graphics.FillPath(brush, glyphs);
    }

    private static void DrawLayers(Graphics graphics, Artwork artwork, int size) {
        Rectangle destination = new(0, 0, size, size);
        using ImageAttributes attributes = new();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        if (artwork.Alert)
            attributes.SetColorMatrix(new ColorMatrix {
                Matrix00 = 0, Matrix11 = 0, Matrix22 = 0,
                Matrix40 = AlertColor.R / 255f, Matrix41 = AlertColor.G / 255f, Matrix42 = AlertColor.B / 255f,
            });
        void DrawLayer(string resource) {
            using Bitmap layer = AppResources.Get<Bitmap>(resource);
            graphics.DrawImage(layer, destination, 0, 0, layer.Width, layer.Height, GraphicsUnit.Pixel, attributes);
        }
        DrawLayer(artwork.Meter!);
        DrawLayer(artwork.Light ? "Battery" : "Battery_dark");
        if (artwork.Alert) attributes.ClearColorMatrix();
        DrawLayer(artwork.Shape!);
    }

    private static void ConfigureGraphics(Graphics graphics) {
        graphics.CompositingMode = CompositingMode.SourceOver;
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }
    private static Icon CreateManagedIcon(Bitmap bitmap) {
        IntPtr iconHandle = bitmap.GetHicon();
        try {
            using Icon borrowed = Icon.FromHandle(iconHandle);
            return (Icon)borrowed.Clone();
        } finally { _ = DestroyIcon(iconHandle); }
    }
}
