namespace Adapter.Tests;

public sealed class SseTests : TestApp
{
    private static RequestMetrics Begin()
    {
        var request = new RequestMetrics(Session("stream"), new() { ToolCalls = true, CachedTokens = true });
        request.MarkResponseHeadersReceived(true);
        return request;
    }

    [Theory]
    [InlineData("\n", 1)]
    [InlineData("\r\n", 1)]
    [InlineData("\n", 4096)]
    [InlineData("\r\n", 4096)]
    public void FramesSurviveUtf8SplitsMalformedEventsAndTrailingData(string newline, int chunkSize)
    {
        var request = Begin();
        var observer = new SseMetricsObserver(request, 4096, Get<AdapterLogger>());
        var input = string.Join(newline, new[]
        {
            ":comment", "", "data: {broken", "",
            """data: {"choices":[""",
            """data: {"delta":{"content":"Привет 🌍"}}]}""", "",
            """data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":9,"cached_tokens":2}}""", "",
            "data: [DONE]", "",
            """data: {"usage":{"completion_tokens":999}}""", "", ""
        });
        foreach (var chunk in Encoding.UTF8.GetBytes(input).Chunk(chunkSize))
            observer.Append(chunk, 0.75);
        observer.Complete(3);
        Assert.True(observer.DoneReceived);
        Assert.Equal(1, observer.InvalidEventCount);
        Assert.Equal(2, observer.ObservedEventCount);
        var result = request.Complete(200);
        Assert.Equal(0.75, result.TTFTSeconds);
        Assert.Equal(12, result.InputTokens);
        Assert.Equal(9, result.OutputTokens);
        Assert.Equal(2, result.CachedTokens);
        Assert.Equal(0, result.ToolCalls);
    }

    [Fact]
    public void ToolOnlyFragmentsDoNotStartTextClock()
    {
        var request = Begin();
        var observer = new SseMetricsObserver(request, 4096, Get<AdapterLogger>());
        foreach (var json in new[]
        {
            """{"choices":[{"delta":{"role":"assistant","content":""}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"id":"a","index":0}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"part"}},{"index":1,"id":"b"}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"id":"b"}]}}]}"""
        })
            observer.Append(Encoding.UTF8.GetBytes($"data: {json}\n\n"), 1);
        observer.Append("data: {\"usage\":{\"completion_tokens\":22}}"u8, 2);
        observer.Complete(3);
        var result = request.Complete(200);
        Assert.Equal(2, result.ToolCalls);
        Assert.Equal(22, result.OutputTokens);
        Assert.Null(result.TTFTSeconds);
        Assert.Null(result.TokensPerSecond);
    }
}
