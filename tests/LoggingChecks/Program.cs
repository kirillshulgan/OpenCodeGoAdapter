using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Configuration.Enum;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI;

var temp = Directory.CreateTempSubdirectory("LoggingChecks-");
try
{
    await Run(temp.FullName);
}
finally
{
    File.Delete(Path.Combine(temp.FullName, "consolesettings.json"));
    File.Delete(Path.Combine(temp.FullName, "settings.json"));
    temp.Delete();
}

static void Check(bool result, string test)
{
    if (!result) throw new InvalidOperationException(test);
}

static async Task Run(string root)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var services = builder.Services;
    services.Configure<OpenCodeAdapterOptions>(o =>
    {
        o.AdapterKey = "local-marker";
        o.UpstreamApiKey = "remote-marker";
        o.UpstreamBaseUrl = "https://mock.invalid/";
    });
    services.AddSingleton<LocalizationService>();
    services.AddSingleton<ConsoleSettingsService>();
    services.AddSingleton<LogBuffer>();
    services.AddSingleton<AdapterLogger>();
    services.AddSingleton<RequestLogFormatter>();
    services.AddSingleton<MetricsCollector>();
    services.AddSingleton<SessionResolver>();
    services.AddSingleton<IUpstreamTransport, DirectTransport>();
    services.AddSingleton<OpenCodeProxyService>();
    services.AddSingleton<ConsoleUiState>();
    services.AddSingleton<DashboardRenderer>();
    services.AddSingleton(new HostConnectionStore(new ApplicationPaths(root)));
    services.AddSingleton<HostConnectionService>();
    services.AddSingleton<RouteOverview>();
    services.AddHttpClient(OpenCodeProxyService.HttpClientName, c => c.BaseAddress = new Uri("https://mock.invalid/"))
        .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new MockProvider());

    await using var app = builder.Build();
    T Get<T>() where T : notnull => app.Services.GetRequiredService<T>();
    var settings = Get<ConsoleSettingsService>();
    var buffer = Get<LogBuffer>();
    var log = Get<AdapterLogger>();
    var metrics = Get<MetricsCollector>();
    var formatter = Get<RequestLogFormatter>();
    var factory = Get<ILoggerFactory>();
    factory.AddProvider(new AdapterLogProvider(log));
    var system = factory.CreateLogger("Microsoft.AspNetCore.Test");
    app.UseMiddleware<AuthenticationMiddleware>();
    app.MapProxyEndpoints();
    await app.StartAsync();
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
    {
        BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10)
    };

    foreach (var (mode, minimum) in new[]
    {
        (LogModeEnum.Normal, LogLevel.Information), (LogModeEnum.Debug, LogLevel.Debug),
        (LogModeEnum.Quiet, LogLevel.Warning), (LogModeEnum.Silent, LogLevel.Error)
    })
    {
        await settings.SaveAsync(settings.Current with
        {
            LogMode = mode, Diagnostics = new() { ShowHealthChecks = true, ShowModelRequests = true },
            Metrics = new() { ToolCalls = true, CachedTokens = true }
        });
        buffer.Clear();
        await client.GetStringAsync("/health?test=query-marker");
        using var denied = await client.GetAsync("/v1/models");
        Check(denied.StatusCode == HttpStatusCode.Unauthorized, "401");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "local-marker");
        await client.GetStringAsync("/v1/models");
        using var chat = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "remote-marker", messages = new[] { new { role = "user", content = "prompt-marker" } }
        });
        Check(await chat.Content.ReadAsStringAsync() == MockProvider.Body, "JSON passthrough");
        client.DefaultRequestHeaders.Authorization = null;
        system.LogWarning("warning-marker");
        system.LogError(new IOException("exception-marker"), "error-marker");
        log.Debug("Request.InvalidJson");
        var entries = buffer.GetSnapshot();
        var info = minimum <= LogLevel.Information ? 1 : 0;
        var warnings = minimum <= LogLevel.Warning ? 2 : 0;
        Check(entries.Count(e => e.Request?.IsHealthCheck == true) == info, $"{mode} health");
        Check(entries.Count(e => e.Request?.IsModelRequest == true) == info, $"{mode} models");
        Check(entries.Count(e => e.IsRequest) == 3 * info, $"{mode} request count");
        Check(entries.Count(e => e.Level == LogLevel.Warning) == warnings, $"{mode} warnings");
        Check(entries.Count(e => e.Level == LogLevel.Error) == 1, $"{mode} errors");
        Check(entries.Count(e => e.Level == LogLevel.Debug) == (mode == LogModeEnum.Debug ? 1 : 0), "Debug");
        Check(entries.All(e => e.Level >= minimum), "Minimum");
        var snapshot = metrics.GetRecentRequests(1).Single();
        Check(snapshot is { ToolCalls: 1, InputTokens: 0, OutputTokens: 0, CachedTokens: 0 }, "Zero usage");
        Check(!JsonSerializer.Serialize(new { entries, snapshot, sessions = metrics.GetSessions() })
            .Contains("-marker"), "Unexpected sensitive data");
        Console.WriteLine($"{mode} HTTP + system logs OK");
    }

    await settings.SaveAsync(settings.Current with { LogMode = LogModeEnum.Debug, Diagnostics = new() });
    buffer.Clear();
    await client.GetStringAsync("/health");
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "local-marker");
    await client.GetStringAsync("/v1/models");
    Check(buffer.Count == 0, "Disabled service endpoints");
    CheckFormatting(settings.Current, formatter);
    CheckSse(log);
    await app.StopAsync();
    await CheckOutput(app.Services, settings);
}

static async Task CheckOutput(IServiceProvider services, ConsoleSettingsService settings)
{
    var state = services.GetRequiredService<ConsoleUiState>();
    var formatter = services.GetRequiredService<RequestLogFormatter>();
    var buffer = services.GetRequiredService<LogBuffer>();
    buffer.Clear();
    var logger = new AdapterLogger(settings, buffer,
        services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>());
    using var writer = new ConsoleLogWriter(logger, formatter, settings, state);
    await settings.SaveAsync(settings.Current with { UseColors = false });
    var original = Console.Out;
    using var output = new StringWriter();
    try
    {
        Console.SetOut(output);
        state.SetDashboardActive(true);
        logger.Request(new() { StatusCode = 502 });
        Check(buffer.LastError?.Request?.StatusCode == 502, "Buffered error");
        var dashboard = services.GetRequiredService<DashboardRenderer>();
        var terminal = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
        {
            Out = new Spectre.Console.AnsiConsoleOutput(output), Ansi = Spectre.Console.AnsiSupport.No
        });
        terminal.Profile.Width = 160;
        terminal.Write(dashboard.Render(services.GetRequiredService<MetricsCollector>().GetStatistics(), false, 160));
        Check(output.ToString().Contains("HTTP 502"), "Dashboard error");
        output.GetStringBuilder().Clear();
        state.SetDashboardActive(false);
        await writer.StartAsync(default);
        logger.Request(new() { StatusCode = 503 });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await writer.StopAsync(timeout.Token);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(lines.Length == 1 && lines[0].Contains("HTTP 503"), "Console duplicate or loss");
        Check(buffer.Count == 2 && buffer.GetSnapshot().Select(e => e.SequenceId).Distinct().Count() == 2,
            "One event per request");
    }
    finally
    {
        Console.SetOut(original);
    }
    Console.WriteLine("Dashboard to console OK");
}

static void CheckFormatting(ConsoleSettings settings, RequestLogFormatter formatter)
{
    var request = new RequestLogData
    {
        Model = "sample-model", SessionId = "abcdefgh12345678", Initiator = "user",
        DurationSeconds = 12.5, TTFTSeconds = 1.5, TokensPerSecond = 45,
        InputTokens = 0, OutputTokens = 0, CachedTokens = 0, ToolCalls = 0,
        StatusCode = 200, ResponseBytes = 1024, ResponseHeadersMilliseconds = 17,
        InteractionId = "interaction-id", SessionResolutionMethod = "ConversationAnchor"
    };
    string Format(MetricsOptions metrics, DiagnosticsOptions diagnostics, RequestLogData? data = null) =>
        formatter.FormatMessage(new AdapterLogEntry { Request = data ?? request },
            settings with { Metrics = metrics, Diagnostics = diagnostics });

    var flags = new Dictionary<string, string>
    {
        ["Model"] = "sample-model", ["SessionId"] = "[abcdefgh]", ["Initiator"] = "USER",
        ["Duration"] = "12.50s", ["TTFT"] = "TTFT 1.50s", ["TokensPerSecond"] = "45.0 t/s",
        ["InputTokens"] = "↑0", ["OutputTokens"] = "↓0", ["CachedTokens"] = "CACHE 0", ["ToolCalls"] = "TOOLS 0"
    };
    foreach (var active in flags.Keys.Append(""))
    {
        var metrics = new MetricsOptions();
        foreach (var name in flags.Keys)
            typeof(MetricsOptions).GetProperty(name)!.SetValue(metrics, name == active);
        var line = Format(metrics, new());
        foreach (var (name, marker) in flags)
            Check(line.Contains(marker) == (active == name), $"{active} vs {name}: {line}");
        using var document = JsonDocument.Parse(MockProvider.Body);
        UsageParser.TryParse(document.RootElement, out var usage, metrics);
        Check(usage.InputTokens.HasValue == (metrics.InputTokens || metrics.CachedTokens) &&
            usage.OutputTokens.HasValue == (metrics.OutputTokens || metrics.TokensPerSecond) &&
            usage.CachedTokens.HasValue == metrics.CachedTokens, "Selective parsing");
        Check(metrics.RequiresResponseInspection == (active is "TTFT" or "TokensPerSecond" or
            "InputTokens" or "OutputTokens" or "CachedTokens" or "ToolCalls"), $"Inspection {active}");
    }

    var diagnostics = new Dictionary<string, string>
    {
        ["ShowInteractionId"] = "INT interact", ["ShowFullSessionId"] = "abcdefgh12345678",
        ["ShowResponseSize"] = "1.00 KB", ["ShowRequestPath"] = "POST /v1/chat/completions",
        ["ShowResponseHeadersTime"] = "HEADERS 17ms", ["ShowSessionResolutionMethod"] = "ConversationAnchor"
    };
    foreach (var active in diagnostics.Keys)
    {
        var options = new DiagnosticsOptions();
        typeof(DiagnosticsOptions).GetProperty(active)!.SetValue(options, true);
        var line = Format(new(), options);
        foreach (var (name, marker) in diagnostics)
            Check(line.Contains(marker) == (active == name), $"{active} vs {name}: {line}");
    }
    var absent = Format(new() { ToolCalls = true, CachedTokens = true }, new(), new() { StatusCode = 200 });
    foreach (var marker in new[] { "↑—", "↓—", "CACHE —", "TOOLS —" })
        Check(absent.Contains(marker), marker);
    Console.WriteLine("10 metrics + diagnostics OK");
}

static void CheckSse(AdapterLogger log)
{
    RequestMetricsSnapshot Observe(params string[] payloads)
    {
        var request = new RequestMetrics(new SessionResolutionResult
        {
            SessionId = "example", ResolutionMethod = SessionResolutionMethodEnum.Temporary
        }, new MetricsOptions { ToolCalls = true });
        request.MarkResponseHeadersReceived(true);
        var observer = new SseMetricsObserver(request, 4096, log);
        int time = 0;
        foreach (var payload in payloads.Append("[DONE]"))
        {
            time++;
            foreach (var b in Encoding.UTF8.GetBytes($"data: {payload}\r\n\r\n"))
                observer.Append(new byte[] { b }, time);
        }
        observer.Complete(time);
        return request.Complete(200);
    }

    const string usage = """{"choices":[],"usage":{"completion_tokens":9}}""";
    const string text = """{"choices":[{"index":0,"delta":{"content":"Привет"}}]}""";
    Check(Observe(usage).ToolCalls == null, "Unknown calls");
    Check(Observe(text).ToolCalls == 0, "No calls");
    var result = Observe(
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call1","index":0}]}}]}""",
        text,
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"args-marker"}},{"id":"call2","index":1}]}}]}""",
        """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call2"}]}},{"index":1,"delta":{"tool_calls":[{"index":0}]}}]}""",
        text, usage);
    Check(result is { ToolCalls: 3, TTFTSeconds: 2 } && Math.Abs(result.TokensPerSecond!.Value - 8d/3) < 0.001,
        "Fragmented SSE, TTFT, speed");
    Console.WriteLine("SSE byte fragments + tool calls OK");
}

sealed class MockProvider : HttpMessageHandler
{
    public const string Body = """
        {"choices":[{"message":{"content":"response-marker","tool_calls":[{"function":{"arguments":"args-marker"}}]}}],"usage":{"prompt_tokens":0,"completion_tokens":0,"prompt_tokens_details":{"cached_tokens":0}}}
        """;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get ? "{}" : Body, Encoding.UTF8, "application/json")
        });
}
