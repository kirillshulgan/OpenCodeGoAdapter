using OpenCodeGoAdapter.Localization;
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
    private readonly ConnectionScreen _connection;
    private readonly ProfileScreen _profiles;
    private readonly string _listenUrl;

    private readonly ActionConfirmation _confirmation = new();
    private readonly LocalizationService _language;
    private string? _notice;
    private long _noticeUntil;
    private string? _previousFrame;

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
        SessionsScreen sessionsScreen,
        LocalizationService language,
        ConnectionScreen connection,
        ProfileScreen profiles,
        Microsoft.Extensions.Options.IOptions<OpenCodeAdapterOptions> options)
    {
        _lifetime = lifetime;
        _settingsService = settingsService;
        _metricsCollector = metricsCollector;
        _renderer = renderer;
        _keyboardHandler = keyboardHandler;
        _uiState = uiState;
        _settingsScreen = settingsScreen;
        _sessionsScreen = sessionsScreen;
        _language = language;
        _connection = connection;
        _profiles = profiles;
        _listenUrl = options.Value.ListenUrl;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        try
        {
            await RunDashboardAsync(stoppingToken);
        }
        finally
        {
            Deactivate();
        }
    }

    private async Task RunDashboardAsync(CancellationToken stoppingToken)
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
                    !Console.IsOutputRedirected &&
                    AnsiConsole.Profile.Capabilities.Ansi;

                if (!shouldBeActive)
                {
                    Deactivate();
                    if (!Console.IsInputRedirected && !Console.IsOutputRedirected &&
                        _keyboardHandler.TryReadAction(out var consoleAction) &&
                        consoleAction == ConsoleInputAction.ShowConnection &&
                        await OpenConnectionAsync(stoppingToken))
                        return;
                    await Task.Delay(
                        Math.Max(100, settings.RefreshIntervalMs),
                        stoppingToken);
                    continue;
                }

                if (!_isActive)
                {
                    Activate();
                }

                var handled = false;
                while (_keyboardHandler.TryReadAction(
                           out var action))
                {
                    handled = true;
                    if (await HandleActionAsync(
                            action,
                            stoppingToken))
                    {
                        return;
                    }
                }

                if (_settingsService.Current.DisplayMode != DisplayModeEnum.Dashboard)
                    continue;

                if (!_isPaused || handled || (_notice != null && Environment.TickCount64 >= _noticeUntil))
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
    }

    private async Task<bool> OpenConnectionAsync(CancellationToken token, bool editProfiles = false)
    {
        var dashboard = _isActive;
        _uiState.SetDashboardActive(true);
        try
        {
            if (editProfiles || _profiles.Active)
            {
                await _profiles.ShowAsync(editProfiles, token);
                return false;
            }
            if (await _connection.ShowAsync(false, _listenUrl, token))
                return false;

            _lifetime.StopApplication();
            return true;
        }
        finally
        {
            _previousFrame = null;
            try { Console.Clear(); }
            finally { _uiState.SetDashboardActive(dashboard); }
        }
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
        _previousFrame = null;

        try
        {
            Console.CursorVisible = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                   or IOException)
        {
            // Console is already closed or redirected.
        }
        finally
        {
            _uiState.SetDashboardActive(false);
        }
    }

    private void Render()
    {
        var statistics = _metricsCollector.GetStatistics();
        var frame = _renderer.Render(
            _currentScreen,
            statistics,
            _isPaused);

        if (Environment.TickCount64 >= _noticeUntil)
            _notice = null;

        if (_confirmation.Prompt is { } prompt)
            frame = new Rows(new Text(_language[prompt]),
                new Text($"Enter — {_language["Common.Confirm"]}   Esc — {_language["Common.Cancel"]}"));
        else if (_notice != null)
            frame = new Rows(new Text(_language[_notice]), frame);

        var width = Math.Max(1, Console.WindowWidth - 1);
        var height = Math.Max(1, Console.WindowHeight - 1);
        using var buffer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(buffer),
            Ansi = _settingsService.Current.UseColors ? AnsiSupport.Yes : AnsiSupport.No
        });
        console.Profile.Width = width;
        console.Write(frame);
        var lines = buffer.ToString().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var output = "\u001b[H" + string.Join("\u001b[K\r\n", lines.Take(height)) + "\u001b[J";
        if (output != _previousFrame)
        {
            Console.Write(output);
            _previousFrame = output;
        }
    }

    private void Notify(string key)
    {
        _notice = key;
        _noticeUntil = Environment.TickCount64 + 3000;
    }

    private async Task<bool> HandleActionAsync(
        ConsoleInputAction action,
        CancellationToken cancellationToken)
    {
        _notice = null;
        if (_confirmation.Prompt == null && _currentScreen == ScreenTypeEnum.Settings &&
            _settingsScreen.ChangesDisplayMode(action))
            action = ConsoleInputAction.ToggleDisplayMode;

        action = _confirmation.Resolve(action);
        if (action == ConsoleInputAction.None)
            return false;

        if (action == ConsoleInputAction.ShowProfiles && _currentScreen == ScreenTypeEnum.Settings)
            return await OpenConnectionAsync(cancellationToken, true);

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
            case ConsoleInputAction.ShowConnection:
                return await OpenConnectionAsync(cancellationToken);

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
                Notify("Dashboard.Cleared");
                break;

            case ConsoleInputAction.ResetSettings:
                try
                {
                    await _settingsService.ResetAsync(cancellationToken);
                    Notify("Configuration.Reset");
                    _currentScreen = ScreenTypeEnum.Dashboard;
                    _isPaused = false;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    Notify("Settings.SaveFailed");
                }

                break;

            case ConsoleInputAction.ExitApplication:
                _lifetime.StopApplication();
                return true;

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
            Notify("Settings.Saved");
        }
        catch (Exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            Notify("Settings.SaveFailed");
        }
    }
}
