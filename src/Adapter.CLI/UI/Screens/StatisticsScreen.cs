using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Metrics;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenCodeGoAdapter.UI.Screens;

public sealed class StatisticsScreen(LocalizationService language, Configuration.AdapterProfile[]? profiles = null)
{
    public IRenderable Render(ApplicationStatistics s)
    {
        var grid = new Grid().AddColumn().AddColumn();
        void Add(string key, string value) =>
            grid.AddRow(new Text(language[key]), new Text(value, new Style(Color.Aqua)));

        static string Measure(double? value, string unit) =>
            value.HasValue ? $"{value:0.###}{(unit == "%" ? "" : " ")}{unit}" : "—";

        static string Count(long? value) => value?.ToString("N0") ?? "—";

        Add("Dashboard.Uptime", s.Uptime.ToString(@"d\.hh\:mm\:ss"));
        Add("Statistics.Load", $"{s.ActiveRequests} / {s.PeakActiveRequests}");
        Add("Dashboard.Sessions", Count(s.TrackedSessions));
        Add("Dashboard.TotalRequests", Count(s.TotalRequests));
        Add("Sessions.Outcomes", $"{s.SuccessfulRequests} / {s.FailedRequests} / {s.CancelledRequests} / {s.TimedOutRequests}");
        Add("Statistics.Limits", Count(s.RateLimitedRequests));
        Add("Metrics.InputTokens", Count(s.InputTokens));
        Add("Metrics.OutputTokens", Count(s.OutputTokens));
        Add("Metrics.CachedTokens", Count(s.CachedTokens));
        Add("Statistics.CacheRatio", Measure(s.CacheHitPercentage, "%"));
        Add("Metrics.ToolCalls", Count(s.ToolCalls));
        Add("Statistics.AverageDuration", Measure(s.AverageDurationSeconds, language["Statistics.Seconds"]));
        Add("Statistics.AverageTTFT", Measure(s.AverageTTFTSeconds, language["Statistics.Seconds"]));
        Add("Statistics.AverageSpeed", Measure(s.AverageTokensPerSecond, language["Statistics.SpeedUnit"]));
        Add("SessionMethod.ConversationAnchor", Count(s.ConversationAnchorRequests));
        Add("SessionMethod.InteractionFallback", Count(s.InteractionFallbackRequests));
        Add("SessionMethod.Temporary", Count(s.TemporarySessionRequests));
        if (profiles is { Length: > 0 })
        {
            grid.AddRow(new Text("OpenCode ID"), new Text(Count(s.OpenCodeRequests)));
            foreach (var profile in profiles.Where(p => p.Settings.Enabled))
                grid.AddRow(new Text(profile.Settings.Label), new Text(profile.Settings.Url));
        }

        return new Rows(new Rule(language["Statistics.Title"]), grid,
            new Text($"Esc  {language["Navigation.Back"]}"));
    }
}
