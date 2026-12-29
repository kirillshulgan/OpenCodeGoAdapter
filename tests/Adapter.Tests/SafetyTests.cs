namespace Adapter.Tests;

public sealed class SafetyTests : TestApp
{
    [Theory]
    [InlineData("http://127.0.0.1:5150", true)]
    [InlineData("http://localhost:5150", true)]
    [InlineData("http://[::1]:5150", true)]
    [InlineData("http://0.0.0.0:5150", false)]
    [InlineData("http://[::]:5150", false)]
    [InlineData("http://+:5150", false)]
    [InlineData("http://192.168.1.1:5150", false)]
    [InlineData("http://user@localhost:5150", false)]
    [InlineData("http://localhost:5150/path", false)]
    public void OnlyLocalListenersAreAccepted(string url, bool accepted) =>
        Assert.Equal(accepted, OpenCodeAdapterOptions.IsValidListenUrl(url));

    [Fact]
    public void SecretsAreFilteredBeforeTheBuffer()
    {
        var log = Get<AdapterLogger>();
        log.Error("Logging.SystemEvent", "Authorization: Basic private-marker", "Bearer other-marker",
            new IOException("test-provider-key"));
        log.Request(new RequestLogData { StatusCode = 500, Model = "m-test-local-key", ErrorType = "test-provider-key" });
        var entries = Get<LogBuffer>().GetSnapshot();
        Assert.Equal(2, entries.Count);
        var json = JsonSerializer.Serialize(entries);
        foreach (var secret in new[] { "Authorization", "private-marker", "other-marker", "test-local-key", "test-provider-key" })
            Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public void DeviceTokenPatternIsFilteredBeforeTruncationWithoutLoadingHostSettings()
    {
        var logger = Get<AdapterLogger>();
        var token = string.Concat(Enumerable.Repeat("aB09", 16));
        var id = Guid.NewGuid().ToString("D");
        logger.Request(new RequestLogData { StatusCode = 500, Model = "prefix-" + token + "-end", InteractionId = id });
        logger.Error("Logging.SystemEvent", new string('z', 240) + token, "x-ADAPTER-provider-KEY: sample",
            token[..63], "alpha-" + token[..32] + "-" + token[32..]);
        var entries = Get<LogBuffer>().GetSnapshot();
        Assert.Equal(2, entries.Count);
        Assert.Equal("[redacted]", entries[0].Request!.Model);
        Assert.Equal(id, entries[0].Request!.InteractionId);
        Assert.Equal("[redacted]", entries[1].Arguments[0]);
        Assert.Equal("[redacted]", entries[1].Arguments[1]);
        Assert.Equal(token[..63], entries[1].Arguments[2]);
        Assert.Equal("alpha-" + token[..32] + "-" + token[32..], entries[1].Arguments[3]);
    }

    [Fact]
    public void DeliveryBurstsDoNotSkewSessionOrGlobalAverages()
    {
        var collector = Metrics;
        foreach (var seconds in new[] { 0d, 0.001135, 0.01553, 0.02753, 0.5 })
        {
            var r = collector.BeginRequest(Session("a"));
            r.MarkResponseHeadersReceived(true);
            r.MarkTextDelta(2.58);
            r.MarkTextDelta(2.58 + seconds);
            r.ApplyUsage(new TokenUsage(100, 96, 0));
            var snapshot = r.Complete(200);
            Assert.Equal(2.58, snapshot.TTFTSeconds);
            Assert.Equal(seconds < 0.1 ? null : (double?)190, snapshot.TokensPerSecond);
            Assert.True(collector.CompleteRequest(snapshot));
        }
        Assert.Equal(1, collector.GetStatistics().RequestsWithSpeed);
        Assert.Equal(190, collector.GetStatistics().AverageTokensPerSecond);
        Assert.Equal(190, collector.GetSession("a")!.AverageTokensPerSecond);
    }

    [Fact]
    public void ExcessiveToolIdsStopCountingButKeepOtherMetrics()
    {
        var request = new RequestMetrics(Session("a"), new() { ToolCalls = true });
        var observer = new SseMetricsObserver(request, 4096, Get<AdapterLogger>());
        for (int i = 0; i < 5000; i++)
        {
            var payload = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":" + i + "}]}}]}\n\n";
            observer.Append(Encoding.UTF8.GetBytes(payload), 1);
        }
        observer.Append("data: {\"usage\":{\"completion_tokens\":123}}\n\n"u8, 2);
        observer.Complete(2);
        var result = request.Complete(200);
        Assert.Null(result.ToolCalls);
        Assert.Equal(123, result.OutputTokens);
    }
}
