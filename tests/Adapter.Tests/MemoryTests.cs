using Xunit.Abstractions;

namespace Adapter.Tests;

[CollectionDefinition("Memory", DisableParallelization = true)]
public sealed class MemoryCollection { }

[Collection("Memory")]
public sealed class MemoryTests(ITestOutputHelper output) : TestApp
{
    [Fact]
    [Trait("Category", "Stress")]
    public async Task RepeatedLargeBodiesAndLongStreamsKeepBoundedHistory()
    {
        await Settings.SaveAsync(Settings.Current with { MaxRequestHistory = 10, MaxSessionHistory = 10 });
        var resolver = Get<SessionResolver>();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            messages = new[] { new { role = "user", content = "fixed" }, new { role = "assistant", content = new string('x', 2 * 1024 * 1024) } }
        });
        var chunk = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"" + new string('x', 8192) + "\"}}]}\n\n");
        var collector = Metrics;
        var logger = Get<AdapterLogger>();
        async Task Batch()
        {
            for (var i = 0; i < 16; i++)
            {
                var ctx = new DefaultHttpContext();
                ctx.Request.Body = new MemoryStream(payload);
                var session = await resolver.ResolveAsync(ctx);
                Assert.Equal(0, ctx.Request.Body.Position);
                var request = collector.BeginRequest(session);
                var observer = new SseMetricsObserver(request, 16384, logger);
                for (var j = 0; j < 256; j++)
                    observer.Append(chunk, j / 100d);
                observer.Complete(3);
                Assert.Equal(256, observer.ObservedEventCount);
                Assert.True(collector.CompleteRequest(request.Complete(200)));
            }
            for (var i = 0; i < 10000; i++)
                Assert.True(collector.CompleteRequest(collector.BeginRequest(Session($"s{i}")).Complete(200)));
        }

        await Batch();
        long baseline = GC.GetTotalMemory(true);
        for (var pass = 1; pass <= 3; pass++)
        {
            await Batch();
            long retained = GC.GetTotalMemory(true);
            output.WriteLine($"Batch {pass}: baseline={baseline}, retained={retained}, delta={retained - baseline} bytes");
            Assert.True(retained - baseline < 16 * 1024 * 1024, "Unexpected managed heap growth");
            Assert.Equal(10, collector.HistoryCount);
            Assert.Equal(10, collector.GetSessions().Count);
            Assert.Equal(0, collector.ActiveRequestCount);
        }
    }
}
