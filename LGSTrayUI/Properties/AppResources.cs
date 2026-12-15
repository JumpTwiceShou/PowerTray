namespace LGSTrayUI;
internal static class AppResources {
    private static readonly System.Resources.ResourceManager Manager = new("LGSTrayUI.Properties.Resources", typeof(AppResources).Assembly);
    private static readonly string? EntryVersion = Assembly.GetEntryAssembly()?
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
    internal static string? Version => string.IsNullOrWhiteSpace(EntryVersion) ? null : EntryVersion;
    internal static Stream Open(string name) => typeof(AppResources).Assembly.GetManifestResourceStream(name)
        ?? throw new System.Resources.MissingManifestResourceException(name);
    internal static T Get<T>(string name) => Manager.GetObject(name) is T value
        ? value : throw new System.Resources.MissingManifestResourceException(name);
}
