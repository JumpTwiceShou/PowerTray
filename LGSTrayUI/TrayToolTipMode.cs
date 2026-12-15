namespace LGSTrayUI;
public enum TrayToolTipMode { Disabled = 0, WindowsNative = 1, PowerTrayCustom = 2, }

internal static class TrayToolTipModePolicy {
    public const TrayToolTipMode DefaultMode = TrayToolTipMode.PowerTrayCustom;
    private static readonly Dictionary<string, TrayToolTipMode> Modes =
        Enum.GetValues<TrayToolTipMode>().ToDictionary(mode => mode.ToString(), StringComparer.OrdinalIgnoreCase);
    public static TrayToolTipMode Parse(string? value) => Modes.GetValueOrDefault(value?.Trim() ?? "", DefaultMode);
    public static string Serialize(TrayToolTipMode mode) => (Enum.IsDefined(mode) ? mode : DefaultMode).ToString();
}

internal readonly record struct TrayToolTipModeChangeDecision(bool ShouldSave, bool ShouldPromptForRestart);

internal static class TrayToolTipModeChangePolicy {
    public static TrayToolTipModeChangeDecision Evaluate(TrayToolTipMode effectiveMode, TrayToolTipMode savedMode,
        TrayToolTipMode requestedMode) {
        TrayToolTipMode normalizedRequested = TrayToolTipModePolicy.Parse(TrayToolTipModePolicy.Serialize(requestedMode));
        if (normalizedRequested == savedMode) return new(false, false);
        return new(ShouldSave: true, ShouldPromptForRestart: normalizedRequested != effectiveMode);
    }
}

internal readonly record struct TrayToolTipRegistration(bool UsesNativeText, bool UsesCustomContent,
    bool SubscribesCustomOpenEvent) {
    public static TrayToolTipRegistration For(TrayToolTipMode mode) => mode switch {
        TrayToolTipMode.Disabled => new(false, false, false),
        TrayToolTipMode.WindowsNative => new(true, false, false),
        _ => new(false, true, true),
    };
}
