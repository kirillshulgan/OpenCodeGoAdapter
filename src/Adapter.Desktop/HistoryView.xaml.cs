using System.Windows;
using System.Windows.Controls;

namespace Adapter.Desktop;

public partial class HistoryView : UserControl
{
    public HistoryView() => InitializeComponent();

    private void Choose(object sender, SelectionChangedEventArgs e)
    {
        // ItemsSource replacement first clears the selector. The view model owns the stable key.
        if (DataContext is HistoryViewModel model && Records.SelectedItem is HistoryRow row)
            model.Select(row);
    }

    private void Resize(object sender, SizeChangedEventArgs e)
    {
        var compact = ActualWidth < 665;
        Right.Width = compact ? new GridLength(0) : new GridLength(12, GridUnitType.Star);
        Grid.SetColumn(Details, compact ? 0 : 1);
        Grid.SetRow(Details, compact ? 1 : 0);
        ListCard.Margin = compact ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 12, 0);
        Records.MaxHeight = compact ? 210 : 386;
    }
}
