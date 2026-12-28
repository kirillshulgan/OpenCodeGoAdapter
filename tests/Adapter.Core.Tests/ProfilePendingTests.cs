namespace Adapter.Core.Tests;

public sealed class ProfilePendingTests
{
    private static ProfileSettings Profile(string id, string path = "/a/v1") => new()
    {
        Id = id, Url = "http://127.0.0.1:5150" + path, UpstreamBaseUrl = "https://provider.example/v1/",
        LocalKeyEnv = "LOCAL_" + id, KeyEnvs = ["KEY_" + id]
    };

    [Fact]
    public void RestartIsPendingOnlyForFieldsReadAtStart()
    {
        var saved = Profile("one");
        var running = AdapterProfiles.Create([saved], name => name);
        Assert.False(ProfileManager.RestartPending([saved], running));

        // Pool changes are applied to the running profile and never need a restart.
        var pool = saved with
        {
            KeyEnvs = ["KEY_one", "KEY_extra"], DisabledKeys = ["KEY_one"], Selection = KeyMode.Priority,
            SelectedKey = "KEY_extra", Aliases = new() { ["KEY_extra"] = "spare" }
        };
        Assert.False(ProfileManager.RestartPending([pool], running));

        foreach (var changed in new[]
        {
            saved with { Url = "http://127.0.0.1:5150/b/v1" }, saved with { UpstreamBaseUrl = "https://other.example/v1/" },
            saved with { Name = "Renamed" }, saved with { Enabled = false }, saved with { Compatibility = ClientMode.Off },
            saved with { Quota = QuotaSource.Go }, saved with { RequestTimeoutMinutes = 5 },
            saved with { CooldownSeconds = 5 }, saved with { LocalKeyEnv = "LOCAL_other" }
        })
            Assert.True(ProfileManager.RestartPending(changed, running));
    }

    [Fact]
    public void AddedAndRemovedProfilesNeedRestart()
    {
        var saved = Profile("one");
        var running = AdapterProfiles.Create([saved], name => name);
        Assert.True(ProfileManager.RestartPending(Profile("two", "/b/v1"), running));
        Assert.True(ProfileManager.RestartPending([saved, Profile("two", "/b/v1")], running));
        Assert.True(ProfileManager.RestartPending([], running));
        Assert.True(ProfileManager.RestartPending([saved], []));
        Assert.False(ProfileManager.RestartPending([], []));
    }
}
