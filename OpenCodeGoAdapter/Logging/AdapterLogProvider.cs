namespace OpenCodeGoAdapter.Logging;

/// <summary>Route host warnings and errors through the same filter and writer as adapter events.</summary>
public sealed class AdapterLogProvider(AdapterLogger target) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new HostLogger(target, categoryName);

    public void Dispose() { }

    private sealed class HostLogger(AdapterLogger target, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // Request summaries and lifetime messages already come from the adapter.
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning && target.IsEnabled(level);

        public void Log<TState>(LogLevel level, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level))
                return;

            // Never render framework state, scopes, URLs or exception messages.
            target.Log(level, "Logging.SystemEvent", category, eventId.Id, exception?.GetType().Name ?? "");
        }
    }
}
