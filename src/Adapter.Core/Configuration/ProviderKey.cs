using System.Net.Http.Headers;

namespace OpenCodeGoAdapter.Configuration;

public sealed partial class ProviderKey(string secret)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Secret => secret;
    private readonly object _gate = new();
    private DateTimeOffset _until;
    private long _attempts, _limited, _input, _output, _errors;
    private int _active;

    public bool TryBegin(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_until > now || _quotaUntil > now) return false;
            _active++;
            _attempts++;
            return true;
        }
    }

    public void RateLimited(RetryConditionHeaderValue? retry, int fallbackSeconds, DateTimeOffset now)
    {
        var delay = retry?.Delta ?? TimeSpan.FromSeconds(fallbackSeconds);
        var until = retry?.Date ?? (delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay);
        lock (_gate)
        {
            _limited++;
            if (until > _until) _until = until;
        }
    }

    public void Finish(bool failed, long? input = null, long? output = null)
    {
        lock (_gate)
        {
            _active--;
            if (failed) _errors++;
            _input += input ?? 0;
            _output += output ?? 0;
        }
    }

    public KeyUsage Usage()
    {
        lock (_gate)
            return new(_attempts, _active, _limited, _errors, _input, _output,
                _until > _quotaUntil ? _until : _quotaUntil, _limits, _stale);
    }
}

public record KeyUsage(long Attempts, int Active, long RateLimited, long Errors,
    long InputTokens, long OutputTokens, DateTimeOffset AvailableAt, QuotaSnapshot? Quota, bool Stale);
