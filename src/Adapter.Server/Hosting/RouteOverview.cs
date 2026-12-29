using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Hosting;

public sealed record EndpointRoute(string Url, RouteMode Mode, string Label);
public sealed record RouteSummary(IReadOnlyList<EndpointRoute> Endpoints, int Total, string Counts, string Host);

/// <summary>Read-only view of the running endpoints. Never reads drafts, provider keys or response bodies.</summary>
public sealed class RouteOverview(IOptions<OpenCodeAdapterOptions> options, ConsoleSettingsService settings,
    HostConnectionService host, LocalizationService language)
{
    public string HostStatus => DescribeHost(host.Activity);

    private string DescribeHost(HostConnectionService.HostActivity activity)
    {
        var (configured, last) = activity;
        var status = host.ReadFailed ? "Unreadable" : !configured ? "Missing" : last == null ? "Unknown" :
            last.Status switch
            {
                HostCheckStatus.Success => "Responded",
                HostCheckStatus.Unreachable => "Unreachable",
                HostCheckStatus.Timeout => "Timeout",
                HostCheckStatus.Unauthorized => "Unauthorized",
                HostCheckStatus.Forbidden => "Forbidden",
                HostCheckStatus.Incompatible => "Incompatible",
                HostCheckStatus.HostError => "Error",
                _ => "Invalid"
            };
        var time = last == null ? "" : $" · {last.At.ToLocalTime():HH:mm:ss}";
        return $"AdapterHost: {language["Route.Host." + status]}{time}";
    }

    public RouteSummary Capture(int limit = 100)
    {
        var active = new List<EndpointRoute>();
        var activity = host.Activity;
        var value = options.Value;
        int direct = 0, remote = 0, blocked = 0;
        void Add(string url, RouteMode mode)
        {
            if (mode == RouteMode.Direct) direct++;
            else if (mode == RouteMode.AdapterHost) remote++;
            else blocked++;
            if (active.Count >= limit) return;
            var label = mode == RouteMode.AdapterHost && !activity.Configured
                ? language["Route.SetupRequired"] : language["Route." + mode];
            active.Add(new(url, mode, label));
        }
        if (value.Profiles.Length == 0) Add(value.ApiBaseUrl, settings.Current.PrimaryRouteMode);
        else
        {
            var profiles = value.Profiles;
            for (var i = 0; i < profiles.Length; i++)
            {
                var profile = Volatile.Read(ref profiles[i]).Settings;
                if (profile.Enabled) Add(profile.Url, profile.RouteMode);
            }
        }
        var counts = language.Format("Route.Counts", direct, remote);
        if (blocked > 0) counts += " · " + language.Format("Route.Blocked", blocked);
        return new(active, direct + remote + blocked, counts, DescribeHost(activity));
    }
}
