namespace Adapter.Tests;

public sealed class ProfileModelsTests : TestApp
{
    private async Task<AdapterProfile> ListenAsync(RequestDelegate reply)
    {
        App.MapGet("/custom/v1/models", reply);
        await App.StartAsync();
        return AdapterProfiles.Create([new ProfileSettings
        {
            Url = App.Urls.Single() + "/custom/v1/",
            UpstreamBaseUrl = "https://mock.invalid/v1/",
            LocalKeyEnv = "LOCAL", KeyEnvs = ["UPSTREAM"]
        }], name => "dummy-" + name).Single();
    }

    [Fact]
    public async Task OnlyDistinctSafeIdsReachTheResult()
    {
        var profile = await ListenAsync(ctx => ctx.Response.WriteAsJsonAsync(new
        {
            data = new[] { "a/b:1", "a/b:1", "", "bad\nline", "dummy-LOCAL", "prefix-dummy-UPSTREAM",
                new string('x', 257), new string('a', 64), "second" }.Select(id => new { id, description = "private" })
        }));
        var result = await ProfileModels.LoadAsync(profile, default);
        Assert.True(result.Result.Succeeded);
        Assert.Equal(new[] { "a/b:1", "second" }, result.Ids);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task TheViewIsBounded()
    {
        var profile = await ListenAsync(ctx => ctx.Response.WriteAsJsonAsync(new
        {
            data = Enumerable.Range(1, 101).Select(i => new { id = $"example-{i}" })
        }));
        var result = await ProfileModels.LoadAsync(profile, default);
        Assert.Equal(100, result.Ids.Count);
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("not-json", false)]
    [InlineData("""{"data":[{"id":null}]}""", false)]
    [InlineData("""{"data":[]}""", true)]
    public async Task InvalidIsNotEmpty(string body, bool valid)
    {
        var profile = await ListenAsync(ctx => ctx.Response.WriteAsync(body));
        var result = await ProfileModels.LoadAsync(profile, default);
        Assert.Equal(valid ? OperationStatus.Http : OperationStatus.InvalidResponse, result.Result.Status);
        Assert.Empty(result.Ids);
    }

    [Fact]
    public async Task RejectsOversizedChunkedData()
    {
        var profile = await ListenAsync(async ctx =>
        {
            await ctx.Response.StartAsync();
            await ctx.Response.WriteAsync(new string(' ', 1024 * 1024) + """{"data":[]}""");
        });
        var result = await ProfileModels.LoadAsync(profile, default);
        Assert.Equal(OperationStatus.InvalidResponse, result.Result.Status);
    }

    [Fact]
    public async Task DoesNotFollowRedirectsOrExposeErrorDetails()
    {
        var calls = 0;
        var profile = await ListenAsync(ctx =>
        {
            Interlocked.Increment(ref calls);
            ctx.Response.Redirect("/custom/v1/models");
            return ctx.Response.WriteAsync("private");
        });
        var result = await ProfileModels.LoadAsync(profile, default);
        Assert.Equal(302, result.Result.HttpStatus);
        Assert.Empty(result.Ids);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DeadlineCoversTheResponseBody()
    {
        var profile = await ListenAsync(async ctx =>
        {
            await ctx.Response.WriteAsync("{");
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        });
        var result = await ProfileModels.LoadAsync(profile, default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(OperationStatus.Timeout, result.Result.Status);
        Assert.Empty(result.Ids);
    }
}
