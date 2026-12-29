using System.Net.Http.Headers;
using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.Configuration;

public record LimitWindow(string Name, long Remaining, long? Total, string? Reset);
public record QuotaSnapshot(DateTimeOffset CheckedAt, string? Model, LimitWindow[] Windows);

public sealed partial class ProviderKey
{
    private QuotaSnapshot? _limits;
    private DateTimeOffset _quotaUntil, _lastCheck;
    private bool _stale;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    public TimeSpan? ObserveLimits(HttpResponseHeaders headers, string? model)
    {
        string? Read(string field) => headers.TryGetValues("x-ratelimit-" + field, out var values)
            ? values.FirstOrDefault() : null;
        var windows = new List<LimitWindow>();
        TimeSpan? exhausted = null;
        foreach (var unit in new[] { "requests", "tokens" })
        {
            if (!long.TryParse(Read("remaining-" + unit), out var remaining) || remaining < 0) continue;
            var reset = Read("reset-" + unit);
            if (reset is not null && (reset.Length > 40 || reset.Any(c => !"0123456789.dhms".Contains(c))))
                reset = null;
            if (remaining == 0 && reset != null && ParseReset(reset) is { } delay &&
                (exhausted == null || delay > exhausted))
                exhausted = delay;
            windows.Add(new(unit, remaining,
                long.TryParse(Read("limit-" + unit), out var total) && total >= 0 ? total : null, reset));
        }
        if (windows.Count == 0) return null;
        lock (_gate) _limits = new(DateTimeOffset.UtcNow, model, windows.ToArray());
        return exhausted;
    }

    // Only interpret explicit durations. Bare numbers can also be Unix timestamps.
    private static TimeSpan? ParseReset(string reset)
    {
        double seconds = 0;
        int consumed = 0;
        foreach (Match part in Regex.Matches(reset, @"([0-9]+(?:\.[0-9]+)?)(ms|[dhms])"))
        {
            if (part.Index != consumed) return null;
            consumed += part.Length;
            seconds += double.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture) *
                (part.Groups[2].Value switch { "ms" => 0.001, "m" => 60, "h" => 3600, "d" => 86400, _ => 1 });
        }
        return consumed == reset.Length && seconds is > 0 and <= 2678400 ? TimeSpan.FromSeconds(seconds) : null;
    }

    internal async Task RefreshGoAsync(ProviderRead? read, CancellationToken token)
    {
        await _refresh.WaitAsync(token);
        try
        {
            if (read == null)
            {
                // No network attempt: a newly configured route can be used immediately.
                lock (_gate) _stale = true;
                return;
            }
            var now = DateTimeOffset.UtcNow;
            if (now - _lastCheck < TimeSpan.FromMinutes(1)) return;
            _lastCheck = now;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await read(Secret, timeout.Token);
            response.EnsureSuccessStatusCode();
            const int maxBytes = 64 * 1024;
            if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException();
            await response.Content.LoadIntoBufferAsync(maxBytes, timeout.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (bytes.Length > maxBytes) throw new InvalidDataException();
            using var json = JsonDocument.Parse(bytes);
            timeout.Token.ThrowIfCancellationRequested();
            ApplyGo(json.RootElement, now);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or IOException or InvalidDataException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate) _stale = true;
        }
        finally { _refresh.Release(); }
    }

    public void ApplyGo(JsonElement root, DateTimeOffset now)
    {
        var usage = root.GetProperty("usage");
        var windows = new List<LimitWindow>();
        var until = DateTimeOffset.MinValue;
        foreach (var name in new[] { "rolling", "weekly", "monthly" })
        {
            var window = usage.GetProperty(name);
            var percent = window.GetProperty("percent").GetInt32();
            var reset = window.GetProperty("resetsAt").GetDateTimeOffset();
            var status = window.GetProperty("status").GetString();
            if (percent is < 0 or > 100 || status is not ("ok" or "rate-limited")) throw new JsonException();
            if (status == "rate-limited" && reset > until) until = reset;
            windows.Add(new(name, 100 - percent, 100, reset.ToString("O")));
        }
        lock (_gate)
        {
            _limits = new(now, null, windows.ToArray());
            _quotaUntil = until;
            _stale = false;
        }
    }
}
