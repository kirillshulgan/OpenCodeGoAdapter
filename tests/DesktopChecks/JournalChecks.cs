using System.IO;
using System.Text.Json;
using Adapter.Desktop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Configuration.Enum;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Logging;
using OpenCodeGoAdapter.Sessions;
using OpenCodeGoAdapter.UI;
using OpenCodeGoAdapter.UI.Screens;

internal sealed partial class Checks
{
    private static async Task ExerciseJournalAsync(ApplicationPaths paths, AdapterServer server,
        DesktopViewModel model, MainWindow window)
    {
        var settings = server.Settings!;
        var services = server.RunningServices!;
        var logger = services.GetRequiredService<AdapterLogger>();
        var buffer = server.History!;
        var options = model.Options;
        var editor = window.OptionsPanel;
        var journal = model.Journal;
        var page = window.ActivityPage;
        var profile = services.GetRequiredService<AdapterProfile[]>().First(p => p.Keys.Length != 0);
        var provider = profile.Keys[0].Secret;
        var local = profile.LocalKey;
        bool Safe(string text) => !text.Contains(local) && !text.Contains(provider) &&
            !text.Contains("private-message") && !text.Contains("profile-message") &&
            !text.Contains("private-body-marker") && !text.Contains("Authorization", StringComparison.OrdinalIgnoreCase);
        Check(Safe(JsonSerializer.Serialize(buffer.GetSnapshot())), "Earlier requests leaked into log buffer");
        window.Width = 1060;
        window.Height = 950;
        window.Navigation.SelectedIndex = (int)DesktopPage.Settings;
        var original = settings.Shared;
        var cliAppearance = File.ReadAllText(paths.SettingsPath);
        var changed = 0;
        void Observe(ConsoleSettings _) => changed++;
        settings.SettingsChanged += Observe;
        Check(options.Metrics.Length == 10 && options.Diagnostics.Length == 8, "Shared switches");
        Check(window.AboutPanel.Packages.Text.Contains("WPF-UI") &&
            window.AboutPanel.Libraries.Contains("LiveChartsCore.SkiaSharpView.WPF") &&
            window.AboutPanel.Libraries.Contains("CommunityToolkit.Mvvm") &&
            window.AboutPanel.LicenseText.Contains("MIT License") && window.AboutPanel.LicenseText.Contains("OpenTK"),
            "Embedded library notices");
        editor.LogSize.Text = "9";
        await model.SaveOptionsCommand.ExecuteAsync(null);
        Check(options.Invalid && changed == 0 && settings.Shared == original, "Validation changed shared settings");
        editor.LogSize.Text = "10001";
        await model.SaveOptionsCommand.ExecuteAsync(null);
        Check(options.Invalid, "Upper bound");
        options.Metrics[0].Enabled = !original.Metrics.Model;
        options.CancelCommand.Execute(null);
        Check(!options.Dirty && !options.Invalid && options.Metrics[0].Enabled == original.Metrics.Model, "Cancel edits");
        editor.Mode.SelectedIndex = (int)LogModeEnum.Debug;
        editor.LogSize.Text = "160";
        editor.RequestSize.Text = "40";
        editor.SessionSize.Text = "50";
        options.Metrics[0].Enabled = !original.Metrics.Model;
        options.Diagnostics[1].Enabled = !original.Diagnostics.ShowHealthChecks;
        using (File.Open(settings.SharedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await model.SaveOptionsCommand.ExecuteAsync(null);
        Check(changed == 0 && settings.Shared == original && options.Dirty &&
            model.PreferenceError == server.Language["Settings.SaveFailed"] && Safe(model.PreferenceError), "Unsafe write failure");
        await model.SaveOptionsCommand.ExecuteAsync(null);
        Check(changed == 1 && !options.Dirty && model.PreferenceError == null && buffer.Capacity == 160 &&
            settings.Current is { LogMode: LogModeEnum.Debug, MaxRequestHistory: 40, MaxSessionHistory: 50 } &&
            settings.Current.Metrics.Model != original.Metrics.Model &&
            settings.Current.Diagnostics.ShowHealthChecks != original.Diagnostics.ShowHealthChecks &&
            cliAppearance == File.ReadAllText(paths.SettingsPath), "Shared save, notification or CLI appearance");
        settings.SettingsChanged -= Observe;
        editor.MetricPanel.IsExpanded = true;
        await Task.Delay(200);
        Capture(window.Layout, "options-ru", folder: "stage7");
        editor.MetricPanel.IsExpanded = false;
        buffer.Clear();
        window.Navigation.SelectedIndex = (int)DesktopPage.Activity;
        await WaitAsync(() => journal.Hint == server.Language["Desktop.EmptyEvents"] && !page.Clear.IsEnabled, "Empty log");
        logger.Warning("Request.Failed", "needle-early");
        for (var i = 0; i < 110; i++) logger.Information("Logging.BufferSize", i);
        logger.Debug("Logging.TestMessage");
        logger.Error("Request.Failed", new InvalidOperationException("private-body-marker"));
        logger.Error("Request.Failed", local);
        logger.Error("Request.Failed", provider);
        logger.Error("Request.Failed", "Authorization: Bearer " + local);
        logger.Critical("Request.ConnectionFailed");
        await WaitAsync(() => journal.Rows.Count == 100 && model.Events.Count == 4, "Log bound");
        Check(journal.Rows[0].Level == "FTL" && journal.Rows[1].Error &&
            journal.Rows.All(row => Safe(row.Message)) && model.Events.All(row => Safe(row.Message)) &&
            Safe(JsonSerializer.Serialize(buffer.GetSnapshot())), "Log exposure");
        page.Query.Text = "NEEDLE";
        page.Severity.SelectedIndex = 3;
        await WaitAsync(() => journal.Rows.Count == 1 && journal.Rows[0].Warning, "Search before limit");
        page.Severity.SelectedIndex = 4;
        await WaitAsync(() => journal.Hint == journal["NoMatch"], "Exact severity");
        Check(page.Clear.IsEnabled && model.Events.Count == 4, "View filter changed overview");
        page.Reset.Command.Execute(null);
        await WaitAsync(() => journal.Rows.Count == 100, "Clear filters");
        editor.LogSize.Text = "10";
        var prompts = 0;
        model.Confirm = _ => ++prompts == 2;
        await model.SaveOptionsCommand.ExecuteAsync(null);
        Check(prompts == 1 && buffer.Count > 100 && options.Dirty, "Trim without approval");
        await model.SaveOptionsCommand.ExecuteAsync(null);
        await WaitAsync(() => journal.Rows.Count == 10 && buffer.Capacity == 10, "Resize with same last entry");
        logger.Warning("Request.Cancelled");
        await WaitAsync(() => journal.Rows[0].Warning, "Log rollover");
        await Task.Delay(150);
        Capture(window.Layout, "journal-ru", folder: "stage7");
        await model.LanguageCommand.ExecuteAsync("en");
        await model.ThemeCommand.ExecuteAsync("Dark");
        await WaitAsync(() => journal.Rows.FirstOrDefault()?.Message == server.Language["Request.Cancelled"], "Log translation");
        window.Width = 720;
        window.Height = 620;
        page.Severity.SelectedIndex = 4;
        await WaitAsync(() => journal.Rows.Count == 4 && journal.Rows.All(row => row.Level == "ERR"), "Error level");
        await Task.Delay(150);
        Capture(window.Layout, "journal-en", folder: "stage7");
        var pending = server.Metrics!.BeginRequest(new SessionResolutionResult
        {
            SessionId = "journal-check", ResolutionMethod = SessionResolutionMethodEnum.Temporary
        });
        Check(server.Metrics.CompleteRequest(pending.Complete(200)), "Complete journal sample");
        prompts = 0;
        model.Confirm = _ => ++prompts == 2;
        await model.ClearJournalCommand.ExecuteAsync(null);
        Check(prompts == 1 && buffer.Count == 10 && buffer.LastError != null, "Clear without consent");
        await model.ClearJournalCommand.ExecuteAsync(null);
        await WaitAsync(() => journal.Rows.Count == 0 && model.NoEvents && !page.Clear.IsEnabled, "Stale log after clear");
        Check(prompts == 2 && buffer.Count == 0 && buffer.LastError == null && model.Total == 1 &&
            server.Metrics.SessionCount == 1 && server.Metrics.HistoryCount == 1, "Clear affected metrics");

        // The CLI reads a fresh copy from disk, then writes through its real F2 handler.
        var language = new LocalizationService(NullLogger<LocalizationService>.Instance);
        using var cli = new ConsoleSettingsService(services.GetRequiredService<IHostEnvironment>(),
            NullLogger<ConsoleSettingsService>.Instance, language, paths);
        Check(await cli.LoadAsync() && cli.Shared == settings.Shared, "CLI did not read Desktop settings");
        var screen = new SettingsScreen(cli, language, logger);
        await screen.HandleActionAsync(ConsoleInputAction.NavigateRight, default);
        await screen.HandleActionAsync(ConsoleInputAction.NavigateDown, default);
        await screen.HandleActionAsync(ConsoleInputAction.NavigateRight, default);
        Check(cli.Current is { Language: "ru", LogMode: LogModeEnum.Normal }, "CLI change");
        await model.ControlCommand.ExecuteAsync("Restart");
        Check(model.Running && !model.English && model.Dark && settings.Shared == cli.Shared &&
            options.Mode == (int)LogModeEnum.Normal && options.LogLimit == "10", "Desktop did not reload CLI settings");
        Console.WriteLine("Journal: bounded search, levels, redaction, resize and clear OK; settings, failure, cancel, notifications, Desktop -> CLI F2 -> Desktop OK");
    }
}
