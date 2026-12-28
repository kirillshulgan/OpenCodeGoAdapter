using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LiveChartsCore.Kernel;

namespace Adapter.Desktop;

public partial class StatisticsView : UserControl
{
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(nameof(Columns), typeof(int), typeof(StatisticsView), new PropertyMetadata(2));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        private set => SetValue(ColumnsProperty, value);
    }

    public StatisticsView()
    {
        InitializeComponent();
        Chart.IsVisibleChanged += (_, _) =>
        {
            if (!Chart.IsVisible) return;
            // A collapsed chart can receive its first values before WPF has assigned its size.
            Dispatcher.InvokeAsync(() =>
            {
                if (Chart.IsVisible)
                    Chart.CoreChart.Update(new ChartUpdateParams { Throttling = false });
            }, DispatcherPriority.ContextIdle);
        };
    }

    private void Resize(object sender, SizeChangedEventArgs e) => Columns = ActualWidth < 690 ? 1 : 2;
}
