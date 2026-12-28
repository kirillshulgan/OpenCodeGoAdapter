using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.UI;

namespace OpenCodeGoAdapter.Logging;

/// <summary>
/// Фоновый обработчик очереди сообщений консоли.
/// </summary>
public sealed class ConsoleLogWriter : BackgroundService
{
    private readonly AdapterLogger.Subscription _subscription;

    private readonly RequestLogFormatter _formatter;

    private readonly ConsoleSettingsService _settingsService;

    private readonly ConsoleUiState _uiState;

    public ConsoleLogWriter(
        AdapterLogger logger,
        RequestLogFormatter formatter,
        ConsoleSettingsService settingsService,
        ConsoleUiState uiState)
    {
        _subscription = logger.Subscribe();
        uiState.DashboardChanged += PauseOutput;
        PauseOutput(uiState.IsDashboardActive);
        _formatter = formatter;
        _settingsService = settingsService;
        _uiState = uiState;
    }

    private void PauseOutput(bool active) => _subscription.Paused = active;

    public override void Dispose()
    {
        _uiState.DashboardChanged -= PauseOutput;
        _subscription.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var entry in _subscription.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    _uiState.WriteWhenInactive(() => WriteEntry(entry));
                }
                catch (IOException)
                {
                    // Недоступный терминал не должен
                    // останавливать HTTP-сервер.
                }
                catch (InvalidOperationException)
                {
                    // Консоль может отсутствовать
                    // при фоновом запуске.
                }
                catch (FormatException)
                {
                    // Ошибка отображения отдельной записи
                    // не должна останавливать очередь.
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Штатное завершение фонового сервиса.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription.Dispose();

        // Даём обработчику возможность вывести
        // оставшиеся записи перед остановкой.
        try
        {
            if (ExecuteTask is not null)
            {
                await ExecuteTask.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Истёк срок штатного завершения.
        }
        finally
        {
            await base.StopAsync(cancellationToken);
        }
    }

    private void WriteEntry(AdapterLogEntry entry)
    {
        var settings = _settingsService.Current;

        if (!settings.LogMode.IsEnabled(entry.Level))
            return;

        var timestamp = RequestLogFormatter.FormatTimestamp(entry, settings);

        var level = RequestLogFormatter.GetLevelName(entry.Level);

        var message = _formatter.FormatMessage(entry, settings);

        if (string.IsNullOrWhiteSpace(message))
            return;

        var useColors = settings.UseColors
            && !Console.IsOutputRedirected
            && Environment.GetEnvironmentVariable(
                "NO_COLOR") is null
            && !string.Equals(
                Environment.GetEnvironmentVariable("TERM"),
                "dumb",
                StringComparison.OrdinalIgnoreCase);

        if (!useColors)
        {
            Console.WriteLine(
                $"{timestamp} [{level}] {message}");

            return;
        }

        const string reset = "\x1b[0m";

        const string timeColor = "\x1b[90m";

        var levelColor = GetLevelColor(entry.Level);

        var output = $"{timeColor}{timestamp}{reset} " +
            $"{levelColor}[{level}]{reset} " +
            $"{message}";

        Console.WriteLine(output);
    }

    private static string GetLevelColor(LogLevel level)
    {
        return level switch
        {
            LogLevel.Trace => "\x1b[90m",

            LogLevel.Debug => "\x1b[36m",

            LogLevel.Information => "\x1b[32m",

            LogLevel.Warning => "\x1b[33m",

            LogLevel.Error => "\x1b[31m",

            LogLevel.Critical => "\x1b[97;41m",

            _ => "\x1b[0m"
        };
    }
}
