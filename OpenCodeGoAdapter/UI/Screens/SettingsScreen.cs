using Microsoft.AspNetCore.Razor.TagHelpers;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Configuration.Enum;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenCodeGoAdapter.UI.Screens;

public sealed class SettingsScreen
{
    private sealed record SettingRow(string Label, string Value);

    private static readonly LogModeEnum[] LogModes =
    {
        LogModeEnum.Normal,
        LogModeEnum.Quiet,
        LogModeEnum.Silent,
        LogModeEnum.Debug
    };

    private readonly ConsoleSettingsService _settings;
    private readonly LocalizationService _localization;
    private readonly AdapterLogger _logger;

    private int _selectedIndex;
    private int _scrollOffset;
    private bool _saveFailed;

    public SettingsScreen(
        ConsoleSettingsService settings,
        LocalizationService localization,
        AdapterLogger logger)
    {
        _settings = settings;
        _localization = localization;
        _logger = logger;
    }

    public IRenderable Render()
    {
        var rows = GetRows();
        var visibleCount = Math.Min(14, rows.Count);

        if (_selectedIndex >= rows.Count)
        {
            _selectedIndex = rows.Count - 1;
        }

        if (_selectedIndex < _scrollOffset)
        {
            _scrollOffset = _selectedIndex;
        }

        if (_selectedIndex >= _scrollOffset + visibleCount)
        {
            _scrollOffset =
                _selectedIndex - visibleCount + 1;
        }

        var grid = new Grid();
        grid.AddColumns(3);

        for (var index = _scrollOffset;
             index < Math.Min(rows.Count, _scrollOffset + visibleCount);
             index++)
        {
            var row = rows[index];
            var selected = index == _selectedIndex;
            var marker = selected ? "[yellow]>[/]" : " ";
            var style = selected ? "yellow" : "default";

            grid.AddRow(
                new Markup(marker),
                new Markup(
                    $"[{style}]{Markup.Escape(row.Label)}[/]"),
                new Markup(
                    $"[{style}]{Markup.Escape(row.Value)}[/]"));
        }

        var content = new List<IRenderable>
        {
            new Markup(
                $"[bold]{_localization["Settings.Title"]}[/]"),
            new Text(""),
            grid,
            new Text(""),
            new Markup(
                $"[grey]{_selectedIndex + 1}/{rows.Count}  " +
                $"{_localization["Settings.EditHint"]}[/]")
        };

        if (_saveFailed)
        {
            content.Add(new Markup(
                $"[red]{_localization["Settings.SaveFailed"]}[/]"));
        }

        return new Rows(content.ToArray());
    }

    private List<SettingRow> GetRows()
    {
        var settings = _settings.Current;
        var metrics = settings.Metrics;

        var rows = new List<SettingRow>
        {
            new(
                _localization["Settings.Language"],
                settings.Language.ToUpperInvariant()),

            new(
                _localization["Settings.LogMode"],
                _localization[$"LogMode.{settings.LogMode}"]),

            new(
                _localization["Settings.DisplayMode"],
                _localization[$"DisplayMode.{settings.DisplayMode}"])
        };

        void AddMetric(string name, bool enabled)
        {
            rows.Add(new SettingRow(
                _localization[$"Metrics.{name}"],
                _localization[
                    enabled ? "Common.Enabled" : "Common.Disabled"]));
        }

        AddMetric(nameof(metrics.Model), metrics.Model);
        AddMetric(nameof(metrics.TTFT), metrics.TTFT);
        AddMetric(nameof(metrics.Duration), metrics.Duration);
        AddMetric(nameof(metrics.InputTokens), metrics.InputTokens);
        AddMetric(nameof(metrics.OutputTokens), metrics.OutputTokens);
        AddMetric(nameof(metrics.CachedTokens), metrics.CachedTokens);
        AddMetric(nameof(metrics.TokensPerSecond), metrics.TokensPerSecond);
        AddMetric(nameof(metrics.ToolCalls), metrics.ToolCalls);
        AddMetric(nameof(metrics.SessionId), metrics.SessionId);
        AddMetric(nameof(metrics.Initiator), metrics.Initiator);

        rows.Add(new SettingRow(
    _localization["Settings.UseColors"],
    FormatEnabled(settings.UseColors)));

        var diagnostics = settings.Diagnostics;

        void AddDiagnostic(string name, bool enabled)
        {
            rows.Add(new SettingRow(
                _localization[$"Diagnostics.{name}"],
                FormatEnabled(enabled)));
        }

        AddDiagnostic(
            nameof(diagnostics.ShowModelRequests),
            diagnostics.ShowModelRequests);

        AddDiagnostic(
            nameof(diagnostics.ShowHealthChecks),
            diagnostics.ShowHealthChecks);

        AddDiagnostic(
            nameof(diagnostics.ShowInteractionId),
            diagnostics.ShowInteractionId);

        AddDiagnostic(
            nameof(diagnostics.ShowFullSessionId),
            diagnostics.ShowFullSessionId);

        AddDiagnostic(
            nameof(diagnostics.ShowResponseSize),
            diagnostics.ShowResponseSize);

        AddDiagnostic(
            nameof(diagnostics.ShowRequestPath),
            diagnostics.ShowRequestPath);

        AddDiagnostic(
            nameof(diagnostics.ShowResponseHeadersTime),
            diagnostics.ShowResponseHeadersTime);

        AddDiagnostic(
            nameof(diagnostics.ShowSessionResolutionMethod),
            diagnostics.ShowSessionResolutionMethod);

        rows.Add(new SettingRow(
            _localization["Settings.RefreshInterval"],
            $"{settings.RefreshIntervalMs} ms"));

        rows.Add(new SettingRow(
            _localization["Settings.TimestampFormat"],
            settings.TimestampFormat));

        rows.Add(new SettingRow(
            _localization["Settings.MaxLogEntries"],
            settings.MaxLogEntries.ToString()));

        rows.Add(new SettingRow(
            _localization["Settings.MaxRequestHistory"],
            settings.MaxRequestHistory.ToString()));

        rows.Add(new SettingRow(
            _localization["Settings.MaxSessionHistory"],
            settings.MaxSessionHistory.ToString()));

        return rows;
    }

    public async Task<bool> HandleActionAsync(
        ConsoleInputAction action,
        CancellationToken cancellationToken)
    {
        switch (action)
        {
            case ConsoleInputAction.NavigateUp:
                _selectedIndex =
                    (_selectedIndex + GetRows().Count - 1) %
                    GetRows().Count;
                return true;

            case ConsoleInputAction.NavigateDown:
                _selectedIndex =
                    (_selectedIndex + 1) % GetRows().Count;
                return true;

            case ConsoleInputAction.PageUp:
                _selectedIndex = Math.Max(0, _selectedIndex - 14);
                return true;

            case ConsoleInputAction.PageDown:
                _selectedIndex = Math.Min(
                    GetRows().Count - 1,
                    _selectedIndex + 14);
                return true;

            case ConsoleInputAction.NavigateLeft:
                await ChangeAsync(-1, cancellationToken);
                return true;

            case ConsoleInputAction.NavigateRight:
            case ConsoleInputAction.Activate:
            case ConsoleInputAction.ToggleValue:
                await ChangeAsync(1, cancellationToken);
                return true;

            default:
                return false;
        }
    }

    private async Task ChangeAsync(
        int direction,
        CancellationToken cancellationToken)
    {
        var settings = _settings.Current;

        var metrics = settings.Metrics;

        var diagnostics = settings.Diagnostics;

        var updated = _selectedIndex switch
        {
            0 => settings with
            {
                Language = settings.Language == "ru" ? "en" : "ru"
            },

            1 => settings with
            {
                LogMode = GetNextLogMode(settings.LogMode, direction)
            },

            2 => settings with
            {
                DisplayMode =
                    settings.DisplayMode == DisplayModeEnum.Dashboard
                        ? DisplayModeEnum.Console
                        : DisplayModeEnum.Dashboard
            },

            3 => settings with { Metrics = metrics with { Model = !metrics.Model } },
            4 => settings with { Metrics = metrics with { TTFT = !metrics.TTFT } },
            5 => settings with { Metrics = metrics with { Duration = !metrics.Duration } },
            6 => settings with { Metrics = metrics with { InputTokens = !metrics.InputTokens } },
            7 => settings with { Metrics = metrics with { OutputTokens = !metrics.OutputTokens } },
            8 => settings with { Metrics = metrics with { CachedTokens = !metrics.CachedTokens } },
            9 => settings with { Metrics = metrics with { TokensPerSecond = !metrics.TokensPerSecond } },
            10 => settings with { Metrics = metrics with { ToolCalls = !metrics.ToolCalls } },
            11 => settings with { Metrics = metrics with { SessionId = !metrics.SessionId } },
            12 => settings with { Metrics = metrics with { Initiator = !metrics.Initiator } },

            13 => settings with { UseColors = !settings.UseColors },

            14 => settings with { Diagnostics = diagnostics with { ShowModelRequests = !diagnostics.ShowModelRequests } },
            15 => settings with { Diagnostics = diagnostics with { ShowHealthChecks = !diagnostics.ShowHealthChecks } },
            16 => settings with { Diagnostics = diagnostics with { ShowInteractionId = !diagnostics.ShowInteractionId } },
            17 => settings with { Diagnostics = diagnostics with { ShowFullSessionId = !diagnostics.ShowFullSessionId } },
            18 => settings with { Diagnostics = diagnostics with { ShowResponseSize = !diagnostics.ShowResponseSize } },
            19 => settings with { Diagnostics = diagnostics with { ShowRequestPath = !diagnostics.ShowRequestPath } },
            20 => settings with { Diagnostics = diagnostics with { ShowResponseHeadersTime = !diagnostics.ShowResponseHeadersTime } },
            21 => settings with { Diagnostics = diagnostics with { ShowSessionResolutionMethod = !diagnostics.ShowSessionResolutionMethod } },

            22 => settings with { RefreshIntervalMs = Math.Clamp(settings.RefreshIntervalMs + direction * 100, 100, 5000) },
            23 => settings with { TimestampFormat = GetNextTimestampFormat(settings.TimestampFormat, direction) },
            24 => settings with { MaxLogEntries = Math.Clamp(settings.MaxLogEntries + direction * 10, 10, 10000) },
            25 => settings with { MaxRequestHistory = Math.Clamp(settings.MaxRequestHistory + direction * 10, 10, 10000) },
            26 => settings with { MaxSessionHistory = Math.Clamp(settings.MaxSessionHistory + direction * 50, 10, 10000) },

            _ => settings
        };

        try
        {
            await _settings.SaveAsync(
                updated,
                cancellationToken);

            _saveFailed = false;
        }
        catch (Exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            _saveFailed = true;

            _logger.Warning("Settings.SaveFailed");
        }
    }

    private static LogModeEnum GetNextLogMode(
        LogModeEnum current,
        int direction)
    {
        var index = Math.Max(
            0,
            Array.IndexOf(LogModes, current));

        return LogModes[
            (index + direction + LogModes.Length) %
            LogModes.Length];
    }

    private string FormatEnabled(bool enabled)
    {
        return _localization[
            enabled ? "Common.Enabled" : "Common.Disabled"];
    }

    private static string GetNextTimestampFormat(
    string current,
    int direction)
    {
        string[] formats =
        {
        "HH:mm:ss",
        "HH:mm:ss.fff",
        "yyyy-MM-dd HH:mm:ss"
    };

        var index = Array.IndexOf(formats, current);

        if (index < 0)
        {
            index = 0;
        }

        return formats[
            (index + direction + formats.Length) %
            formats.Length];
    }
}