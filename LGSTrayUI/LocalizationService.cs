namespace LGSTrayUI;
public sealed class LocalizationService : ObservableObject {
    private readonly UserSettingsWrapper _settings;
    public LocalizationService(UserSettingsWrapper settings) {
        _settings = settings;
        _settings.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(UserSettingsWrapper.Language)) {
                OnPropertyChanged("Item[]");
                OnPropertyChanged(nameof(CurrentLanguage));
            }
        };
    }
    public string CurrentLanguage => _settings.Language;
    public string this[string key] => Translate(key);
    internal static IReadOnlyDictionary<string, string> GetCatalogForTesting(string language) => GetCatalog(language);
    internal static string TranslateBootstrap(string key) {
        string language = CultureInfo.CurrentUICulture.Name;
        try {
            if (File.Exists(PowerTrayConstants.SettingsPath)) {
                using JsonDocument settings = JsonDocument.Parse(File.ReadAllText(PowerTrayConstants.SettingsPath));
                if (settings.RootElement.ValueKind == JsonValueKind.Object &&
                    settings.RootElement.TryGetProperty("Language", out JsonElement languageElement) &&
                    languageElement.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(languageElement.GetString())) language = languageElement.GetString()!;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            // Bootstrap localization is best effort because this path is used to
            // report a different startup-settings failure.
        }
        return Lookup(language, key);
    }
    public string Translate(string key) => Lookup(CurrentLanguage, key);
    private static string Lookup(string language, string key) =>
        GetCatalog(language).TryGetValue(key, out var value) ? value : English.GetValueOrDefault(key, key);
    private static IReadOnlyDictionary<string, string> GetCatalog(string language) => language switch {
        string id when id.StartsWith("zh", StringComparison.OrdinalIgnoreCase) => Chinese,
        string id when id.StartsWith("ja", StringComparison.OrdinalIgnoreCase) => Japanese,
        _ => English
    };
    private sealed record Translation(string En, string Zh, string Ja);
    private static readonly Dictionary<string, string> English = new(), Chinese = new(), Japanese = new();
    static LocalizationService() {
        using var stream = AppResources.Open("Strings.json");
        foreach (var (key, row) in JsonSerializer.Deserialize<Dictionary<string, Translation>>(stream)!) {
            English.Add(key, row.En);
            Chinese.Add(key, row.Zh);
            Japanese.Add(key, row.Ja);
        }
    }
}
