using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Adapter.Desktop;

public partial class HostSettingsView : UserControl
{
    public HostSettingsView() => InitializeComponent();
    private HostSettingsViewModel Model => (HostSettingsViewModel)DataContext;

    private void DeviceChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is HostSettingsViewModel model) model.HostEdited();
    }

    private async void VerifyClick(object sender, RoutedEventArgs e)
    {
        var check = Model.CheckHostAsync(Device.Password);
        if (!check.IsCompleted) Cancel.Focus();
        await check;
        if (IsVisible && IsKeyboardFocusWithin && Save.IsEnabled) Save.Focus();
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        var save = Model.SaveHostAsync();
        if (!save.IsCompleted) Cancel.Focus();
        await save;
    }

    private void CancelClick(object sender, RoutedEventArgs e) => Model.CancelHost();

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Model.CanCancelHost) return;
        Model.CancelHost();
        e.Handled = true;
    }
}
