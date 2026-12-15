namespace LGSTrayUI;
public partial class NotifyIconResources : ResourceDictionary {
    public NotifyIconResources() => InitializeComponent();
    private void OnMenuClosed(object sender, RoutedEventArgs e) {
        if (sender is ContextMenu { IsOpen: false, DataContext: NotifyIconViewModel { MenuDevice: not null } vm })
            vm.SetMenuDeviceContext(null);
    }
    private void OnDevicesOpened(object sender, RoutedEventArgs e) {
        if (sender is MenuItem item && item.Template?.FindName("SubmenuScrollViewer", item) is ScrollViewer list)
            list.ScrollToTop();
    }
}
