using System.Windows;

namespace Adapter.Desktop;

public partial class ModelsWindow : Window
{
    private readonly ModelsViewModel _model;

    internal ModelsWindow(ModelsViewModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
    }

    private async void Check(object sender, RoutedEventArgs e)
    {
        Scroll.ScrollToTop();
        await _model.CheckAsync();
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _model.Cancel();
        base.OnClosed(e);
    }
}
