namespace Adapter.Core.Tests;

public sealed class CollectorTests : CoreFixture
{
    [Fact]
    public async Task ParallelRequestsAreCountedExactlyOnce()
    {
        var collector = Metrics;
        var active = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(i => Task.Run(() => collector.BeginRequest(Session($"s{i % 4}")))));
        Assert.Equal(64, collector.ActiveRequestCount);
        await Task.WhenAll(active.Select(request => Task.Run(() =>
        {
            var snapshot = request.Complete(200) with { InputTokens = 2 };
            Assert.True(collector.CompleteRequest(snapshot));
            Assert.False(collector.CompleteRequest(snapshot));
            Assert.Throws<InvalidOperationException>(() => request.Complete(200));
        })));
        var stats = collector.GetStatistics();
        Assert.Equal(64, stats.PeakActiveRequests);
        Assert.Equal(0, stats.ActiveRequests);
        Assert.Equal(64, stats.SuccessfulRequests);
        Assert.Equal(128, stats.InputTokens);
        Assert.Equal(4, stats.TrackedSessions);
        Assert.All(collector.GetSessions(), s => Assert.Equal(16, s.TotalRequests));
    }

    [Fact]
    public async Task EvictionUsesLastActivityAndResetKeepsInflightRequests()
    {
        await Settings.SaveAsync(Settings.Current with { MaxSessionHistory = 10, MaxRequestHistory = 10 });
        void Add(int i) => Assert.True(Metrics.CompleteRequest(Metrics.BeginRequest(Session($"s{i}")).Complete(200)));
        for (var i = 0; i < 10; i++) Add(i);
        Add(0);
        Add(10);
        Assert.Null(Metrics.GetSession("s1"));
        Assert.Equal(2, Metrics.GetSession("s0")!.TotalRequests);
        Assert.Equal(10, Metrics.HistoryCount);
        Assert.Equal("s10", Metrics.GetRecentRequests()[0].SessionId);
        Assert.Equal("s2", Metrics.GetRecentRequests()[^1].SessionId);
        Assert.Equal(12, Metrics.GetStatistics().TotalRequests);
        var pending = Metrics.BeginRequest(Session("pending"));
        Metrics.ResetStatistics();
        Assert.Empty(Metrics.GetSessions());
        Assert.Empty(Metrics.GetRecentRequests());
        Assert.Equal(0, Metrics.GetStatistics().TotalRequests);
        Assert.Equal(1, Metrics.ActiveRequestCount);
        Assert.True(Metrics.CompleteRequest(pending.Complete(200)));
        Assert.Equal(1, Metrics.GetStatistics().TotalRequests);
    }
}
