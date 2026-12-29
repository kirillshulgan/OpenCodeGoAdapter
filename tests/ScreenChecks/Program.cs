using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.UI.Screens;
using Spectre.Console;
using Spectre.Console.Rendering;
using static OpenCodeGoAdapter.UI.ConsoleInputAction;

var temp = Directory.CreateTempSubdirectory("ScreenChecks-");
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    ContentRootPath = temp.FullName
});
builder.Services.Configure<OpenCodeAdapterOptions>(o => o.ListenUrl = "http://127.0.0.1:39812/");
builder.Services.AddSingleton<LocalizationService>();
builder.Services.AddSingleton<ConsoleSettingsService>();
builder.Services.AddSingleton<MetricsCollector>();
builder.Services.AddSingleton<SessionsScreen>();
builder.Services.AddSingleton<OpenCodeGoAdapter.Logging.LogBuffer>();
builder.Services.AddSingleton<OpenCodeGoAdapter.Logging.AdapterLogger>();
builder.Services.AddSingleton<OpenCodeGoAdapter.Logging.RequestLogFormatter>();
builder.Services.AddSingleton<ConsoleUiState>();
builder.Services.AddSingleton<DashboardRenderer>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton(new HostConnectionStore(new ApplicationPaths(temp.FullName)));
builder.Services.AddSingleton<HostConnectionService>();
builder.Services.AddSingleton<RouteOverview>();
builder.Services.AddSingleton<SettingsScreen>();
builder.Services.AddSingleton<StatisticsScreen>();
builder.Services.AddSingleton<HelpScreen>();
builder.Services.AddSingleton<ConsoleRenderer>();
using var host = builder.Build();
var metrics = host.Services.GetRequiredService<MetricsCollector>();
var sessions = host.Services.GetRequiredService<SessionsScreen>();
var language = host.Services.GetRequiredService<LocalizationService>();

static string Frame(IRenderable view, int width = 110)
{
    var output = new StringWriter();
    var console = AnsiConsole.Create(new AnsiConsoleSettings
    {
        // Test the plain-text layout independently of the CI host's terminal profile.
        Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        Ansi = AnsiSupport.No,
        ColorSystem = ColorSystemSupport.NoColors,
        Out = new AnsiConsoleOutput(output)
    });
    console.Profile.Width = width;
    console.Write(view);
    return output.ToString();
}

static void Check(bool ok, string step)
{
    if (!ok) throw new InvalidOperationException(step);
}

void Add(string id, int status)
{
    var request = metrics.BeginRequest(new SessionResolutionResult
    {
        SessionId = id, ResolutionMethod = SessionResolutionMethodEnum.ConversationAnchor,
        Model = "model[1]\n" + new string('Я', 200), Initiator = "user"
    }, status == 200 ? RouteMode.AdapterHost : RouteMode.Direct);
    Check(metrics.CompleteRequest(request.Complete(status)), "Complete");
}

foreach (var locale in new[] { "ru", "en" })
{
    language.SetLanguage(locale);
    metrics.ResetStatistics();
    var renderer = host.Services.GetRequiredService<ConsoleRenderer>();
    string Screen(ScreenTypeEnum screen) => Frame(renderer.Render(screen, metrics.GetStatistics(), false));
    var help = Screen(ScreenTypeEnum.Help);
    Check(help.Contains("F12") && help.Contains("http://127.0.0.1:39812/v1"), "Connection help");
    Check(Screen(ScreenTypeEnum.Dashboard).Contains("v" + OpenCodeGoAdapter.AdapterVersion.Value), "Version");
    Check(help.Contains(language["Help.Title"]) && help.Contains("TTFT") &&
        help.Contains("Conversation Anchor") && help.Contains("F10") && !help.Contains("Help."), help);
    var empty = Screen(ScreenTypeEnum.Statistics);
    Check(empty.Contains("—") && empty.Contains(language["Statistics.Title"]), empty);
    Check(Screen(ScreenTypeEnum.Sessions).Contains(language["Sessions.Title"]), "Sessions route");
    var sample = metrics.BeginRequest(new SessionResolutionResult
    {
        SessionId = "sample", ResolutionMethod = SessionResolutionMethodEnum.Temporary
    });
    metrics.CompleteRequest(sample.Complete(200) with
    {
        InputTokens = 100, CachedTokens = 37, OutputTokens = 50,
        TTFTSeconds = 2, TokensPerSecond = 123, ToolCalls = 3
    });
    Add("sample", 429);
    var stats = Screen(ScreenTypeEnum.Statistics);
    var snapshot = metrics.GetStatistics();
    Check(snapshot.AverageTTFTSeconds == 2 && snapshot.AverageTokensPerSecond == 123 &&
        snapshot.RateLimitedRequests == 1 && stats.Contains("37%") && stats.Contains("123") &&
        !stats.Contains("Statistics.") && !stats.Contains("SessionMethod."), stats);
    Console.WriteLine($"Statistics + Help {locale} OK");
    metrics.ResetStatistics();
    Check(Frame(sessions.Render()).Contains(language["Sessions.Empty"]), "Empty");
    Add("alpha", 429);
    for (int i = 0; i < 7; i++) Add("beta", 200);
    Frame(sessions.Render());
    sessions.HandleAction(NavigateDown);
    Check(sessions.SelectedSessionId == "alpha", "Select");
    Add("alpha", 429);
    Frame(sessions.Render());
    Check(sessions.SelectedSessionId == "alpha", "Reorder");
    sessions.HandleAction(NavigateDown);
    sessions.HandleAction(Activate);
    var dashboard = host.Services.GetRequiredService<DashboardRenderer>();
    foreach (var width in new[] { 60, 80, 100, 120, 160 })
    {
        foreach (var screen in Enum.GetValues<ScreenTypeEnum>())
        {
            var view = screen == ScreenTypeEnum.Dashboard
                ? dashboard.Render(metrics.GetStatistics(), false, width)
                : renderer.Render(screen, metrics.GetStatistics(), false);
            var result = Frame(view, width);
            if (screen == ScreenTypeEnum.Dashboard)
                Check(result.Contains(language["Route.Direct"]) && result.Contains("127.0.0.1:39812/v1") &&
                    result.Contains(language["Route.Host.Missing"]), result);
            Check(!string.IsNullOrWhiteSpace(result), $"Empty {screen} at width {width}");
            foreach (var line in result.Split('\n'))
            {
                var length = line.TrimEnd().Length;
                if (length > width)
                    throw new InvalidOperationException(
                        $"{locale} {screen}: {length} > {width}: {System.Text.Json.JsonSerializer.Serialize(line)}");
            }
            Check(!result.Contains(new string('Я', 25)), "Model length");
        }
    }
    var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions>>().Value;
    AdapterProfile Route(string path, RouteMode mode) => new(new ProfileSettings
    {
        Url = $"http://127.0.0.1:39812/{path}/v1", RouteMode = mode, UpstreamBaseUrl = "https://mock.invalid/",
        KeyEnvs = ["remote"], LocalKeyEnv = "local"
    }, "fixture-local", []);
    options.UseProfiles([Route("one", RouteMode.Direct), Route("two", RouteMode.AdapterHost), Route("three", RouteMode.Invalid)]);
    var mixed = Frame(dashboard.Render(metrics.GetStatistics(), false, 60), 60);
    Check(mixed.Contains(language["Route.Direct"]) && mixed.Contains(language["Route.AdapterHost"]) &&
        mixed.Contains("/one/v1") && mixed.Contains("/two/v1") && mixed.Contains(language.Format("Route.More", 1)) &&
        !mixed.Contains("fixture-local") && !mixed.Contains("mock.invalid"), mixed);
    Check(mixed.Contains(language["Route.Host.Missing"]), "Narrow view lost Host status");
    var wide = Frame(dashboard.Render(metrics.GetStatistics(), false, 100), 100);
    Check(wide.Contains(language["Route.SetupRequired"]) && wide.Contains("/two/v1"), wide);
    options.UseProfiles([]);
    var detail = Frame(sessions.Render());
    Check(detail.Contains("1–6/7") && !detail.Contains("429") && detail.Contains("Host") &&
        detail.Contains(language["Route.Column"]), detail);
    sessions.HandleAction(PageDown);
    Check(Frame(sessions.Render()).Contains("2–7/7"), "Scroll");
    metrics.ClearRequestHistory();
    Check(Frame(sessions.Render()).Contains("0/0"), "Clear history");
    metrics.ClearSessions();
    Check(Frame(sessions.Render()).Contains(language["Sessions.Expired"]), "Eviction");
    Check(sessions.HandleAction(Back) && !sessions.HandleAction(Back), "Back");
    Console.WriteLine($"Sessions {locale} OK");
}

var keys = new[] { ConsoleKey.UpArrow, ConsoleKey.DownArrow, ConsoleKey.LeftArrow,
    ConsoleKey.RightArrow, ConsoleKey.PageUp, ConsoleKey.PageDown, ConsoleKey.Enter,
    ConsoleKey.Spacebar, ConsoleKey.Escape, ConsoleKey.F1, ConsoleKey.F2, ConsoleKey.F3,
    ConsoleKey.F4, ConsoleKey.F5, ConsoleKey.F6, ConsoleKey.F7, ConsoleKey.F8,
    ConsoleKey.F9, ConsoleKey.F10, ConsoleKey.F12 };
var actions = new[] { NavigateUp, NavigateDown, NavigateLeft, NavigateRight, PageUp,
    PageDown, Activate, ToggleValue, Back, ShowHelp, ShowSettings, ShowSessions,
    ShowStatistics, ClearHistory, ToggleLanguage, TogglePause, ToggleDisplayMode,
    ResetSettings, ExitApplication, ShowConnection };
foreach (var (key, action) in keys.Zip(actions))
    Check(KeyboardHandler.MapKey(new ConsoleKeyInfo('\0', key, false, false, false)) == action, key.ToString());

var confirm = new ActionConfirmation();
foreach (var action in new[] { ClearHistory, ToggleDisplayMode, ResetSettings, ExitApplication })
{
    Check(confirm.Resolve(action) == None && confirm.Prompt != null, "Prompt");
    Check(confirm.Resolve(Back) == None && confirm.Prompt == null, "Cancel");
    Check(confirm.Resolve(action) == None && confirm.Resolve(Activate) == action, "Confirm");
}

var settings = host.Services.GetRequiredService<ConsoleSettingsService>();
Check(Path.GetDirectoryName(settings.SettingsPath) == temp.FullName, "Isolated settings");
try
{
    for (var i = 0; i < 15; i++) Add($"chat-{i}", 200);
    await settings.SaveAsync(settings.Current with
    {
        MaxRequestHistory = 10, MaxSessionHistory = 10, TimestampFormat = "yyyy-MM-dd HH:mm:ss"
    });
    Check(metrics.HistoryCount == 10 && metrics.GetSessions().Count == 10, "Live limits");
    var now = metrics.GetRecentRequests(1)[0].CompletedAt.LocalDateTime;
    var dashboard = host.Services.GetRequiredService<DashboardRenderer>();
    Check(Frame(dashboard.Render(metrics.GetStatistics(), false, 160), 160)
        .Contains(now.ToString(settings.Current.TimestampFormat)), "Live timestamp");
    Console.WriteLine("Widths, keyboard, confirmation and live settings OK");
}
finally
{
    File.Delete(settings.SettingsPath);
    File.Delete(settings.SharedPath);
    temp.Delete();
}
