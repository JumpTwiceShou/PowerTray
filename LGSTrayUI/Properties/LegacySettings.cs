using System.Configuration;
namespace LGSTrayUI.Properties;
// Keep the original fully qualified type and setting names for existing user.config files.
internal sealed class Settings : ApplicationSettingsBase {
    public static Settings Default { get; } = (Settings)Synchronized(new Settings());
    [UserScopedSetting, DefaultSettingValue("<?xml version=\"1.0\" encoding=\"utf-16\"?>\r\n" +
        "<ArrayOfString xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" " +
        "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n  <string />\r\n</ArrayOfString>")]
    public StringCollection SelectedDevices {
        get => (StringCollection)this[nameof(SelectedDevices)];
        set => this[nameof(SelectedDevices)] = value;
    }
    [UserScopedSetting, DefaultSettingValue("False")] public bool NumericDisplay {
        get => (bool)this[nameof(NumericDisplay)];
        set => this[nameof(NumericDisplay)] = value;
    }
}
