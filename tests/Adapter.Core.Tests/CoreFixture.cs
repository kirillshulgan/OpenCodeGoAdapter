global using System.Text;
global using System.Text.Json;
global using OpenCodeGoAdapter.Configuration;
global using OpenCodeGoAdapter.Credentials;
global using OpenCodeGoAdapter.Localization;
global using OpenCodeGoAdapter.Logging;
global using OpenCodeGoAdapter.Metrics;
global using OpenCodeGoAdapter.Sessions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Adapter.Core.Tests;

public abstract class CoreFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("CoreTests-");
    protected ApplicationPaths Paths { get; }
    protected LocalizationService Language { get; } = new(NullLogger<LocalizationService>.Instance);
    protected ConsoleSettingsService Settings { get; }
    protected MetricsCollector Metrics { get; }
    protected LogBuffer Buffer { get; }
    protected AdapterLogger Logger { get; }
    protected OpenCodeAdapterOptions OptionsSnapshot { get; } = new()
    {
        AdapterKey = "sample-local-secret", UpstreamApiKey = "sample-provider-secret"
    };

    protected CoreFixture()
    {
        Paths = new ApplicationPaths(_root.FullName);
        Settings = CreateSettings();
        Metrics = new MetricsCollector(Settings);
        Buffer = new LogBuffer(Settings);
        Logger = new AdapterLogger(Settings, Buffer, Options.Create(OptionsSnapshot));
    }

    protected ConsoleSettingsService CreateSettings() => new(new EnvironmentStub(_root.FullName),
        NullLogger<ConsoleSettingsService>.Instance, Language, Paths);

    private sealed class EnvironmentStub(string directory) : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "CoreTests";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = directory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    protected static SessionResolutionResult Session(string id) => new()
    {
        SessionId = id, ResolutionMethod = SessionResolutionMethodEnum.ConversationAnchor
    };

    public void Dispose()
    {
        Buffer.Dispose();
        Metrics.Dispose();
        Settings.Dispose();
        _root.Delete(true);
        GC.SuppressFinalize(this);
    }
}
