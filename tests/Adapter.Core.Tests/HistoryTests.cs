namespace Adapter.Core.Tests;

public sealed class HistoryTests : CoreFixture
{
    private RequestMetricsSnapshot Add(string session, string? profile, string? model, int status = 200)
    {
        var request = Metrics.BeginRequest(Session(session) with { Profile = profile, Model = model });
        var result = request.Complete(status);
        Assert.True(Metrics.CompleteRequest(result));
        return result;
    }

    [Fact]
    public async Task FiltersRunBeforeLimitAndUseLastSessionOutcome()
    {
        await Settings.SaveAsync(Settings.Current with { MaxRequestHistory = 200, MaxSessionHistory = 200 });
        var first = Add("target", "Alpha", "demo-a", 429);
        Add("target", "Alpha", "demo-b");
        for (var i = 0; i < 105; i++) Add($"other-{i}", "Beta", "demo-a", 403);
        foreach (var requests in new[] { true, false })
        {
            var page = Metrics.ReadHistory(requests, new());
            Assert.True(page.HasMore);
            Assert.Equal(100, page.Sessions.Count + page.Requests.Count);
            Assert.Equal(Metrics.HistoryRevision, page.Revision);
        }
        var filter = new HistoryFilter("ALP", "MO-A", RequestOutcome.HttpError);
        Assert.Empty(Metrics.ReadHistory(false, filter).Sessions);
        var found = Assert.Single(Metrics.ReadHistory(true, filter).Requests);
        Assert.Equal(first.RequestId, found.RequestId);
        var session = Assert.Single(Metrics.ReadHistory(false, new("alpha", "B", RequestOutcome.Success)).Sessions);
        Assert.Equal(2, session.TotalRequests);
        var scoped = Metrics.ReadHistory(true, new(), session.SessionId, session.RecordId);
        Assert.False(scoped.HasMore);
        Assert.Equal(new[] { 200, 429 }, scoped.Requests.Select(r => r.StatusCode!.Value));
    }

    [Fact]
    public async Task EvictionAndRecreationInvalidatePreviousSelection()
    {
        await Settings.SaveAsync(Settings.Current with { MaxRequestHistory = 10, MaxSessionHistory = 10 });
        var original = Add("s", null, null);
        for (var i = 0; i < 10; i++) Add($"new-{i}", null, null);
        Assert.True(Metrics.ReadHistory(true, new(), "s", original.RequestId).SessionExpired);
        Add("s", null, null);
        Assert.True(Metrics.ReadHistory(true, new(), "s", original.RequestId).SessionExpired);
        Assert.NotEqual(original.RequestId, Metrics.GetSession("s")!.RecordId);
        Assert.DoesNotContain(Metrics.ReadHistory(true, new()).Requests, r => r.RequestId == original.RequestId);
    }

    [Fact]
    public void RecreatedSessionDoesNotIncludeEarlierRetainedRequests()
    {
        Add("same", "Example", "previous");
        Metrics.ClearSessions();
        var current = Add("same", "Example", "current");
        var page = Metrics.ReadHistory(true, new(), "same", current.RequestId);
        Assert.Equal("current", Assert.Single(page.Requests).Model);
        Assert.Empty(Metrics.ReadHistory(true, new(Model: "previous"), "same", current.RequestId).Requests);
        Assert.Equal(2, Metrics.ReadHistory(true, new()).Requests.Count);
    }

    [Fact]
    public void IndependentClearsAndResetProduceNewRevisions()
    {
        Add("s", null, null);
        var start = Metrics.ReadHistory(false, new());
        Metrics.ClearRequestHistory();
        var cleared = Metrics.ReadHistory(true, new(), "s");
        Assert.True(cleared.Revision > start.Revision);
        Assert.Empty(cleared.Requests);
        Assert.False(cleared.SessionExpired);
        Metrics.ClearSessions();
        var expired = Metrics.ReadHistory(true, new(), "s");
        Assert.True(expired.SessionExpired);
        Assert.True(expired.Revision > cleared.Revision);
        Assert.Equal(start.ResetNumber, expired.ResetNumber);
        Metrics.ResetStatistics();
        Add("s", null, null);
        var reset = Metrics.ReadHistory(false, new());
        Assert.Equal(start.Sessions.Count, reset.Sessions.Count);
        Assert.NotEqual(start.ResetNumber, reset.ResetNumber);
    }
}
