using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Adapter.Desktop;
using LiveChartsCore.SkiaSharpView;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI.Screens;
using Spectre.Console;
using Grid = System.Windows.Controls.Grid;
using TextBlock = System.Windows.Controls.TextBlock;

internal sealed partial class Checks
{
    private static int RenderedBars(StatisticsView page, bool dark)
    {
        var chart = page.Chart;
        var width = (int)chart.ActualWidth;
        var height = (int)chart.ActualHeight;
        if (width <= 0 || height <= 0) return 0;
        var frame = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        frame.Render(chart);
        var pixels = new byte[width * height * 4];
        frame.CopyPixels(pixels, width * 4, 0);
        var bars = 0;
        var previous = false;
        for (var x = 0; x < width; x++)
        {
            var filled = false;
            for (var offset = x * 4; offset < pixels.Length; offset += width * 4)
            {
                if (pixels[offset] != (dark ? 185 : 120) || pixels[offset + 1] != (dark ? 213 : 130) ||
                    pixels[offset + 2] != (dark ? 92 : 0)) continue;
                filled = true;
                break;
            }
            if (filled && !previous) bars++;
            previous = filled;
        }
        return bars;
    }

    private static IEnumerable<Grid> RowGrids(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Grid { DataContext: StatisticRow } row) yield return row;
            else foreach (var item in RowGrids(child)) yield return item;
        }
    }

    private static void CompareStatistics(AdapterServer server, StatisticsView page, StatisticsViewModel view)
    {
        page.UpdateLayout();
        var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(output)
        });
        console.Profile.Width = 160;
        var profiles = server.RunningServices!.GetRequiredService<AdapterProfile[]>();
        Check(profiles.Length > 0, "Parity test needs the OpenCode ID row");
        console.Write(new StatisticsScreen(server.Language, profiles).Render(view.Totals!));
        var lines = output.ToString().Split('\n', StringSplitOptions.TrimEntries);
        var desktop = RowGrids(page.Summary).ToDictionary(
            grid => ((TextBlock)grid.Children[0]).Text, grid => ((TextBlock)grid.Children[1]).Text);
        Check(desktop.Count == 21, "Missing summary rows");
        var compared = 0;
        foreach (var (label, value) in desktop)
        {
            if (label == view["Aborted"] || label == view["Usage"] || label == server.Language["Statistics.SuccessRate"])
                continue;
            var line = lines.SingleOrDefault(l => l.StartsWith(label + " ", StringComparison.Ordinal));
            Check(line != null && line[label.Length..].Trim() == value, $"CLI/Desktop mismatch: {label}");
            compared++;
        }
        Check(compared == 18, "Incomplete F4 comparison");
    }

    private static async Task ExerciseStatisticsAsync(AdapterServer server, DesktopViewModel model, MainWindow window)
    {
        var metrics = server.Metrics!;
        var view = model.Statistics;
        var page = window.StatisticsPage;
        var settings = server.Settings!;
        await settings.SaveSharedAsync(settings.Shared with { MaxRequestHistory = 30 });
        metrics.ResetStatistics();
        window.Width = 1060;
        window.Height = 990;
        window.Navigation.SelectedIndex = (int)DesktopPage.Statistics;
        await WaitAsync(() => page.IsVisible && view.Totals?.TotalRequests == 0, "Statistics unavailable");
        Check(model.PageTitle == "Statistics" && view.Hint == view["Empty"] && Grid.GetRow(page.Caption) == 0, "Empty statistics");
        CompareStatistics(server, page, view);

        RequestMetrics Begin(int id, SessionResolutionMethodEnum source = SessionResolutionMethodEnum.ConversationAnchor) =>
            metrics.BeginRequest(new SessionResolutionResult { SessionId = $"stat-{id}", ResolutionMethod = source });
        void End(RequestMetricsSnapshot snapshot, double seconds) =>
            Check(metrics.CompleteRequest(snapshot with { DurationSeconds = seconds }), "Statistics completion");
        double?[] Values() => ((ColumnSeries<double?>)view.Series[0]).Values!.ToArray();

        var tools = Begin(1, SessionResolutionMethodEnum.OpenCode);
        var text = Begin(2);
        tools.MarkResponseHeadersReceived(true);
        tools.SetToolCallCount(2);
        End(tools.Complete(200), 1);
        await WaitAsync(() => view.Totals?.TotalRequests == 1, "Tools-only result");
        Check(view.Totals is { ToolCalls: 2, ActiveRequests: 1, PeakActiveRequests: 2, InputTokens: null,
            AverageTTFTSeconds: null, AverageTokensPerSecond: null }, "Tool-only response invented usage or timing");
        page.Selector.SelectedIndex = 1;
        Check(view.Hint == view["Missing"] && !view.HasMeasurements && Values() is [null], "Missing TTFT");
        CompareStatistics(server, page, view);

        text.MarkResponseHeadersReceived(true);
        text.MarkTextDelta(0.5);
        text.MarkTextDelta(2.5);
        text.ApplyUsage(new(100, 21, 50));
        End(text.Complete(200), 3);
        var interrupted = Begin(3, SessionResolutionMethodEnum.InteractionFallback);
        interrupted.MarkResponseHeadersReceived(true);
        interrupted.MarkTextDelta(0.25);
        End(interrupted.Complete(200, isStreamAborted: true), 1);
        var zero = Begin(4, SessionResolutionMethodEnum.Temporary);
        zero.ApplyUsage(new(100, 0, 0));
        End(zero.Complete(200), 0.5);
        End(Begin(5).Complete(429), 0.5);
        End(Begin(6).Complete(504, isTimedOut: true), 7);
        End(Begin(7).Complete(null, isCancelled: true), 1);
        await WaitAsync(() => view.Totals?.TotalRequests == 7 && Grid.GetRow(page.Caption) == 1, "Statistics did not refresh");
        Check(view.Totals is { SuccessfulRequests: 3, FailedRequests: 3, CancelledRequests: 1, TimedOutRequests: 1,
            RateLimitedRequests: 1, AbortedStreams: 1, RequestsWithUsage: 2, AverageDurationSeconds: 2,
            AverageTTFTSeconds: 0.375, AverageTokensPerSecond: 10, InputTokens: 200, OutputTokens: 21,
            CachedTokens: 50, CacheHitPercentage: 25, SuccessPercentage: 50, ToolCalls: 2 }, "Mixed statistics");
        Check(Values() is [null, 0.5, 0.25, null, null, null, null], "TTFT slots");
        CompareStatistics(server, page, view);
        try { await WaitAsync(() => RenderedBars(page, true) == 2, "TTFT bars not rendered"); }
        catch (TimeoutException)
        {
            Capture(window.Layout, "statistics-diagnostic", folder: "stage7");
            Console.Error.WriteLine($"Chart {page.Chart.ActualWidth} x {page.Chart.ActualHeight}, loaded={page.Chart.CoreChart.IsLoaded}, bars={RenderedBars(page, true)}, dark={model.Dark}, step={view.YAxes[0].MinStep}");
            throw;
        }
        Capture(window.Layout, "statistics-en", folder: "stage7");
        window.Navigation.SelectedIndex = (int)DesktopPage.Overview;
        await WaitAsync(() => !page.IsVisible, "Chart still visible");
        window.Navigation.SelectedIndex = (int)DesktopPage.Statistics;
        await WaitAsync(() => page.IsVisible && RenderedBars(page, true) == 2, "Reopen statistics");
        page.Selector.SelectedIndex = 0;
        await WaitAsync(() => RenderedBars(page, true) == 7, "Duration bars not rendered");
        page.Selector.SelectedIndex = 2;
        Check(Values() is [null, 100, null, 100, null, null, null], "Input slots");
        await WaitAsync(() => page.Chart.IsVisible && view.YAxes[0].MaxLimit >= 100 && RenderedBars(page, true) == 2,
            "Input bars not rendered");
        page.Selector.SelectedIndex = 3;
        Check(Values() is [null, 21, null, 0, null, null, null] &&
            view.XAxes[0].Labels![0] == "—" && view.XAxes[0].Labels![3] == "0", "Missing and zero output");
        await model.LanguageCommand.ExecuteAsync("ru");
        await model.ThemeCommand.ExecuteAsync("Light");
        await WaitAsync(() => model.PageTitle == "Статистика" && page.Selector.SelectedIndex == 3, "Statistics language");
        CompareStatistics(server, page, view);
        await WaitAsync(() => RenderedBars(page, false) == 1, "Output bars not rendered");
        Capture(window.Layout, "statistics-ru", folder: "stage7");
        page.Selector.SelectedIndex = 0;
        Check(Values() is [1, 3, 1, 0.5, 0.5, 7, 1], "Duration slots");
        for (var i = 1; i <= 35; i++) End(Begin(i).Complete(200), i);
        await WaitAsync(() => view.Totals?.TotalRequests == 42, "Burst not reflected");
        Check(Values() is [16, .., 35] && Values().Length == 20 && metrics.HistoryCount == 30, "Unbounded chart");
        window.Width = 720;
        window.Height = 600;
        await WaitAsync(() => page.Columns == 1, "Compact statistics");
        await WaitAsync(() => RenderedBars(page, false) == 20, "Duration bars not rendered");
        Capture(window.Layout, "statistics-compact", folder: "stage7");
        metrics.ClearRequestHistory();
        await WaitAsync(() => view.Hint == view["Empty"] && view.Totals?.TotalRequests == 42, "Clear changed totals");
        Check(Grid.GetRow(page.Caption) == 0 && Values().Length == 0, "Stale chart");
        metrics.ResetStatistics();
        await WaitAsync(() => view.Totals?.TotalRequests == 0, "Reset did not propagate");
        CompareStatistics(server, page, view);
        Console.WriteLine("F4 / Desktop: 18 matching rows per snapshot, EN + RU; 4 chart series, missing values, zero, reset and bounded history OK");
    }
}
