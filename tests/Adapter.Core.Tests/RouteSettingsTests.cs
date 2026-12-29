using System.Text.Json.Nodes;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Core.Tests;

public sealed class RouteSettingsTests : CoreFixture
{
    private string Manifest => Path.Combine(Paths.DirectoryPath, "profiles.json");

    [Fact]
    public async Task LegacyPrimaryMigratesOnWriteAndSurvivesAppearanceReset()
    {
        const string legacy = """{"SchemaVersion":1,"Language":"en"}""";
        await File.WriteAllTextAsync(Settings.SharedPath, legacy);
        Assert.True(await Settings.LoadAsync());
        Assert.Equal(RouteMode.Direct, Settings.Current.PrimaryRouteMode);
        Assert.Equal(legacy, await File.ReadAllTextAsync(Settings.SharedPath));
        await Settings.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        Assert.Equal("en", Settings.Current.Language);
        await Settings.SaveAsync(Settings.Current with { MaxLogEntries = 42 });
        await Settings.ResetAsync();
        using var reload = CreateSettings();
        Assert.True(await reload.LoadAsync());
        Assert.Equal(RouteMode.AdapterHost, reload.Current.PrimaryRouteMode);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Settings.SharedPath));
        Assert.Equal(2, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal("AdapterHost", doc.RootElement.GetProperty("PrimaryRouteMode").GetString());
        Assert.DoesNotContain("RouteMode", await File.ReadAllTextAsync(Settings.SettingsPath));
    }

    [Theory]
    [InlineData("""{"SchemaVersion":2}""")]
    [InlineData("""{"SchemaVersion":2,"PrimaryRouteMode":"Other"}""")]
    [InlineData("""{"SchemaVersion":2,"PrimaryRouteMode":0}""")]
    [InlineData("""{"SchemaVersion":2,"PrimaryRouteMode":null}""")]
    [InlineData("""{"SchemaVersion":2,"PrimaryRouteMode":"Direct, AdapterHost"}""")]
    public async Task InvalidPrimaryDoesNotBecomeDirectOrOverwriteTheFile(string json)
    {
        await File.WriteAllTextAsync(Settings.SharedPath, json);
        Assert.True(await Settings.LoadAsync());
        Assert.Equal(RouteMode.Invalid, Settings.Current.PrimaryRouteMode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings.SaveSharedAsync(Settings.Shared));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings.ResetAsync());
        Assert.Equal(json, await File.ReadAllTextAsync(Settings.SharedPath));
        await Settings.SetPrimaryRouteModeAsync(RouteMode.Direct);
        Assert.Equal(RouteMode.Direct, Settings.Current.PrimaryRouteMode);
    }

    [Theory]
    [InlineData("""{"SchemaVersion":3,"PrimaryRouteMode":"Direct"}""")]
    [InlineData("""{"SchemaVersion":2,"PrimaryRouteMode":"AdapterHost","PrimaryRouteMode":"Direct"}""")]
    public async Task AmbiguousSharedFileFailsWithoutChangingCurrentRoute(string json)
    {
        await Settings.SaveAsync(Settings.Current with { PrimaryRouteMode = RouteMode.AdapterHost });
        await File.WriteAllTextAsync(Settings.SharedPath, json);
        Assert.False(await Settings.LoadAsync());
        Assert.Equal(RouteMode.AdapterHost, Settings.Current.PrimaryRouteMode);
        Assert.Equal(json, await File.ReadAllTextAsync(Settings.SharedPath));
    }

    [Fact]
    public async Task FailedPrimaryChangeNeverPublishesOrRevertsToDirect()
    {
        Assert.True(await Settings.LoadAsync());
        await Settings.SetPrimaryRouteModeAsync(RouteMode.AdapterHost);
        var notifications = 0;
        Settings.SettingsChanged += _ => notifications++;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Settings.SetPrimaryRouteModeAsync(RouteMode.Direct, new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Settings.SetPrimaryRouteModeAsync((RouteMode)45));
        Assert.Equal(0, notifications);
        Assert.Equal(RouteMode.AdapterHost, Settings.Current.PrimaryRouteMode);
        using var reloaded = CreateSettings();
        Assert.True(await reloaded.LoadAsync());
        Assert.Equal(RouteMode.AdapterHost, reloaded.Current.PrimaryRouteMode);
    }

    private sealed class MissingHost : IProviderChecks
    {
        public ProviderRead? Capture(RouteMode mode, HostOperation operation)
        {
            Assert.Equal(RouteMode.AdapterHost, mode);
            return null;
        }
    }

    [Theory]
    [InlineData(RouteMode.AdapterHost, "provider")]
    [InlineData(RouteMode.Invalid, "provider")]
    [InlineData(RouteMode.Direct, "")]
    [InlineData(RouteMode.Direct, "local")]
    [InlineData(RouteMode.Direct, "bad key")]
    public async Task ModelsAndQuotaRejectUnavailableRouteOrKeyBeforeCreatingClient(RouteMode route, string key)
    {
        var checks = new MissingHost();
        var credentials = new CredentialService(new CredentialStore(Paths), "local", key);
        var result = await ConnectionCheck.CheckModelsAsync(route, credentials, checks, default);
        Assert.Equal(route switch
        {
            RouteMode.Direct => OperationStatus.InvalidCredentials,
            RouteMode.AdapterHost => OperationStatus.HostUnavailable,
            _ => OperationStatus.InvalidProfile
        }, result.Status);
        var settings = new ProfileSettings
        {
            Url = "http://127.0.0.1:5150/go/v1", UpstreamBaseUrl = "https://opencode.ai/zen/go/v1/",
            KeyEnvs = ["KEY"], LocalKeyEnv = "LOCAL", Quota = QuotaSource.Go, RouteMode = route
        };
        var profile = new AdapterProfile(settings, "local", [new ProviderKey(key)]);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default);
        await ProfileManager.RefreshQuotaAsync(profile, checks, default, 0);
        Assert.Equal(route == RouteMode.AdapterHost, profile.Keys[0].Usage().Stale);
    }

    [Fact]
    public void FailedReloadDiscardsOldProviderKeyButDoesNotOverwriteTheFile()
    {
        var store = new CredentialStore(Paths);
        var credentials = new CredentialService(store, "local", null);
        credentials.Save(credentials.Saved with { UpstreamApiKey = "old-provider" });
        OptionsSnapshot.UseCredentials(credentials);
        Assert.True(OptionsSnapshot.TryGetPrimaryProviderKey(out _));
        File.WriteAllText(store.Location, "{broken");
        credentials.Load();
        Assert.True(credentials.ReadFailed);
        Assert.False(credentials.Ready);
        Assert.False(OptionsSnapshot.TryGetPrimaryProviderKey(out _));
        Assert.Equal("{broken", File.ReadAllText(store.Location));
        var environment = new CredentialService(store, "local", "env-provider");
        environment.Load();
        Assert.True(environment.Ready);
        Assert.True(environment.ReadFailed);
    }

    [Fact]
    public void LegacyProfilesMigrateTogetherAndKeepIndependentRoutesThroughEdits()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new ProfileStore(Paths);
        var manager = new ProfileManager(Paths, store, []);
        var edit = new ProfileEdit("A", "http://127.0.0.1:5150/a/v1", "https://test.invalid/v1/",
            ClientMode.Auto, QuotaSource.Headers, 30, 60);
        Assert.True(manager.Save(null, edit, "synthetic-a").Succeeded);
        Assert.True(manager.Save(null, edit with { Name = "B", Url = "http://127.0.0.1:5150/b/v1" },
            "synthetic-b").Succeeded);
        var old = JsonNode.Parse(File.ReadAllText(Manifest))!["Profiles"]!.AsArray();
        foreach (var value in old) value!.AsObject().Remove("RouteMode");
        File.WriteAllText(Manifest, old.ToJsonString());
        var live = manager.Read();
        Assert.All(live, p => Assert.Equal(RouteMode.Direct, p.Settings.RouteMode));
        Assert.Equal(old.ToJsonString(), File.ReadAllText(Manifest));
        manager = new ProfileManager(Paths, store, live);
        var id = live[0].Settings.Id;
        var previous = live[0];
        Assert.True(manager.SetRouteMode(id, RouteMode.AdapterHost).Succeeded);
        Assert.Equal(RouteMode.Direct, previous.Settings.RouteMode);
        Assert.Equal(RouteMode.AdapterHost, live[0].Settings.RouteMode);
        Assert.Same(previous.Keys[0], live[0].Keys[0]);
        Assert.False(ProfileManager.RestartPending(manager.Read()[0].Settings, live));
        Assert.True(manager.Toggle(id).Succeeded);
        Assert.True(manager.Toggle(id).Succeeded);
        Assert.True(manager.Save(id, edit with { Name = "Renamed" }, null).Succeeded);
        Assert.True(manager.ChangePool(id, live[0].Settings.KeyEnvs[0], PoolAction.Pin).Succeeded);
        var saved = JsonNode.Parse(File.ReadAllText(Manifest))!;
        Assert.Equal(2, saved["SchemaVersion"]!.GetValue<int>());
        Assert.Equal("AdapterHost", saved["Profiles"]![0]!["RouteMode"]!.GetValue<string>());
        Assert.Equal("Direct", saved["Profiles"]![1]!["RouteMode"]!.GetValue<string>());
        Assert.Equal("Renamed", manager.Read()[0].Settings.Name);
        Assert.Equal(RouteMode.AdapterHost, live[0].Settings.RouteMode);
        Assert.Equal(RouteMode.Direct, live[1].Settings.RouteMode);
        using (File.OpenRead(Manifest))
            Assert.False(manager.SetRouteMode(id, RouteMode.Direct).Succeeded);
        Assert.Equal(RouteMode.AdapterHost, live[0].Settings.RouteMode);
        Assert.Equal(RouteMode.AdapterHost, manager.Read()[0].Settings.RouteMode);
        Assert.False(manager.SetRouteMode(id, (RouteMode)99).Succeeded);

        var first = saved["Profiles"]![0]!.AsObject();
        first.Remove("RouteMode");
        File.WriteAllText(Manifest, saved.ToJsonString());
        Assert.Equal(RouteMode.Invalid, manager.Read()[0].Settings.RouteMode);
        first["RouteMode"] = "Unrecognized";
        File.WriteAllText(Manifest, saved.ToJsonString());
        var invalid = manager.Read();
        Assert.Equal(RouteMode.Invalid, invalid[0].Settings.RouteMode);
        Assert.Equal(RouteMode.Direct, invalid[1].Settings.RouteMode);
        Assert.False(manager.Toggle(id).Succeeded);
        Assert.Equal(saved.ToJsonString(), File.ReadAllText(Manifest));
        saved["SchemaVersion"] = 99;
        File.WriteAllText(Manifest, saved.ToJsonString());
        Assert.Throws<InvalidDataException>(() => manager.Read());
    }
}
