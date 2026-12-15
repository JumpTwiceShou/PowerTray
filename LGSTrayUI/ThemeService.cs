using System.Windows.Media;
namespace LGSTrayUI;
public sealed class ThemeService {
    internal const double SettingsComboWidthBase = 176.0, TrayToolTipModeComboWidthBase = 204.0;
    private readonly UserSettingsWrapper _settings;
    private static string _language = "en-US";
    private static string _uiScaleMode = "standard";
    public ThemeService(UserSettingsWrapper settings) {
        _settings = settings;
        ApplySettings();
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        CheckTheme.StaticPropertyChanged += OnThemeChanged;
    }
    public static double CurrentScale => GetScale(_uiScaleMode);
    public static double GetScale(string? uiScaleMode) => uiScaleMode?.ToLowerInvariant() switch {
        "small" => 0.94,
        "large" => 1.12,
        "maximum" => 1.25,
        _ => 1.00,
    };
    public static void ApplyCurrentResources() {
        ApplyPalette(CheckTheme.LightTheme);
        ApplyTypography(_language, _uiScaleMode);
    }
    private void ApplySettings() {
        _language = _settings.Language;
        _uiScaleMode = _settings.UiScaleMode;
        CheckTheme.SetThemeMode(_settings.ThemeMode);
        ApplyCurrentResources();
    }
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(_settings.ThemeMode) or nameof(_settings.Language) or nameof(_settings.UiScaleMode))
            ApplySettings();
    }
    private static void OnThemeChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(CheckTheme.LightTheme) or nameof(CheckTheme.ThemeMode)) ApplyCurrentResources();
    }
    private static readonly (string Key, string Light, string Dark)[] Colors = [
        ("AccentBrush", "#2563EB", "#4F8CF7"), ("AccentHoverBrush", "#1D4ED8", "#6EA2FF"),
        ("SettingsCanvasBrush", "#F5F6FA", "#121419"), ("SettingsAccentBrush", "#4555D8", "#A6ADFF"),
        ("SelectionFillBrush", "#ECEEFF", "#303559"), ("SettingsFillBrush", "#495AE0", "#5867EA"),
        ("CardLineBrush", "#E1E4ED", "#303641"), ("RowLineBrush", "#ECEEF4", "#303540"),
        ("OnlineBrush", "#057859", "#5ED8AD"), ("LowBrush", "#AB5404", "#FFB368"),
        ("CriticalBrush", "#C22B38", "#FF8089"), ("SwitchOffBrush", "#737E91", "#A1AABB"),
        ("ControlAccentBrush", "#4B56D4", "#A4AEFF"), ("ControlInkBrush", "#FFFFFF", "#1A2144"),
        ("ControlHoverBrush", "#3945BC", "#BBC3FF"), ("InactiveBrush", "#D6DBE4", "#414857"),
        ("InactiveInkBrush", "#8C96A6", "#828DA0"), ("QuietFillBrush", "#EEF0FC", "#30364C"),
        ("ActionBrush", "#FFFFFF", "#2A303B"), ("ActionHoverBrush", "#F2F4FA", "#343B48"),
        ("ActionEdgeBrush", "#D5DBE7", "#3B4351"), ("ActionBarBrush", "#F9FAFD", "#191D24"),
        ("AccentPressedBrush", "#1E40AF", "#8BB6FF"), ("WindowBackgroundBrush", "#F3F5F8", "#121417"),
        ("SurfaceBrush", "#FFFFFF", "#1B1F26"), ("SurfaceElevatedBrush", "#FFFFFF", "#20252D"),
        ("MutedSurfaceBrush", "#EEF2F7", "#252B33"), ("BorderBrushSoft", "#D7DEE8", "#343B46"),
        ("TextBrush", "#111827", "#F3F4F6"), ("MutedTextBrush", "#5B6472", "#A7AFBC"),
        ("DisabledTextBrush", "#9CA3AF", "#6F7785"), ("ErrorTextBrush", "#B42318", "#FF8F85"),
        ("ButtonBackgroundBrush", "#EEF2FF", "#1E2C44"), ("ButtonHoverBrush", "#DBEAFE", "#263A5C"),
        ("ButtonPressedBrush", "#BFDBFE", "#314E7D"), ("ButtonBorderBrush", "#C7D2FE", "#365887"),
        ("ButtonTextBrush", "#1E3A8A", "#D7E8FF"), ("InputBackgroundBrush", "#FFFFFF", "#151922"),
        ("InputBorderBrush", "#CBD5E1", "#384150"), ("NavigationHoverBrush", "#E8EEF7", "#232B36"),
        ("SliderTrackBrush", "#DCE4EF", "#353C47"), ("BadgeBackgroundBrush", "#F8FAFC", "#202631"),
        ("BadgeBorderBrush", "#CBD5E1", "#3A4658"), ("MetaPillBackgroundBrush", "#F8FAFC", "#202631"),
        ("MenuBackgroundBrush", "#FFFFFF", "#181B21"), ("MenuHoverBrush", "#E8EEF7", "#252B34"),
        ("MenuSeparatorBrush", "#E2E8F0", "#343B46"), ("TooltipBackgroundBrush", "#FFFFFF", "#1B1F26"),
        ("NavigationSelectedTextBrush", "#FFFFFF", "#FFFFFF"),
    ];
    private static readonly (string PopupKey, string ColorKey)[] MenuColors = [
        ("TrayMenuResolvedBackgroundBrush", "MenuBackgroundBrush"), ("TrayMenuResolvedBorderBrush", "BorderBrushSoft"),
        ("TrayMenuResolvedForegroundBrush", "TextBrush"), ("TrayMenuResolvedMutedBrush", "MutedTextBrush"),
        ("TrayMenuResolvedHoverBrush", "MenuHoverBrush"), ("TrayMenuResolvedSeparatorBrush", "MenuSeparatorBrush"),
        ("TrayMenuResolvedAccentBrush", "ControlAccentBrush"),
        ("TrayMenuResolvedInkBrush", "ControlInkBrush"), ("TrayMenuResolvedTintBrush", "QuietFillBrush"),
        ("TrayMenuResolvedBatteryBrush", "OnlineBrush"), ("TrayMenuResolvedLowBrush", "LowBrush"),
        ("TrayMenuResolvedCriticalBrush", "CriticalBrush"),
    ];
    private static readonly Dictionary<string, SolidColorBrush> Light = Colors.ToDictionary(c => c.Key, c => Brush(c.Light));
    private static readonly Dictionary<string, SolidColorBrush> Dark = Colors.ToDictionary(c => c.Key, c => Brush(c.Dark));
    private static void ApplyPalette(bool light) {
        if (Application.Current == null) return;
        var resources = Application.Current.Resources;
        foreach (var (key, brush) in light ? Light : Dark) resources[key] = brush;
        ApplyTrayMenuPalette(resources, light);
        resources["ShadowColor"] = light ? Color.FromRgb(0x64, 0x74, 0x8B) : Color.FromRgb(0x00, 0x00, 0x00);
        resources["IsDarkTheme"] = !light;
        resources[SystemColors.WindowBrushKey] = resources["SurfaceBrush"];
        resources[SystemColors.ControlBrushKey] = resources["SurfaceBrush"];
        resources[SystemColors.ControlTextBrushKey] = resources["TextBrush"];
        resources[SystemColors.MenuBrushKey] = resources["MenuBackgroundBrush"];
        resources[SystemColors.MenuTextBrushKey] = resources["TextBrush"];
        resources[SystemColors.HighlightBrushKey] = resources["AccentBrush"];
        resources[SystemColors.HighlightTextBrushKey] = resources["NavigationSelectedTextBrush"];
        resources[SystemColors.GrayTextBrushKey] = resources["DisabledTextBrush"];
    }

    internal static void ApplyTrayMenuPalette(ResourceDictionary resources, bool light) {
        var palette = light ? Light : Dark;
        foreach (var (target, source) in MenuColors) resources[target] = palette[source];
        if (Application.Current?.Resources is { } app && !ReferenceEquals(app, resources)) {
            if (app["UIFontFamily"] is FontFamily font) resources["UIFontFamily"] = font;
            if (app["UIMenuFontSize"] is double size) resources["UIMenuFontSize"] = size;
        }
    }
    private static readonly (string Key, double Value)[] Sizes = [
        ("UIFontSize", 14.0), ("UICaptionFontSize", 12.5), ("UISectionTitleFontSize", 16.0),
        ("UIPageTitleFontSize", 24.0), ("UIDialogTitleFontSize", 18.0), ("UIDialogDetailFontSize", 12.5),
        ("UIMonospaceFontSize", 12.5), ("UIButtonMinHeight", 32.0), ("UIInputMinHeight", 34.0),
        ("UISettingsComboWidth", SettingsComboWidthBase),
        ("UITrayToolTipModeComboWidth", TrayToolTipModeComboWidthBase), ("UIComboItemMinHeight", 30.0),
        ("UISidebarWidth", 178.0), ("UIFieldWidth", 120.0), ("UIDefaultWidth", 116.0),
        ("UIDeviceNameWidth", 356.0), ("UIThresholdWidth", 190.0),
        ("UIDiagnosticsMinHeight", 430.0),
        ("UIPercentWidth", 50.0), ("UIBatterySize", 20.0), ("UIScaleWidth", 240.0),
    ];
    private static void ApplyTypography(string language, string uiScaleMode) {
        if (Application.Current == null) return;
        double scale = GetScale(uiScaleMode);
        ResourceDictionary resources = Application.Current.Resources;
        resources["UIFontFamily"] = GetFontFamily(language);
        resources["UISettingsRowHeight"] = Math.Clamp(50.0 * scale, 48.0, 52.0);
        foreach (var (key, size) in Sizes) resources[key] = size * scale;
        resources["UIMenuFontSize"] = Math.Clamp(13 * scale, 12.5, 15);
        resources["UITrayWidth"] = Math.Round(Math.Clamp(268 * scale, 252, 324));
    }
    private static FontFamily GetFontFamily(string language) => language switch {
        string value when value.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) =>
            new FontFamily("Microsoft YaHei UI, Segoe UI, Yu Gothic UI, Meiryo"),
        string value when value.Equals("ja-JP", StringComparison.OrdinalIgnoreCase) =>
            new FontFamily("Meiryo UI, Yu Gothic UI, Meiryo, Segoe UI, Microsoft YaHei UI"),
        _ => new FontFamily("Segoe UI, Microsoft YaHei UI, Yu Gothic UI, Meiryo"),
    };
    private static SolidColorBrush Brush(string color) {
        SolidColorBrush brush = new((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
