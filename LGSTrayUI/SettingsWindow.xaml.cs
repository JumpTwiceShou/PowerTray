using System.Windows.Controls.Primitives;
using System.Windows.Input;
namespace LGSTrayUI;
// Use the actual text scale when the current monitor limits the window width.
public sealed class CompactLayoutConverter : IMultiValueConverter {
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [double width, double fontSize] && width < System.Convert.ToDouble(parameter, CultureInfo.InvariantCulture) * fontSize;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class SettingsWindow : Window {
    private SettingsViewModel? _viewModel;
    private HwndSource? _source;
    private Size? _lastPreferredSize;
    public SettingsWindow() {
        InitializeComponent();
        SourceInitialized += (_, _) => {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(OnWindowMessage);
        };
        Loaded += (_, _) => ApplyWindowBounds(animate: false);
        StateChanged += (_, _) => Dispatcher.BeginInvoke(() => SettingsWindowPlacement.Apply(this));
        DataContextChanged += (_, e) => SetViewModel(e.NewValue as SettingsViewModel);
        ThemeWindowInterop.Attach(this);
        Closed += (_, _) => {
            _source?.RemoveHook(OnWindowMessage);
            SetViewModel(null);
        };
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) {
        // Let WPF apply its DPI change before fitting the native window to the current monitor.
        if (message is 0x02E0 or 0x007E or 0x001A or 0x0232) Dispatcher.BeginInvoke(() => SettingsWindowPlacement.Apply(this));
        return IntPtr.Zero;
    }
    private void SetViewModel(SettingsViewModel? viewModel) {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = viewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(SettingsViewModel.WindowWidth)
                or nameof(SettingsViewModel.WindowHeight) or nameof(SettingsViewModel.WindowMinWidth)
                or nameof(SettingsViewModel.WindowMinHeight))
            Dispatcher.BeginInvoke(() => ApplyWindowBounds(animate: IsLoaded));
    }
    private void OnTrayToolTipModeSelectionChanged(object sender, SelectionChangedEventArgs e) {
        if (!IsLoaded || sender is not ComboBox { SelectedValue: TrayToolTipMode selectedMode } || _viewModel == null) return;
        _viewModel.ApplyTrayToolTipModeFromUser(selectedMode, this);
    }
    private void CommitSlider(object sender, RoutedEventArgs e) {
        if (e is KeyEventArgs key && key.Key is not (Key.Left or Key.Right or Key.Up or Key.Down
            or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
        if (sender == UiScaleSlider) _viewModel?.CommitUiScaleValue();
        else if (sender is Slider { DataContext: DeviceSettingsItemViewModel device }) device.CommitThresholdPercent();
        else if (sender is Slider { DataContext: SettingsViewModel settings }) settings.CommitDefaultThresholdPercent();
    }
    private void OnAliasPreviewTextInput(object sender, TextCompositionEventArgs e) {
        if (sender is TextBox textBox && WouldCreateLeadingWhitespace(textBox, e.Text)) e.Handled = true;
    }
    private void OnAliasPasting(object sender, DataObjectPastingEventArgs e) {
        if (sender is not TextBox textBox || !e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText, true) ||
            e.SourceDataObject.GetData(DataFormats.UnicodeText) is not string pasteText ||
            !WouldCreateLeadingWhitespace(textBox, pasteText)) return;
        string sanitizedText = pasteText.TrimStart();
        e.CancelCommand();
        if (sanitizedText.Length == 0) return;
        int selectionStart = textBox.SelectionStart;
        string currentText = textBox.Text ?? string.Empty;
        textBox.Text = currentText.Remove(selectionStart, textBox.SelectionLength).Insert(selectionStart, sanitizedText);
        textBox.SelectionStart = selectionStart + sanitizedText.Length;
        textBox.SelectionLength = 0;
    }

    private static bool WouldCreateLeadingWhitespace(TextBox textBox, string insertedText) {
        string currentText = textBox.Text ?? string.Empty;
        int selectionStart = Math.Clamp(textBox.SelectionStart, 0, currentText.Length);
        int selectionLength = Math.Clamp(textBox.SelectionLength, 0, currentText.Length - selectionStart);
        string proposedText = currentText.Remove(selectionStart, selectionLength)
            .Insert(selectionStart, insertedText ?? string.Empty);
        return proposedText.Length > 0 && char.IsWhiteSpace(proposedText[0]);
    }

    private void ApplyWindowBounds(bool animate) {
        if (_viewModel == null) return;
        Size preferred = new(_viewModel.WindowWidth, _viewModel.WindowHeight);
        if (animate && _lastPreferredSize == preferred) return;
        _lastPreferredSize = preferred;
        SettingsWindowPlacement.Apply(this, preferred, new Size(_viewModel.WindowMinWidth, _viewModel.WindowMinHeight));
    }
}
