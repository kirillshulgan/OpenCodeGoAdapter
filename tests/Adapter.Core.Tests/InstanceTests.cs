namespace Adapter.Core.Tests;

public sealed class InstanceTests : CoreFixture
{
    [Fact]
    public async Task IndependentOwnershipSurvivesConcurrentDisposalAndAsyncTransitions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = new ApplicationPaths(Path.Combine(Paths.DirectoryPath, "new", "nested"));
        using var first = new ApplicationInstance(() => path);
        Assert.Equal(0, first.ExitCode);
        Assert.Empty(Directory.GetFiles(path.DirectoryPath));
        using var separate = new ApplicationInstance(() => Paths);
        Assert.Equal(0, separate.ExitCode);

        await Task.WhenAll(Task.Run(first.Dispose), Task.Run(first.Dispose));
        using var next = new ApplicationInstance(() => path);
        Assert.Equal(0, next.ExitCode);
        using var stillBusy = new ApplicationInstance(() => Paths);
        Assert.Equal(ApplicationInstance.AlreadyRunning, stillBusy.ExitCode);
    }

    [Fact]
    public void RejectionReadsLegacyLanguageWithoutMigrationOrRecovery()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string original = """{"language":"en","LogMode":"Normal"}""";
        File.WriteAllText(Paths.SettingsPath, original);
        File.WriteAllText(Settings.SharedPath + ".rollback", "pending");
        using var owner = new ApplicationInstance(() => Paths);
        Assert.Equal(0, owner.ExitCode);
        using var other = new ApplicationInstance(() => Paths);
        Assert.Equal(ApplicationInstance.AlreadyRunning, other.ExitCode);
        Assert.Equal(Language.Get("Instance.Busy", "en"), other.Error);
        Assert.Equal(original, File.ReadAllText(Paths.SettingsPath));
        Assert.Equal("pending", File.ReadAllText(Settings.SharedPath + ".rollback"));
        Assert.False(File.Exists(Settings.SharedPath));
        Assert.False(File.Exists(Settings.BackupPath));
    }

    [Fact]
    public void UnavailableDirectoryDoesNotDiscloseExceptionDetails()
    {
        using var failed = new ApplicationInstance(() => throw new UnauthorizedAccessException("private-test-value"));
        Assert.Equal(ApplicationInstance.Unavailable, failed.ExitCode);
        Assert.Equal(Language.Get("Instance.Unavailable", "ru"), failed.Error);
        File.WriteAllText(Paths.SettingsPath, "file");
        using var file = new ApplicationInstance(() => new ApplicationPaths(Paths.SettingsPath));
        Assert.Equal(ApplicationInstance.Unavailable, file.ExitCode);
        Assert.Equal("file", File.ReadAllText(Paths.SettingsPath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"Metrics":null}""")]
    [InlineData("""{"Language":"invalid"}""")]
    public async Task InvalidConfigurationIsPreservedForRepair(string contents)
    {
        await File.WriteAllTextAsync(Paths.SettingsPath, contents);
        Assert.False(await Settings.LoadAsync());
        Assert.Equal(contents, await File.ReadAllTextAsync(Paths.SettingsPath));
        Assert.False(File.Exists(Settings.SharedPath));
    }
}
