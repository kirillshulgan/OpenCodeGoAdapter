using Microsoft.Extensions.Primitives;

namespace Adapter.Tests;

public class HostProtocolTests
{
    private const string Models = "https://provider.invalid/api/v1/models";

    [Theory]
    [InlineData(HostOperation.Models, "https://provider.invalid/api/v1/", Models)]
    [InlineData(HostOperation.Chat, "https://provider.invalid:8443/Case/zen/go/v1/",
        "https://provider.invalid:8443/Case/zen/go/v1/chat/completions")]
    [InlineData(HostOperation.Chat, "https://provider.invalid/", "https://provider.invalid/chat/completions")]
    [InlineData(HostOperation.GoUsage, "https://opencode.ai/zen/go/v1/",
        "https://opencode.ai/inference/go/v1/usage")]
    public void HostCheckUsesTheSameAbsoluteTargetAsDirect(HostOperation operation, string prefix, string expected)
    {
        var target = UpstreamTarget.Build(operation, new Uri(prefix));
        Assert.Equal(expected, target.AbsoluteUri);
        using var check = HostProtocol.CreateCheckRequest(operation, target);
        Assert.Equal(expected, Assert.Single(check.Headers.GetValues(HostProtocol.TargetHeader)));
        Assert.Equal(HostProtocol.Route(operation).CheckPath, check.RequestUri!.OriginalString);
    }

    [Theory]
    [InlineData("https://provider.invalid/prefix")]
    [InlineData("https://provider.invalid/prefix/?q=1")]
    [InlineData("https://provider.invalid/prefix/#fragment")]
    [InlineData("https://user@provider.invalid/prefix/")]
    [InlineData("http://provider.invalid/")]
    [InlineData("/v1/")]
    public void InvalidBaseCannotChangeDestination(string value)
    {
        var prefix = new Uri(value, UriKind.RelativeOrAbsolute);
        Assert.Throws<InvalidOperationException>(() => UpstreamTarget.Build(HostOperation.Models, prefix));
        Assert.Throws<InvalidOperationException>(() => UpstreamTarget.Build(HostOperation.Chat, prefix));
    }

    [Fact]
    public void OnlyGoUsageHasAFixedTargetWithoutABase()
    {
        Assert.Equal(HostProtocol.GoUsageUrl, UpstreamTarget.Build(HostOperation.GoUsage).AbsoluteUri);
        Assert.Throws<InvalidOperationException>(() => UpstreamTarget.Build(HostOperation.Models));
        Assert.Throws<ArgumentOutOfRangeException>(() => UpstreamTarget.Build((HostOperation)99));
        var local = UpstreamTarget.Build(HostOperation.Chat, new Uri("http://127.0.0.1:5151/test/"));
        Assert.Equal("http://127.0.0.1:5151/test/chat/completions", local.AbsoluteUri);
        Assert.Throws<ArgumentException>(() => HostProtocol.CreateCheckRequest(HostOperation.Chat, local));
    }

    [Theory]
    [InlineData(HostOperation.Models, "GET", "models", "models", Models)]
    [InlineData(HostOperation.Chat, "POST", "chat/completions", "chat", "https://provider.invalid/v1/chat/completions")]
    [InlineData(HostOperation.GoUsage, "GET", "usage", "usage", "https://opencode.ai/inference/go/v1/usage")]
    public void OperationsHaveFixedPathsAndVerbs(HostOperation op, string verb, string path, string check, string url)
    {
        var route = HostProtocol.Route(op);
        Assert.Equal(verb, route.Method.Method);
        Assert.Equal("/host/v1/" + path, route.Path);
        Assert.Equal("/host/v1/check/" + check, route.CheckPath);
        Assert.True(HostProtocol.MatchesTarget(op, route.Method, url, new(url)));
        Assert.False(HostProtocol.MatchesTarget(op, HttpMethod.Delete, url, new(url)));
        using var probe = HostProtocol.CreateCheckRequest(op, new(url));
        Assert.Equal(HttpMethod.Post, probe.Method);
        Assert.Equal(route.CheckPath, probe.RequestUri!.OriginalString);
        Assert.False(probe.RequestUri.IsAbsoluteUri);
        Assert.Null(probe.Content);
        Assert.Single(probe.Headers);
        Assert.Equal(url, Assert.Single(probe.Headers.GetValues(HostProtocol.TargetHeader)));
    }

    [Fact]
    public void TargetIsOneExactPermissionForTheSelectedOperation()
    {
        static bool Match(StringValues values) =>
            HostProtocol.MatchesTarget(HostOperation.Models, HttpMethod.Get, values, new(Models));

        Assert.True(Match("https://PROVIDER.invalid:443/api/v1/models"));
        Assert.False(Match(StringValues.Empty));
        Assert.False(Match(new StringValues([Models, Models])));
        Assert.False(Match("https://provider.invalid/API/v1/models"));
        Assert.False(Match("https://other.invalid/api/v1/models"));
        Assert.False(Match("https://provider.invalid:8443/api/v1/models"));
        Assert.False(Match(Models + "?format=json"));
        Assert.False(Match(Models + "#fragment"));
        Assert.False(Match("http://provider.invalid/api/v1/models"));
        Assert.False(Match("https://provider.invalid/api/./v1/models"));
        Assert.False(HostProtocol.MatchesTarget(HostOperation.GoUsage, HttpMethod.Get, Models, new(Models)));
        Assert.False(HostProtocol.MatchesTarget(HostOperation.Chat, HttpMethod.Post, Models, new(Models)));
        Assert.Throws<ArgumentException>(() => HostProtocol.CreateCheckRequest(HostOperation.Chat, new(Models)));
        Assert.Throws<ArgumentException>(() => HostProtocol.CreateCheckRequest(HostOperation.Models,
            new("https://provider.invalid/api/../v1/models")));
    }

    [Fact]
    public void OnlyForwardingAcceptsOneProviderKey()
    {
        var none = StringValues.Empty;
        Assert.Equal(HttpMethod.Get, HostProtocol.StatusMethod);
        Assert.Equal(HttpMethod.Post, HostProtocol.CheckMethod);
        Assert.True(HostProtocol.HasRequiredFields(HostRequestKind.Status, none, none));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Status, Models, none));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Status, none, "probe"));
        Assert.True(HostProtocol.HasRequiredFields(HostRequestKind.Check, Models, none));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Check, none, none));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Check, Models, "probe"));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Check, Models, ""));
        Assert.True(HostProtocol.HasRequiredFields(HostRequestKind.Forward, Models, "probe"));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Forward, none, "probe"));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Forward, Models, none));
        Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Forward, Models,
            new StringValues(["first", "second"])));
        foreach (var invalid in new[] { "", "a,b", "a b", "a\rb", "a\nb", new string('x', 4097) })
            Assert.False(HostProtocol.HasRequiredFields(HostRequestKind.Forward, Models, invalid));
    }

    [Fact]
    public void HopSpecificFieldsNeverBelongToCopiedHeaders()
    {
        Assert.Equal(1, HostProtocol.Version);
        Assert.Equal("/host/v1/status", HostProtocol.StatusPath);
        Assert.Equal("X-Adapter-Target-Url", HostProtocol.TargetHeader);
        Assert.Equal("X-Adapter-Provider-Key", HostProtocol.KeyHeader);
        Assert.Equal("X-Adapter-Response-Source", HostProtocol.SourceHeader);
        foreach (var name in new[] { HostProtocol.TargetHeader, HostProtocol.KeyHeader,
                     HostProtocol.SourceHeader, "x-ADAPTER-future" })
        {
            Assert.True(HostProtocol.IsReserved(name));
            Assert.False(HostProtocol.CanCopyRequestHeader(name));
            Assert.False(HostProtocol.CanCopyResponseHeader(name));
        }
        foreach (var name in new[] { "Authorization", "Host", "Cookie", "Set-Cookie", "Proxy-Authorization",
                     "Connection", "Transfer-Encoding", "X-Forwarded-For" })
        {
            Assert.False(HostProtocol.CanCopyRequestHeader(name));
            Assert.False(HostProtocol.CanCopyResponseHeader(name));
        }
        Assert.True(HostProtocol.CanCopyRequestHeader("Accept"));
        Assert.True(HostProtocol.CanCopyRequestHeader("X-OpenCode-Session"));
        Assert.True(HostProtocol.CanCopyResponseHeader("Retry-After"));
        Assert.True(HostProtocol.CanCopyResponseHeader("X-RateLimit-Remaining-Tokens"));
    }

    [Fact]
    public void OnlyAnUnambiguousProviderResponseCanBeAttributedToAKey()
    {
        Assert.Equal(ResponseSource.Provider, HostProtocol.ReadSource("provider"));
        Assert.Equal(ResponseSource.Host, HostProtocol.ReadSource("host"));
        Assert.Equal(ResponseSource.Unknown, HostProtocol.ReadSource(StringValues.Empty));
        Assert.Equal(ResponseSource.Unknown, HostProtocol.ReadSource("other"));
        Assert.Equal(ResponseSource.Unknown, HostProtocol.ReadSource(new StringValues(["host", "provider"])));
    }
}
