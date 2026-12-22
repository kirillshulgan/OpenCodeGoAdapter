using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Configuration.Enum;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.UI.Screens;
using Spectre.Console;

namespace OpenCodeGoAdapter.UI;

public sealed class ConsoleHostedService : BackgroundService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ConsoleSettingsService _settingsService;
    private readonly MetricsCollector _metricsCollector;
    private readonly ConsoleRenderer _renderer;
    private readonly KeyboardHandler _keyboardHandler;
    private readonly ConsoleUiState _uiState;
    private readonly SettingsScreen _settingsScreen;
    private readonly SessionsScreen _sessionsScreen;

    private ScreenTypeEnum _currentScreen = ScreenTypeEnum.Dashboard;
    private bool _isPaused;
    private bool _isActive;
    private bool _uiDisabled;

    public ConsoleHostedService(
        IHostApplicationLifetime lifetime,
        ConsoleSettingsService settingsService,
        MetricsCollector metricsCollector,
        ConsoleRenderer renderer,
        KeyboardHandler keyboardHandler,
        ConsoleUiState uiState,
        SettingsScreen settingsScreen,
        SessionsScreen sessionsScreen)
    {
        _lifetime = lifetime;
        _settingsService = settingsService;
        _metricsCollector = metricsCollector;
        _renderer = renderer;
        _keyboardHandler = keyboardHandler;
        _uiState = uiState;
        _settingsScreen = settingsScreen;
        _sessionsScreen = sessionsScreen;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested &&
               !_uiDisabled)
        {
            try
            {
                var settings = _settingsService.Current;

                var shouldBeActive =
                    settings.DisplayMode == DisplayModeEnum.Dashboard &&
                    !Console.IsInputRedirected &&
                    !Console.IsOutputRedirected;

                if (!shouldBeActive)
                {
                    Deactivate();
                    await Task.Delay(
                        Math.Max(100, settings.RefreshIntervalMs),
                        stoppingToken);
                    continue;
                }

                if (!_isActive)
                {
                    Activate();
                }

                while (_keyboardHandler.TryReadAction(
                           out var action))
                {
                    if (await HandleActionAsync(
                            action,
                            stoppingToken))
                    {
                        return;
                    }
                }

                if (!_isPaused)
                {
                    Render();
                }

                await Task.Delay(
                    Math.Max(100, settings.RefreshIntervalMs),
                    stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                                       or IOException
                                       or ArgumentException)
            {
                // Console UI is unavailable; fall back to
                // the regular ConsoleLogWriter output.
                _uiDisabled = true;
                Deactivate();
            }
        }

        Deactivate();
    }

    public override async Task StopAsync(
        CancellationToken cancellationToken)
    {
        Deactivate();
        await base.StopAsync(cancellationToken);
    }

    private void Activate()
    {
        _uiState.SetDashboardActive(true);
        _isActive = true;

        try
        {
            Console.CursorVisible = false;
            Console.Clear();
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                   or IOException)
        {
            _uiDisabled = true;
            Deactivate();
        }
    }

    private void Deactivate()
    {
        if (!_isActive)
        {
            return;
        }

        _isActive = false;
        _uiState.SetDashboardActive(false);

        try
        {
            Console.CursorVisible = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                   or IOException)
        {
            // Console is already closed or redirected.
        }
    }

    private void Render()
    {
        var statistics = _metricsCollector.GetStatistics();
        var frame = _renderer.Render(
            _currentScreen,
            statistics,
            _isPaused);

        // Перемещаем курсор в начало и перерисовываем кадр.
        // Полная очистка выполняется только при активации Dashboard.
        AnsiConsole.Write(new ControlCode("\u001b[H"));
        AnsiConsole.Write(frame);

        // Удаляем возможные остатки предыдущего, более длинного кадра.
        AnsiConsole.Write(new ControlCode("\u001b[0J"));
    }

    private async Task<bool> HandleActionAsync(
        ConsoleInputAction action,
        CancellationToken cancellationToken)
    {
        if (_currentScreen == ScreenTypeEnum.Settings &&
            await _settingsScreen.HandleActionAsync(
                action,
                cancellationToken))
        {
            return false;
        }

        if (_currentScreen == ScreenTypeEnum.Sessions &&
            _sessionsScreen.HandleAction(action))
        {
            return false;
        }

        switch (action)
        {
            case ConsoleInputAction.ShowHelp:
                _currentScreen = ScreenTypeEnum.Help;
                break;

            case ConsoleInputAction.ShowSettings:
                _currentScreen = ScreenTypeEnum.Settings;
                break;

            case ConsoleInputAction.ShowSessions:
                _currentScreen = ScreenTypeEnum.Sessions;
                break;

            case ConsoleInputAction.ShowStatistics:
                _currentScreen = ScreenTypeEnum.Statistics;
                break;

            case ConsoleInputAction.Back:
                _currentScreen = ScreenTypeEnum.Dashboard;
                break;

            case ConsoleInputAction.TogglePause:
                _isPaused = !_isPaused;

                if (_isPaused)
                {
                    Render();
                }

                break;

            case ConsoleInputAction.ToggleLanguage:
                await SaveSettingsAsync(
                    settings => settings with
                    {
                        Language = settings.Language == "ru"
                            ? "en"
                            : "ru"
                    },
                    cancellationToken);
                break;

            case ConsoleInputAction.ToggleDisplayMode:
                await SaveSettingsAsync(
                    settings => settings with
                    {
                        DisplayMode =
                            settings.DisplayMode == DisplayModeEnum.Dashboard
                                ? DisplayModeEnum.Console
                                : DisplayModeEnum.Dashboard
                    },
                    cancellationToken);
                break;

            case ConsoleInputAction.ClearHistory:
                _metricsCollector.ClearRequestHistory();
                break;

            case ConsoleInputAction.ResetSettings:
                try
                {
                    await _settingsService.ResetAsync();
                    _currentScreen = ScreenTypeEnum.Dashboard;
                    _isPaused = false;
                }
                catch
                {
                    // Keep the current UI state.
                }

                break;

            case ConsoleInputAction.ExitApplication:
                _lifetime.StopApplication();
                return true;

            // Navigation and editing actions are handled
            // by concrete screens in the next stages.
            default:
                break;
        }

        return false;
    }

    private async Task SaveSettingsAsync(
        Func<ConsoleSettings, ConsoleSettings> update,
        CancellationToken cancellationToken)
    {
        try
        {
            await _settingsService.SaveAsync(
                update(_settingsService.Current),
                cancellationToken);
        }
        catch (Exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            // Keep the current UI state.
        }
    }
}