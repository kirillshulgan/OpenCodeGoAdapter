namespace Adapter.Core.Tests;

public sealed class StatisticsFrameTests : CoreFixture
{
    [Fact]
    public void StatisticsAndChartShareARevisionEvenWhenCountsRepeat()
    {
        var empty = Metrics.ReadStatistics();
        Assert.Empty(empty.Samples!);
        var request = Metrics.BeginRequest(Session("first"));
        var active = Metrics.ReadStatistics(empty.Revision);
        Assert.Equal(1, active.Totals.ActiveRequests);
        Assert.Null(active.Samples);
        Assert.True(Metrics.CompleteRequest(request.Complete(200) with { InputTokens = 0 }));
        var first = Metrics.ReadStatistics(active.Revision);
        Assert.Equal(0, Assert.Single(first.Samples!).InputTokens);
        Metrics.ResetStatistics();
        Assert.True(Metrics.CompleteRequest(Metrics.BeginRequest(Session("next")).Complete(200) with { OutputTokens = 7 }));
        var next = Metrics.ReadStatistics(first.Revision);
        Assert.Equal(first.Totals.TotalRequests, next.Totals.TotalRequests);
        var sample = Assert.Single(next.Samples!);
        Assert.Null(sample.InputTokens);
        Assert.Equal(7, sample.OutputTokens);
        Metrics.ClearRequestHistory();
        var cleared = Metrics.ReadStatistics(next.Revision);
        Assert.Empty(cleared.Samples!);
        Assert.Equal(7, cleared.Totals.OutputTokens);
    }

    [Fact]
    public async Task ChartBoundsDoNotTruncateTotalsOrReverseRecentRequests()
    {
        await Settings.SaveAsync(Settings.Current with { MaxRequestHistory = 30 });
        for (var i = 1; i <= 45; i++)
            Assert.True(Metrics.CompleteRequest(Metrics.BeginRequest(Session("series")).Complete(200) with
                { DurationSeconds = i, TTFTSeconds = i == 45 ? 0 : null }));
        var frame = Metrics.ReadStatistics();
        Assert.Equal(45, frame.Totals.TotalRequests);
        Assert.Equal(23, frame.Totals.AverageDurationSeconds);
        Assert.Equal(0, frame.Totals.AverageTTFTSeconds);
        Assert.Equal(30, frame.Totals.RequestHistoryCount);
        Assert.Equal(Enumerable.Range(26, 20).Select(i => (double)i), frame.Samples!.Select(s => s.DurationSeconds));
        Assert.Equal(new double[] { 45, 44 }, Metrics.GetRecentRequests(2).Select(r => r.DurationSeconds));
    }
}
