using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.UI.Screens;
using static System.ConsoleKey;

namespace Adapter.Tests;

public sealed class CredentialTests : TestApp
{
    private ApplicationPaths Paths => new(App.Environment.ContentRootPath);
    private CredentialService Service(string? local = null, string? upstream = null) =>
        new(new CredentialStore(Paths), local, upstream);

    private static CredentialSettings Pair(CredentialProtection protection = CredentialProtection.PlainText) =>
        new() { SchemaVersion = 1, Protection = protection, AdapterKey = "sample-local", UpstreamApiKey = "sample-provider" };

    [Fact]
    public async Task PlainFileReloadsAndSurvivesF9()
    {
        var first = Service();
        first.Save(Pair());
        var json = File.ReadAllText(Paths.CredentialsPath);
        Assert.Contains("PlainText", json);
        Assert.Contains("sample-local", json);
        await Settings.ResetAsync();
        var second = Service();
        second.Load();
        Assert.True(second.Ready);
        Assert.Equal(Pair(), second.Saved);
        Assert.DoesNotContain("sample-provider", second.Saved.ToString());
        Assert.Empty(Directory.GetFiles(Paths.DirectoryPath, "*.tmp"));
    }

    [Fact]
    public async Task LegacySettingsAreImportedOnlyOnceWithoutChangingOriginal()
    {
        await File.WriteAllTextAsync(Settings.SettingsPath, """{"Language":"en"}""");
        var paths = new ApplicationPaths(Path.Combine(Paths.DirectoryPath, "user"));
        using var current = ActivatorUtilities.CreateInstance<ConsoleSettingsService>(App.Services, paths);
        await current.LoadAsync();
        Assert.Equal("en", current.Current.Language);
        Assert.True(File.Exists(paths.SettingsPath));
        await current.SaveAsync(current.Current with { Language = "ru" });
        await current.ReloadAsync();
        Assert.Equal("ru", current.Current.Language);
        await Settings.ReloadAsync();
        Assert.Equal("en", Settings.Current.Language);
    }

    [Fact]
    public void DpapiRoundTripAndFormatSwitch()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var service = Service();
        Assert.Equal(CredentialProtection.WindowsDpapi, service.Saved.Protection);
        service.Save(Pair());
        service.Save(service.Saved with { Protection = CredentialProtection.WindowsDpapi });
        var json = File.ReadAllText(Paths.CredentialsPath);
        Assert.Contains("WindowsDpapi", json);
        Assert.DoesNotContain("sample-", json);
        var reloaded = Service();
        reloaded.Load();
        Assert.Equal(Pair(CredentialProtection.WindowsDpapi), reloaded.Saved);
        reloaded.Save(reloaded.Saved with { Protection = CredentialProtection.PlainText });
        Assert.Contains("sample-provider", File.ReadAllText(Paths.CredentialsPath));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("""{"SchemaVersion":2,"Protection":"PlainText"}""")]
    [InlineData("""{"SchemaVersion":1,"Protection":"WindowsDpapi","AdapterKey":"invalid!"}""")]
    [InlineData("""{"SchemaVersion":1,"Protection":"unexpected"}""")]
    public void CorruptFilesAreNeverOverwritten(string text)
    {
        File.WriteAllText(Paths.CredentialsPath, text);
        var service = Service();
        service.Load();
        Assert.True(service.ReadFailed);
        Assert.Throws<InvalidOperationException>(() => service.Save(Pair()));
        Assert.Equal(text, File.ReadAllText(Paths.CredentialsPath));
    }

    [Fact]
    public void EnvironmentIsAppliedPerKeyAndNeverPersisted()
    {
        var service = Service("environment-local");
        service.Save(Pair());
        Assert.True(service.Ready);
        Assert.Equal("environment-local", service.LocalKey);
        Assert.Null(service.Saved.AdapterKey);
        Assert.DoesNotContain("environment-local", File.ReadAllText(Paths.CredentialsPath));

        Service().Save(Pair());
        var overridden = Service(upstream: "environment-upstream");
        overridden.Load();
        overridden.Save(overridden.Saved with { AdapterKey = "replacement" });
        Assert.Equal("environment-upstream", overridden.UpstreamKey);
        var fromFile = Service();
        fromFile.Load();
        Assert.Equal("sample-provider", fromFile.UpstreamKey);
        Assert.Equal("replacement", fromFile.LocalKey);
    }

    [Fact]
    public void InvalidOrIdenticalKeysAndFailedWritesDoNotChangeActivePair()
    {
        var service = Service();
        service.Save(Pair());
        Assert.Throws<ArgumentException>(() => service.Save(Pair() with { AdapterKey = "header\r\nvalue" }));
        Assert.Throws<ArgumentException>(() => service.Save(Pair() with { AdapterKey = "sample-provider" }));
        if (OperatingSystem.IsWindows())
        {
            using var locked = File.OpenRead(service.Location);
            var error = Record.Exception(() => service.Save(Pair() with { AdapterKey = "blocked" }));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(Pair(), service.Saved);
        Assert.Empty(Directory.GetFiles(Paths.DirectoryPath, "*.tmp"));
    }

    private sealed class ScriptedTerminal : ConnectionTerminal
    {
        public readonly List<string> Pages = [];
        public string? Copied;
        private readonly Queue<ConsoleKeyInfo> _keys = new();
        public void Press(params ConsoleKey[] keys)
        {
            foreach (var key in keys)
                _keys.Enqueue(new ConsoleKeyInfo('\0', key, false, false, false));
        }
        public void Type(string text)
        {
            foreach (var c in text)
                _keys.Enqueue(new ConsoleKeyInfo(c, A, false, false, false));
            Press(Enter);
        }
        public override ValueTask<ConsoleKeyInfo> ReadAsync(CancellationToken token) =>
            ValueTask.FromResult(_keys.Dequeue());
        public override void Show(string page) => Pages.Add(page);
        public override Task CopyLocalKeyAsync(string key, CancellationToken token)
        {
            Copied = key;
            return Task.CompletedTask;
        }
    }

    private RouteOverview Routes => new(Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>(),
        Settings, new HostConnectionService(new HostConnectionStore(Paths), new RejectDirectClient()), Get<LocalizationService>());

    private Task<bool> Show(CredentialService service, ScriptedTerminal terminal, bool first = true) =>
        new ConnectionScreen(service, terminal, Get<LocalizationService>(), Settings, Get<IProviderChecks>(), Routes)
            .ShowAsync(first, "http://127.0.0.1:5150", default);

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task ProfileConsoleImportsAndChangesSelectionWithoutShowingSecrets(string locale)
    {
        if (!OperatingSystem.IsWindows()) return;
        var service = Service();
        service.Save(Pair());
        var terminal = new ScriptedTerminal();
        var language = Get<LocalizationService>();
        language.SetLanguage(locale);
        await Settings.SaveAsync(Settings.Current with { PrimaryRouteMode = RouteMode.AdapterHost });
        var editor = new SettingsScreen(Settings, language, Get<AdapterLogger>());
        await editor.HandleActionAsync(OpenCodeGoAdapter.UI.ConsoleInputAction.NavigateRight, default);
        Assert.True(await Settings.LoadAsync());
        Assert.Equal(RouteMode.AdapterHost, Settings.Current.PrimaryRouteMode);
        language.SetLanguage(locale);
        ProfileScreen Screen(AdapterProfile[] profiles) => new(new ProfileManager(Paths, new ProfileStore(Paths), profiles), profiles,
            terminal, language, service, Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>(),
            Get<IProviderChecks>(), Settings, Routes);
        terminal.Press(I, C, Enter, Escape);
        await Screen([]).ShowAsync(true, default);
        Assert.Equal(service.LocalKey, terminal.Copied);
        Assert.Equal(Pair(), new CredentialStore(Paths).Load());
        var profiles = AdapterProfiles.Load(Paths);
        Assert.Equal(ClientMode.Copilot, profiles[0].Settings.Compatibility);
        Assert.Equal(RouteMode.AdapterHost, profiles[0].Settings.RouteMode);
        terminal.Press(N);
        terminal.Type("Reserve");
        terminal.Type("private-reserve");
        terminal.Press(DownArrow, P, S, Escape);
        await Screen(profiles).ShowAsync(false, default);
        Assert.Contains(language["Route.Host.Missing"], terminal.Pages.Last());
        Assert.Equal(KeyMode.Pinned, profiles[0].Settings.Selection);
        Assert.Equal(RouteMode.AdapterHost, AdapterProfiles.Load(Paths)[0].Settings.RouteMode);
        Assert.Equal("private-reserve", AdapterProfiles.Load(Paths)[0].Candidates().Single().Secret);
        foreach (var page in terminal.Pages)
        {
            Assert.DoesNotContain("private-reserve", page);
            Assert.DoesNotContain(service.LocalKey, page);
            Assert.DoesNotContain(service.UpstreamKey, page);
        }
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task HostPrimaryCheckStaysLocalAndShowsWhyItCannotSend(string language)
    {
        var service = Service();
        service.Save(Pair());
        await Settings.SaveAsync(Settings.Current with { PrimaryRouteMode = RouteMode.AdapterHost, Language = language });
        Get<LocalizationService>().SetLanguage(language);
        var terminal = new ScriptedTerminal();
        terminal.Press(DownArrow, DownArrow, DownArrow, DownArrow, DownArrow, DownArrow, Enter, Escape);
        var screen = new ConnectionScreen(service, terminal, Get<LocalizationService>(), Settings,
            new ProviderChecks(new DirectTransport(new RejectDirectClient()),
                Get<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>(), App.Services), Routes);
        Assert.True(await screen.ShowAsync(false, "http://127.0.0.1:5150", default));
        Assert.Contains(Get<LocalizationService>()["Route.Host.Missing"], terminal.Pages.Last());
        Assert.Contains(Get<LocalizationService>()["Route.AdapterHost"], terminal.Pages.Last());
        Assert.EndsWith(Get<LocalizationService>()["Connection.HostCheckUnavailable"], terminal.Pages.Last().TrimEnd());
    }

    private sealed class RejectDirectClient : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new Xunit.Sdk.XunitException("Unexpected direct HTTP client.");
    }

    [Fact]
    public async Task WizardGeneratesAndCopiesOnlyLocalKeyWithoutEchoingInput()
    {
        var terminal = new ScriptedTerminal();
        var credentials = Service();
        terminal.Press(F6, F2, Enter, Enter, DownArrow, Enter);
        terminal.Type("private-provider");
        if (OperatingSystem.IsWindows())
            terminal.Press(Enter);
        terminal.Press(F5, Escape, F5, Enter);
        Assert.True(await Show(credentials, terminal));
        Assert.True(credentials.Ready);
        Assert.Equal("private-provider", credentials.UpstreamKey);
        Assert.Equal(credentials.LocalKey, terminal.Copied);
        Assert.StartsWith("local-", credentials.LocalKey);
        Assert.Equal(CredentialProtection.PlainText, credentials.Saved.Protection);
        foreach (var frame in terminal.Pages)
        {
            Assert.DoesNotContain(credentials.LocalKey, frame);
            Assert.DoesNotContain(credentials.UpstreamKey, frame);
        }
    }

    [Fact]
    public async Task DiscardAndDeleteRequireConfirmation()
    {
        var terminal = new ScriptedTerminal();
        var service = Service();
        terminal.Press(F2, Escape, Enter);
        Assert.False(await Show(service, terminal));
        Assert.False(File.Exists(service.Location));
        service.Save(Pair());
        terminal.Press(UpArrow, Enter, Escape, Escape);
        Assert.True(await Show(service, terminal, false));
        Assert.True(File.Exists(service.Location));
        terminal.Press(UpArrow, Enter, Enter);
        Assert.False(await Show(service, terminal, false));
        Assert.False(File.Exists(service.Location));
        Assert.False(service.Ready);
    }

    [Fact]
    public async Task ConnectionEditorAppliesNewKeyOnlyAfterSaving()
    {
        var service = Service();
        service.Save(Pair());
        var terminal = new ScriptedTerminal();
        terminal.Press(Enter);
        terminal.Type("new-local");
        terminal.Press(F5, Enter, Escape);
        Assert.True(await Show(service, terminal, false));
        Assert.Equal("new-local", service.LocalKey);
        var reloaded = Service();
        reloaded.Load();
        Assert.Equal("new-local", reloaded.LocalKey);
        Assert.Equal(ConsoleInputAction.ShowConnection, KeyboardHandler.MapKey(new ConsoleKeyInfo('\0', F12, false, false, false)));
    }
}
