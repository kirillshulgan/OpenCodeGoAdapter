namespace Adapter.Tests;

public sealed class SessionTests : TestApp
{
    private async Task<SessionResolutionResult> Resolve(string json, string? interaction = null)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(bytes);
        if (interaction != null)
            context.Request.Headers["x-interaction-id"] = interaction;
        var result = await Get<SessionResolver>().ResolveAsync(context);
        Assert.Equal(0, context.Request.Body.Position);
        using var copy = new MemoryStream();
        await context.Request.Body.CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());
        return result;
    }

    [Theory]
    [InlineData("Hello", "73f8afc8-a537-76aa-a985-8392aa543beb")]
    [InlineData("Привет", "82a1ae17-463b-dd97-54f4-830cd545d0ae")]
    public async Task FirstUserTextDefinesStableAnchor(string text, string expected)
    {
        var plain = await Resolve(JsonSerializer.Serialize(new
        {
            messages = new[] { new { role = "user", content = text } }
        }), "first");
        var mixed = await Resolve(JsonSerializer.Serialize(new
        {
            messages = new object[]
            {
                new { role = "system", content = "ignore" },
                new { role = "user", content = " " },
                new { role = "user", content = new object[]
                {
                    new { type = "image_url", image_url = "sample" },
                    new { type = "text", text }
                }},
                new { role = "user", content = "later" }
            }
        }), "second");
        Assert.Equal(SessionResolutionMethodEnum.ConversationAnchor, mixed.ResolutionMethod);
        Assert.Equal(expected, plain.SessionId);
        Assert.Equal(expected, mixed.SessionId);
    }

    [Fact]
    public async Task MissingTextFallsBackToInteractionOrUniqueId()
    {
        var fallback = await Resolve("""{"messages":[]}""", "sample");
        Assert.Equal(SessionResolutionMethodEnum.InteractionFallback, fallback.ResolutionMethod);
        Assert.Equal("cc6a9dcc-14d2-e0d4-9688-c7f0e628feae", fallback.SessionId);
        var first = await Resolve("{invalid");
        var second = await Resolve("{}");
        Assert.Equal(SessionResolutionMethodEnum.Temporary, first.ResolutionMethod);
        Assert.False(first.IsPayloadParsed);
        Assert.True(Guid.TryParse(first.SessionId, out _));
        Assert.NotEqual(first.SessionId, second.SessionId);
    }

    [Fact]
    public async Task SecretsAndControlCharactersStayOutOfLogLines()
    {
        var result = await Resolve("""{"model":"test-provider-key","messages":[{"role":"user","content":"private-message"}]}""",
            "test-local-key");
        Assert.Null(result.Model);
        Assert.Null(result.InteractionId);
        var data = Metrics.BeginRequest(result).Complete(200).ToLogData();
        var entry = new AdapterLogEntry { Request = data with { Model = "m\r\n\u001b[31mred\u001b[0m\u202e" } };
        var line = Get<RequestLogFormatter>().FormatLine(entry, Settings.Current);
        Assert.DoesNotContain(line, char.IsControl);
        Assert.DoesNotContain('\u202e', line);
        Assert.DoesNotContain("private-message", line);
        Assert.DoesNotContain("test-provider-key", line);
        Assert.DoesNotContain("test-local-key", line);
    }
}
