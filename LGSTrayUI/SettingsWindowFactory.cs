namespace LGSTrayUI;
public sealed class SettingsWindowFactory(SettingsViewModel viewModel) {
    private SettingsWindow? _window;
    public void Show() {
        if (_window == null) {
            _window = new SettingsWindow {
                DataContext = viewModel,
            };
            _window.Closed += (_, _) => _window = null;
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
