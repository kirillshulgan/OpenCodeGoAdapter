using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Metrics;
using Spectre.Console;
using Spectre.Console.Rendering;
using System.Globalization;

namespace OpenCodeGoAdapter.UI;

public sealed class DashboardRenderer
{
    private readonly LogBuffer _buffer;
    private readonly RequestLogFormatter _formatter;
    private readonly MetricsCollector _metrics;
    private readonly ConsoleSettingsService _settings;
    private readonly LocalizationService _localization;
    private readonly RouteOverview _routes;

    public DashboardRenderer(
        MetricsCollector metrics,
        ConsoleSettingsService settings,
        LocalizationService localization,
        LogBuffer buffer,
        RequestLogFormatter formatter,
        RouteOverview routes)
    {
        _routes = routes;
        _buffer = buffer;
        _formatter = formatter;
        _metrics = metrics;
        _settings = settings;
        _localization = localization;
    }

    public IRenderable Render(
        ApplicationStatistics statistics,
        bool isPaused, int? width = null)
    {
        var summary = new Grid();

        summary.AddColumns(4);

        AddSummaryRow(
            summary,
            "Dashboard.Uptime",
            FormatUptime(statistics.Uptime),
            "Dashboard.Active",
            statistics.ActiveRequests.ToString());

        AddSummaryRow(
            summary,
            "Dashboard.TotalRequests",
            statistics.TotalRequests.ToString(),
            "Dashboard.Sessions",
            statistics.TrackedSessions.ToString());

        AddSummaryRow(
            summary,
            "Dashboard.Successful",
            statistics.SuccessfulRequests.ToString(),
            "Dashboard.Errors",
            statistics.FailedRequests.ToString());

        var requests = _metrics.GetRecentRequests(8);

        var enabledMetrics = _settings.Current.Metrics;
        var latest = requests.FirstOrDefault();

        IRenderable performanceLine = Text.Empty;

        if (latest is not null)
        {
            var values = new List<string>();

            if (enabledMetrics.TTFT)
            {
                values.Add(
                    latest.TTFTSeconds is double ttft
                        ? $"TTFT {ttft:F2} {_localization["Statistics.Seconds"]}"
                        : "TTFT —");
            }

            if (enabledMetrics.TokensPerSecond)
            {
                values.Add(
                    latest.TokensPerSecond is double speed
                        ? $"{speed:F1} {_localization["Statistics.SpeedUnit"]}"
                        : $"— {_localization["Statistics.SpeedUnit"]}");
            }

            if (enabledMetrics.CachedTokens)
            {
                values.Add(
                    $"{_localization["Dashboard.Cache"]} {latest.CachedTokens?.ToString("N0") ?? "—"}");
            }

            if (enabledMetrics.ToolCalls)
            {
                values.Add(
                    $"{_localization["Metrics.ToolCalls"]} {latest.ToolCalls?.ToString() ?? "—"}");
            }

            if (values.Count > 0)
            {
                performanceLine = new Markup(
                    $"[grey]{string.Join("  |  ", values)}[/]");
            }
        }

        var columns = width ?? GetConsoleWidth();
        var table = BuildRequestsTable(requests, columns);
        var routes = _routes.Capture(2);
        var lines = new List<string>();
        foreach (var endpoint in routes.Endpoints)
        {
            var line = $"{endpoint.Label} · {endpoint.Url}";
            // Keep the identifying path visible on narrow terminals. The Host state has its own row.
            if (line.Length > columns && endpoint.Mode == RouteMode.AdapterHost)
                line = $"{_localization["Route.AdapterHost"]} · {endpoint.Url}";
            lines.Add(line.Length > columns ? line[..Math.Max(0, columns - 1)] + "…" : line);
        }
        if (routes.Total > routes.Endpoints.Count)
            lines.Add(_localization.Format("Route.More", routes.Total - routes.Endpoints.Count));
        lines.Add(routes.Host);

        var status = isPaused
            ? $"[yellow]{_localization["Dashboard.Paused"]}[/]"
            : $"[green]{_localization["Dashboard.Running"]}[/]";

        return new Rows(
            new Markup(
                $"OpenCode Go Adapter [grey]v{AdapterVersion.Value}[/]  {status}"),
            new Text(""),
            summary,
            new Text(string.Join("\n", lines)),
            table,
            _buffer.LastError is { } error
                ? new Text($"{_localization["Logging.LastError"]} · {_formatter.FormatLine(error, _settings.Current)}",
                    new Style(Color.Red))
                : Text.Empty,
            performanceLine,
            new Text(""),
            new Text(_localization["Dashboard.Keys"]));
    }

    private void AddSummaryRow(
        Grid grid,
        string firstKey,
        string firstValue,
        string secondKey,
        string secondValue)
    {
        grid.AddRow(
            new Markup($"[grey]{_localization[firstKey]}[/]"),
            new Text(firstValue),
            new Markup($"[grey]{_localization[secondKey]}[/]"),
            new Text(secondValue));
    }

    private static string ShortId(string sessionId)
    {
        return sessionId.Length <= 8
            ? sessionId
            : sessionId[..8];
    }

    private string FormatInitiator(string? initiator)
    {
        return initiator?.ToLowerInvariant() switch
        {
            "user" => "USER",
            "agent" => "AGENT",
            _ => _localization["Dashboard.Other"]
        };
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        return $"{(int)uptime.TotalHours:00}:" +
               $"{uptime.Minutes:00}:" +
               $"{uptime.Seconds:00}";
    }

    private IRenderable BuildRequestsTable(
        IReadOnlyList<RequestMetricsSnapshot> requests, int width)
    {
        var options = _settings.Current.Metrics;


        var showInitiator =
            options.Initiator && width >= 80;

        var showDuration =
            options.Duration && width >= 85;

        var showSession =
            options.SessionId && width >= 100;

        var showModel =
            options.Model && width >= 110;

        var showTokens =
            (options.InputTokens || options.OutputTokens) &&
            width >= 125;

        var headers = new List<string>
    {
        _localization["Dashboard.Time"]
    };

        if (showSession)
        {
            headers.Add(_localization["Dashboard.Session"]);
        }

        if (showInitiator)
        {
            headers.Add(_localization["Dashboard.Type"]);
        }

        if (showModel)
        {
            headers.Add(_localization["Dashboard.Model"]);
        }

        headers.Add(_localization["Route.Column"]);
        headers.Add("HTTP");

        if (showDuration)
        {
            headers.Add(_localization["Dashboard.Duration"]);
        }

        if (showTokens)
        {
            headers.Add(_localization["Dashboard.Tokens"]);
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .Expand();

        foreach (var header in headers)
        {
            table.AddColumn(header);
        }

        foreach (var request in requests)
        {
            var cells = new List<IRenderable>
        {
            new Text(request.CompletedAt.ToLocalTime()
                .ToString(_settings.Current.TimestampFormat, CultureInfo.InvariantCulture))
        };

            if (showSession)
            {
                cells.Add(new Text(ShortId(request.SessionId)));
            }

            if (showInitiator)
            {
                cells.Add(new Text(
                    FormatInitiator(request.Initiator)));
            }

            if (showModel)
            {
                cells.Add(new Text(DisplayText.Model(request.Model)));
            }

            cells.Add(new Text(request.Route is { } route ? _localization["Route.Short." + route] : "—"));
            cells.Add(new Text(request.StatusCode?.ToString() ?? "—"));

            if (showDuration)
            {
                cells.Add(new Text(
                    $"{request.DurationSeconds:F2} {_localization["Statistics.Seconds"]}"));
            }

            if (showTokens)
            {
                cells.Add(new Text(
                    FormatTokens(request, options)));
            }

            table.AddRow(cells.ToArray());
        }

        if (requests.Count == 0)
        {
            var cells = new List<IRenderable>
        {
            new Markup(
                $"[grey]{_localization["Dashboard.NoRequests"]}[/]")
        };

            for (var index = 1; index < headers.Count; index++)
            {
                cells.Add(Text.Empty);
            }

            table.AddRow(cells.ToArray());
        }

        return table;
    }

    private static string FormatTokens(
        RequestMetricsSnapshot request,
        MetricsOptions options)
    {
        var values = new List<string>();

        if (options.InputTokens)
        {
            values.Add(
                $"↑{request.InputTokens?.ToString("N0") ?? "—"}");
        }

        if (options.OutputTokens)
        {
            values.Add(
                $"↓{request.OutputTokens?.ToString("N0") ?? "—"}");
        }

        return values.Count > 0
            ? string.Join(" ", values)
            : "—";
    }

    private static int GetConsoleWidth()
    {
        try
        {
            return Math.Max(40, Console.WindowWidth);
        }
        catch (Exception ex) when (
            ex is IOException
            or ArgumentOutOfRangeException
            or PlatformNotSupportedException)
        {
            return 120;
        }
    }
}
