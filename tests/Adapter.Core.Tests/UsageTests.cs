namespace Adapter.Core.Tests;

public sealed class UsageTests
{
    [Theory]
    [InlineData("""{"prompt_tokens":12,"completion_tokens":9,"prompt_tokens_details":{"cached_tokens":4}}""", 12L, 9L, 4L)]
    [InlineData("""{"input_tokens":10,"output_tokens":0,"input_tokens_details":{"cached_tokens":0}}""", 10L, 0L, 0L)]
    [InlineData("""{"input_tokens":3,"cached_tokens":4}""", 3L, null, null)]
    [InlineData("""{"cached_tokens":2,"output_tokens":-1}""", null, null, 2L)]
    [InlineData("""{"input_tokens":"2","output_tokens":1.5,"cached_tokens":-2}""", null, null, null)]
    public void ReadsOnlyValidCounters(string usage, long? input, long? output, long? cached)
    {
        var expected = new TokenUsage(input, output, cached);
        var bytes = Encoding.UTF8.GetBytes("{\"usage\":" + usage + "}");
        Assert.Equal(expected.HasData, UsageParser.TryParse(bytes, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"usage":null}""")]
    [InlineData("""{"usage":[]}""")]
    [InlineData("{")]
    [InlineData("[]")]
    public void MissingUsageDoesNotInventZeros(string json)
    {
        Assert.False(UsageParser.TryParse(Encoding.UTF8.GetBytes(json), out var usage));
        Assert.Equal(default, usage);
    }
}
