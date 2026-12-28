using CommunityToolkit.Mvvm.ComponentModel;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Metrics;
using SkiaSharp;

namespace Adapter.Desktop;

public sealed partial class StatisticRow(string label, Func<ApplicationStatistics, string> read) : ObservableObject
{
    public string Label { get; } = label;
    [ObservableProperty] private string value = "—";
    internal void Update(ApplicationStatistics snapshot) => Value = read(snapshot);
}

public sealed record StatisticGroup(string Title, StatisticRow[] Rows);

public sealed partial class StatisticsViewModel : ObservableObject
{
    private readonly AdapterServer _server;
    private readonly ColumnSeries<double?> _bars = new() { Values = Array.Empty<double?>() };
    private IReadOnlyList<ChartSample> _samples = [];
    private long _revision = -1;
    private bool _reading;
    internal ApplicationStatistics? Totals { get; private set; }
    public string this[string key] => _server.Language["Desktop.Stats" + key];
    public ISeries[] Series { get; }
    public Axis[] XAxes { get; } = [new Axis
    {
        MinStep = 1, ForceStepToMin = true, TextSize = 11, SeparatorsPaint = null
    }];
    public Axis[] YAxes { get; } = [new Axis
    {
        MinLimit = 0, TextSize = 11, ForceStepToMin = true, MinStep = 1,
        SeparatorsPaint = new SolidColorPaint(new SKColor(125, 146, 162, 65)) { StrokeThickness = 1 }
    }];

    [ObservableProperty] private StatisticGroup[] groups = [];
    [ObservableProperty] private int metric;
    [ObservableProperty] private bool hasMeasurements;
    [ObservableProperty] private string hint = "";

    internal StatisticsViewModel(AdapterServer server)
    {
        _server = server;
        Series = [_bars];
        Translate();
    }

    internal void ApplyTheme(bool dark)
    {
        var text = dark ? new SKColor(182, 199, 214) : new SKColor(80, 102, 120);
        XAxes[0].LabelsPaint = new SolidColorPaint(text);
        YAxes[0].LabelsPaint = new SolidColorPaint(text);
        _bars.Fill = new SolidColorPaint(dark ? new SKColor(92, 213, 185) : new SKColor(0, 130, 120));
    }

    internal void Translate()
    {
        var language = _server.Language;
        OnPropertyChanged("Item[]");
        static string Count(long? value) => value?.ToString("N0") ?? "—";
        static string Measure(double? value, string unit) =>
            value.HasValue ? $"{value:0.###}{(unit == "%" ? "" : " ")}{unit}" : "—";
        StatisticRow Row(string key, Func<ApplicationStatistics, string> read) => new(language[key], read);
        Groups =
        [
            new(language["Statistics.Requests"],
            [
                Row("Dashboard.TotalRequests", s => Count(s.TotalRequests)),
                Row("Statistics.Load", s => $"{s.ActiveRequests} / {s.PeakActiveRequests}"),
                Row("Sessions.Outcomes", s => $"{s.SuccessfulRequests} / {s.FailedRequests} / {s.CancelledRequests} / {s.TimedOutRequests}"),
                Row("Statistics.Limits", s => Count(s.RateLimitedRequests)),
                Row("Desktop.StatsAborted", s => Count(s.AbortedStreams)),
                Row("Dashboard.Uptime", s => s.Uptime.ToString(@"d\.hh\:mm\:ss"))
            ]),
            new(language["Statistics.Tokens"],
            [
                Row("Metrics.InputTokens", s => Count(s.InputTokens)),
                Row("Metrics.OutputTokens", s => Count(s.OutputTokens)),
                Row("Metrics.CachedTokens", s => Count(s.CachedTokens)),
                Row("Statistics.CacheRatio", s => Measure(s.CacheHitPercentage, "%")),
                Row("Desktop.StatsUsage", s => Count(s.RequestsWithUsage)),
                Row("Metrics.ToolCalls", s => Count(s.ToolCalls))
            ]),
            new(language["Statistics.Performance"],
            [
                Row("Statistics.AverageDuration", s => Measure(s.AverageDurationSeconds, language["Statistics.Seconds"])),
                Row("Statistics.AverageTTFT", s => Measure(s.AverageTTFTSeconds, language["Statistics.Seconds"])),
                Row("Statistics.AverageSpeed", s => Measure(s.AverageTokensPerSecond, language["Statistics.SpeedUnit"])),
                Row("Statistics.SuccessRate", s => Measure(s.SuccessPercentage, "%"))
            ]),
            new(this["Sources"],
            [
                Row("Dashboard.Sessions", s => Count(s.TrackedSessions)),
                Row("SessionMethod.ConversationAnchor", s => Count(s.ConversationAnchorRequests)),
                Row("SessionMethod.InteractionFallback", s => Count(s.InteractionFallbackRequests)),
                Row("SessionMethod.Temporary", s => Count(s.TemporarySessionRequests)),
                new("OpenCode ID", s => Count(s.OpenCodeRequests))
            ])
        ];
        if (Totals != null) UpdateRows(Totals);
        Plot();
    }

    private void UpdateRows(ApplicationStatistics snapshot)
    {
        foreach (var group in Groups)
            foreach (var row in group.Rows)
                row.Update(snapshot);
    }

    internal async Task RefreshAsync()
    {
        if (_reading || _server.Metrics is not { } metrics) return;
        _reading = true;
        try
        {
            var known = _revision;
            var frame = await Task.Run(() => metrics.ReadStatistics(known));
            if (frame.Revision != metrics.HistoryRevision) return;
            Totals = frame.Totals;
            UpdateRows(frame.Totals);
            if (frame.Samples == null) return;
            _samples = frame.Samples;
            _revision = frame.Revision;
            Plot();
        }
        finally { _reading = false; }
    }

    partial void OnMetricChanged(int value) => Plot();

    private void Plot()
    {
        var data = _samples.Select(s => Metric switch
        {
            1 => s.TTFTSeconds,
            2 => s.InputTokens,
            3 => s.OutputTokens,
            _ => s.DurationSeconds
        }).ToArray();
        var measured = data.Any(v => v.HasValue);
        Hint = Totals == null ? _server.Language[_server.Metrics == null ? "Desktop.HistoryUnavailable" : "Desktop.HistoryLoading"]
            : data.Length == 0 ? this["Empty"] : !measured ? this["Missing"]
            : _server.Language.Format("Desktop.StatsRange", data.Length, Totals.TotalRequests);
        _bars.Name = this[Metric switch { 1 => "TTFT", 2 => "Input", 3 => "Output", _ => "Duration" }];
        // Keep gaps in their original slots. An observed zero has no bar either, so mark it explicitly.
        XAxes[0].Labels = data.Select((v, i) => v switch { null => "—", 0 => "0", _ => (i + 1).ToString() }).ToArray();
        XAxes[0].MinLimit = -0.5;
        XAxes[0].MaxLimit = Math.Max(1, data.Length) - 0.5;
        var step = Math.Max(Metric >= 2 ? 1 : 0.001, (data.Max() ?? 0) / 4);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(step)));
        YAxes[0].MinStep = Math.Ceiling(step / magnitude) * magnitude;
        YAxes[0].MaxLimit = YAxes[0].MinStep * 4;
        _bars.Values = data;
        HasMeasurements = measured;
    }
}
