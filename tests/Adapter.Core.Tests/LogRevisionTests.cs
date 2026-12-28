namespace Adapter.Core.Tests;

public sealed class LogRevisionTests : CoreFixture
{
    [Fact]
    public void SameCountAndSameLastEntryDoNotHideLogUpdates()
    {
        Buffer.Resize(2);
        Logger.Error("Settings.SaveFailed");
        Logger.Information("Logging.TestMessage");
        var full = Buffer.Revision;
        Logger.Warning("Request.Cancelled");
        Assert.True(Buffer.Revision > full);
        Assert.Null(Buffer.LastError);
        var rolled = Buffer.Revision;
        var last = Buffer.GetLast(1).Single();
        Buffer.Resize(1);
        Assert.True(Buffer.Revision > rolled);
        Assert.Same(last, Assert.Single(Buffer.GetSnapshot()));
        var trimmed = Buffer.Revision;
        Logger.Clear();
        Assert.True(Buffer.Revision > trimmed);
        Assert.Empty(Buffer.GetSnapshot());
    }
}
