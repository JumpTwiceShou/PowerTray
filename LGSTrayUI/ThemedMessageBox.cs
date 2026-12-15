using System.Windows.Media;
namespace LGSTrayUI;
public sealed partial class ThemedMessageBox : Window {
    public static Func<string, string>? Translate { get; set; }
    private string? _choice;
    internal ThemedMessageBox(Window? owner, string message, string title, IReadOnlyList<ThemedDialogOption> options, string? detail) {
        ThemeService.ApplyCurrentResources();
        InitializeComponent();
        Title = Heading.Text = title;
        Body.Text = message;
        if (string.IsNullOrWhiteSpace(detail)) Details.Visibility = Visibility.Collapsed;
        else Details.Text = detail;
        Owner = owner ?? Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive && x != this);
        WindowStartupLocation = Owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        double scale = ThemeService.CurrentScale;
        double area = SystemParameters.WorkArea.Width;
        Width = area <= 0 ? 460 * scale : Math.Max(360, Math.Min(460 * scale, area - 48));
        foreach (var option in options) {
            var button = new Button {
                Content = new TextBlock {
                    Text = option.Text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 180 * scale
                }, MinWidth = 92 * scale, Padding = new Thickness(14 * scale, 7 * scale, 14 * scale, 7 * scale),
                Margin = new Thickness(8 * scale, 0, 0, 0), IsDefault = option.IsDefault, IsCancel = option.IsCancel
            };
            if (option.IsDestructive) {
                button.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
                button.BorderBrush = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
                button.Foreground = Brushes.White;
            }
            button.Click += (_, _) => {
                _choice = option.Result;
                DialogResult = true;
            };
            Actions.Children.Add(button);
        }
        ThemeWindowInterop.Attach(this);
    }

    public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxResult defaultResult) {
        ThemedDialogOption[] options = buttons == MessageBoxButton.YesNo
            ? [new(Label("Yes"), "Yes", defaultResult == MessageBoxResult.Yes),
               new(Label("No"), "No", defaultResult == MessageBoxResult.No, IsCancel: true)]
            : [new(Label("OK"), "OK", IsDefault: true)];
        var dialog = new ThemedMessageBox(null, message, title, options, null);
        dialog.ShowDialog();
        return Enum.TryParse(dialog._choice, out MessageBoxResult choice) ? choice : defaultResult;
    }

    internal static string Label(string key) {
        try {
            string? label = Translate?.Invoke(key);
            return string.IsNullOrWhiteSpace(label) ? key : label;
        } catch { return key; }
    }
    public static string ShowOptions(string message, string title, IReadOnlyList<ThemedDialogOption> options, string? detail = null) =>
        Choose(null, message, title, options, detail);
    public static string ShowOptions(Window owner, string message, string title, IReadOnlyList<ThemedDialogOption> options,
        string? detail = null) => Choose(owner ?? throw new ArgumentNullException(nameof(owner)), message, title, options, detail);
    private static string Choose(Window? owner, string message, string title, IReadOnlyList<ThemedDialogOption> options, string? detail) {
        var dialog = new ThemedMessageBox(owner, message, title, options, detail);
        dialog.ShowDialog();
        return dialog._choice ?? options.FirstOrDefault(o => o.IsCancel)?.Result ?? string.Empty;
    }
}

public sealed record ThemedDialogOption(string Text, string Result, bool IsDefault = false, bool IsCancel = false,
    bool IsDestructive = false);
