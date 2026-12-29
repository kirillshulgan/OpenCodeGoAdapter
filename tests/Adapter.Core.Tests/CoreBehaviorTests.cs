using System.Net;
using OpenCodeGoAdapter.Proxy;

namespace Adapter.Core.Tests;

public sealed class CoreBehaviorTests : CoreFixture
{
    [Fact]
    public void AssemblyHasNoServerOrUiDependencies()
    {
        var core = typeof(AdapterLogger).Assembly;
        Assert.Equal("Adapter.Core", core.GetName().Name);
        Assert.DoesNotContain(core.GetReferencedAssemblies(), reference =>
            reference.Name!.StartsWith("Microsoft.AspNetCore") ||
            reference.Name is "PresentationFramework" or "Spectre.Console" or "Adapter.Server" or "System.Console");
        var resources = core.GetManifestResourceNames();
        foreach (var name in new[] { "consolesettings.json", "Localization.en.json", "Localization.ru.json" })
            Assert.Contains(name, resources);
    }

    [Fact]
    public async Task LegacyMigrationBacksUpOriginalAndKeepsSettingsIndependent()
    {
        const string legacy = """{"Language":"en","MaxSessionHistory":42,"UseColors":false,"RefreshIntervalMs":320}""";
        await File.WriteAllTextAsync(Paths.SettingsPath, legacy);
        await Settings.LoadAsync();
        Assert.Equal("en", Settings.Shared.Language);
        Assert.Equal(42, Settings.Shared.MaxSessionHistory);
        Assert.False(Settings.Current.UseColors);
        Assert.Equal(legacy, await File.ReadAllTextAsync(Settings.BackupPath));
        Assert.DoesNotContain("Language", await File.ReadAllTextAsync(Settings.SettingsPath));
        Assert.DoesNotContain("UseColors", await File.ReadAllTextAsync(Settings.SharedPath));
        await Settings.SaveAsync(Settings.Current with { Language = "ru" });
        await File.WriteAllTextAsync(Paths.SettingsPath, legacy);
        using var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal("ru", reloaded.Shared.Language);
        Assert.Equal(320, reloaded.Current.RefreshIntervalMs);
        Assert.Equal(legacy, await File.ReadAllTextAsync(Settings.BackupPath));
    }

    [Fact]
    public async Task SharedOnlyUpdateLeavesCliFileUntouchedAndNotifiesCollectors()
    {
        await Settings.LoadAsync();
        using var locked = File.OpenRead(Settings.SettingsPath);
        var oldAppearance = Settings.Current.Appearance();
        await Settings.SaveSharedAsync(Settings.Shared with { Language = "en", MaxLogEntries = 17 });
        Assert.Equal(17, Buffer.Capacity);
        using var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal("en", reloaded.Shared.Language);
        Assert.Equal(oldAppearance, reloaded.Current.Appearance());
    }

    [Fact]
    public async Task InterruptedSaveRestoresBothPreviousFilesBeforeReading()
    {
        var old = Settings.Current with { Language = "en", RefreshIntervalMs = 321 };
        await Settings.SaveAsync(old);
        var journal = JsonSerializer.Serialize(new
        {
            Console = await File.ReadAllBytesAsync(Settings.SettingsPath),
            Shared = await File.ReadAllBytesAsync(Settings.SharedPath)
        });
        await File.WriteAllTextAsync(Settings.SharedPath + ".rollback", journal);
        await File.WriteAllTextAsync(Settings.SettingsPath, """{"RefreshIntervalMs":900}""");
        await File.WriteAllTextAsync(Settings.SharedPath, "{");
        using var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal(old, reloaded.Current);
        Assert.False(File.Exists(Settings.SharedPath + ".rollback"));
    }

    [Fact]
    public async Task WindowsSharingFailureOnSecondFileRollsBackFirstFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        await Settings.SaveAsync(Settings.Current);
        var original = await File.ReadAllBytesAsync(Settings.SettingsPath);
        using var reader = File.OpenRead(Settings.SharedPath);
        var error = await Record.ExceptionAsync(() =>
            Settings.SaveAsync(Settings.Current with { RefreshIntervalMs = 666, Language = "en" }));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(original, await File.ReadAllBytesAsync(Settings.SettingsPath));
        Assert.Equal("ru", Settings.Current.Language);
        Assert.False(File.Exists(Settings.SharedPath + ".rollback"));
    }

    [Fact]
    public void MissingAndSlowSubscribersDoNotBlockDeliveryOrReceiveRawSecrets()
    {
        for (var n = 0; n < 1100; n++) Logger.Warning("event");
        Assert.Equal(0, Logger.DroppedEntries);
        using var slow = Logger.Subscribe();
        using var current = Logger.Subscribe();
        for (var n = 0; n < 1100; n++)
        {
            Logger.Warning("test", OptionsSnapshot.UpstreamApiKey, new IOException(OptionsSnapshot.AdapterKey));
            Assert.True(current.Reader.TryRead(out var entry));
            Assert.Equal("[redacted]", entry.Arguments[0]);
            Assert.Equal("IOException", entry.Arguments[1]);
        }
        Assert.Equal(76, Logger.DroppedEntries);
        Assert.Equal(Buffer.Capacity, Buffer.Count);
        slow.Dispose();
        current.Paused = true;
        Logger.Warning("paused");
        Assert.False(current.Reader.TryRead(out _));
        current.Paused = false;
        Logger.Warning("next");
        Assert.True(current.Reader.TryRead(out var next));
        Assert.Equal("next", next.MessageKey);
        Assert.Equal(76, Logger.DroppedEntries);
    }

    [Fact]
    public async Task RuntimeKeysAreExcludedFromJsonAndSessionMetadata()
    {
        var profile = new ProfileSettings
        {
            Url = "http://127.0.0.1/v1", UpstreamBaseUrl = "https://example.invalid/v1/",
            LocalKeyEnv = "LOCAL", KeyEnvs = ["PROVIDER"]
        };
        OptionsSnapshot.UseProfiles([new AdapterProfile(profile, "local-test-token", [new ProviderKey("upstream-test-token")])]);
        var json = JsonSerializer.Serialize(OptionsSnapshot);
        Assert.DoesNotContain("test-token", json);
        Assert.DoesNotContain(OptionsSnapshot.AdapterKey, json);
        Assert.DoesNotContain(OptionsSnapshot.UpstreamApiKey, json);

        using var stream = new MemoryStream("""{"model":"upstream-test-token"}"""u8.ToArray());
        var session = await new SessionIdentity(Logger, OptionsSnapshot).ResolveAsync(stream,
            profile with { Url = "http://127.0.0.1/local-test-token/v1" }, null, null, null);
        Assert.Null(session.ApiPath);
        Assert.Null(session.Model);
    }

    [Fact]
    public async Task IdentityPreservesGuidAndSeparatesProfilesWithoutHttp()
    {
        var resolver = new SessionIdentity(Logger, OptionsSnapshot);
        using var stream = new MemoryStream("""{"messages":[{"role":"user","content":"Hello"}]}"""u8.ToArray());
        var legacy = await resolver.ResolveAsync(stream, null, null, null, null);
        Assert.Equal("73f8afc8-a537-76aa-a985-8392aa543beb", legacy.SessionId);
        var first = new ProfileSettings
        {
            Id = "a", Url = "http://127.0.0.1/v1", UpstreamBaseUrl = "https://example.invalid/v1/",
            LocalKeyEnv = "LOCAL", KeyEnvs = ["PROVIDER"], Compatibility = ClientMode.Copilot
        };
        var a = await resolver.ResolveAsync(stream, first, null, null, null);
        var b = await resolver.ResolveAsync(stream, first with { Id = "b" }, null, null, null);
        Assert.NotEqual(a.SessionId, b.SessionId);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void ProfileEditsAndKeySelectionUseOneService()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new ProfileStore(Paths);
        var manager = new ProfileManager(Paths, store, []);
        var edit = new ProfileEdit("A", "http://127.0.0.1:5150/a/v1", "https://mock.invalid/v1/",
            ClientMode.Auto, QuotaSource.Headers, 30, 60);
        Assert.Equal(OperationStatus.RestartRequired, manager.Save(null, edit, "secret-A").Status);
        var live = manager.Read();
        manager = new ProfileManager(Paths, store, live);
        var identity = live.Single().Settings.Identity;
        var key = live[0].Settings.KeyEnvs.Single();
        Assert.True(manager.ChangePool(identity, key, PoolAction.Add, "backup", "secret-B").Succeeded);
        var backup = live[0].Settings.KeyEnvs.Last();
        Assert.True(manager.ChangePool(identity, backup, PoolAction.Pin).Succeeded);
        var original = live[0].Keys[1];
        Assert.True(manager.ChangePool(identity, backup, PoolAction.Rename, " Standby ").Succeeded);
        Assert.Same(original, live[0].Keys[1]);
        Assert.Equal("Standby", manager.Read()[0].Settings.Alias(1));
        foreach (var invalidAlias in new[] { " ", new string('a', 49), original.Secret, live[0].LocalKey })
            Assert.False(manager.ChangePool(identity, backup, PoolAction.Rename, invalidAlias).Succeeded);
        Assert.False(manager.ChangePool(identity, backup, PoolAction.Replace, "same", "same").Succeeded);
        Assert.Equal("Standby", manager.Read()[0].Settings.Alias(1));
        Assert.Equal("secret-B", manager.Read()[0].Candidates().Single().Secret);
        var invalid = manager.ChangePool(identity, backup, PoolAction.Toggle);
        Assert.False(invalid.Succeeded);
        Assert.DoesNotContain("secret-B", invalid.ToString());
        Assert.False(manager.Save(identity, edit with { UpstreamBaseUrl = "https://other.invalid/" }, null).Succeeded);
        Assert.True(manager.Save(identity, edit with { Name = "Renamed" }, null).Succeeded);
        Assert.Equal("Renamed", manager.Read()[0].Settings.Name);
        Assert.DoesNotContain("secret-", File.ReadAllText(Path.Combine(Paths.DirectoryPath, "profiles.json")));
    }

    [Fact]
    public async Task ConnectionCheckReturnsOnlyStatusAndLocalizedKeys()
    {
        var credentials = new CredentialService(new CredentialStore(Paths), "local-test", "provider-test");
        var result = await ConnectionCheck.CheckModelsAsync(RouteMode.Direct, credentials, new FakeProvider(), default);
        Assert.Equal(401, result.HttpStatus);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain("private", result.ToString());
        foreach (var locale in new[] { "ru", "en" })
        {
            Language.SetLanguage(locale);
            foreach (var status in Enum.GetValues<OperationStatus>())
            {
                var key = new OperationResult(status).MessageKey;
                Assert.NotEqual(key, Language[key]);
            }
        }
    }

    private sealed class FakeProvider : IProviderChecks
    {
        public ProviderRead Capture(RouteMode mode, HostOperation operation)
        {
            Assert.Equal(RouteMode.Direct, mode);
            Assert.Equal(HostOperation.Models, operation);
            return (key, _) =>
            {
                Assert.Equal("provider-test", key);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    { Content = new StringContent("private") });
            };
        }
    }
}
