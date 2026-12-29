using System.Windows.Controls;
using Adapter.Desktop;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Metrics;
using OpenCodeGoAdapter.Sessions;

internal sealed partial class Checks
{
    private static async Task ExerciseHistoryAsync(AdapterServer server, DesktopViewModel model, MainWindow window)
    {
        var metrics = server.Metrics!;
        var settings = server.Settings!;
        var view = model.History;
        var ui = window.HistoryPage;
        await settings.SaveSharedAsync(settings.Shared with { MaxRequestHistory = 10, MaxSessionHistory = 10 });
        metrics.ResetStatistics();
        window.Width = 1060;
        window.Height = 780;
        window.Navigation.SelectedIndex = (int)DesktopPage.History;
        await WaitAsync(() => ui.IsVisible && view.Placeholder == view["Empty"], "Empty history");
        Check(model.PageTitle == "Сессии и запросы" && ui.Records.Items.Count == 0 && ui.Reset.IsEnabled, "History page");
        static SessionResolutionResult Sample(int index, string profile, string modelName) => new()
        {
            SessionId = $"{index:x8}-0000-4000-8000-000000000000", Profile = profile, Model = modelName,
            ResolutionMethod = SessionResolutionMethodEnum.ConversationAnchor
        };
        Guid Add(int index, string profile = "Example", string name = "demo-small", int code = 200)
        {
            var item = metrics.BeginRequest(Sample(index, profile, name),
                name == "demo-large" ? RouteMode.AdapterHost : RouteMode.Direct).Complete(code) with
            {
                InputTokens = 0, OutputTokens = null, DurationSeconds = 1.25,
                InteractionId = "hidden-marker", ErrorType = "hidden-marker"
            };
            Check(metrics.CompleteRequest(item), "History completion");
            return item.RequestId;
        }

        var sessionKey = Add(1, "Example", "demo-small", 429);
        var requestKey = Add(1, "Example", "demo-large");
        Add(2, "Local", "demo-large", 403);
        Add(3);
        await WaitAsync(() => view.Rows.Count == 3, "Sessions not refreshed");
        ui.Records.SelectedIndex = 2;
        Check(view.SelectedKey == sessionKey && view.CanInspect, "Choose session");
        Add(4);
        await WaitAsync(() => view.Rows.Count == 4, "New activity");
        Check(view.SelectedKey == sessionKey && ui.Records.SelectedIndex == 3, "Selection drift");
        await Task.Delay(160);
        Capture(window.Layout, "sessions-ru", folder: "stage7");
        ui.Inspect.Command.Execute(ui.Inspect.CommandParameter);
        await WaitAsync(() => view.Requests && view.Rows.Count == 2, "Session requests");
        Check(view.Rows[0].Key == requestKey && view.Rows[1].Key == sessionKey, "Session order");
        Check(view.Rows[0].Subtitle.Contains("Через AdapterHost") && view.Rows[1].Subtitle.Contains("Напрямую"),
            "Different routes collapsed within the same session");
        ui.Requests.Command.Execute(ui.Requests.CommandParameter);
        await WaitAsync(() => view.Rows.Count == 5, "All requests");
        ui.ProfileFilter.Text = "eXa";
        ui.ModelFilter.Text = "SMALL";
        ui.OutcomeFilter.SelectedIndex = 1 + (int)RequestOutcome.HttpError;
        await WaitAsync(() => view.Rows.Count == 1, "Combined history filters");
        Check(view.Rows.Single().Key == sessionKey, "Wrong filtered request");
        ui.ModelFilter.Text = "absent";
        await WaitAsync(() => view.Empty && view.Placeholder == view["NoMatch"], "No matches");
        ui.Clear.Command.Execute(null);
        await WaitAsync(() => view.Rows.Count == 5, "Clear filters");
        ui.Records.SelectedIndex = 3;
        Check(view.SelectedKey == requestKey && !view.CanInspect && view.Selected!.Fields.Any(f => f.Value == "0 / –"),
            "Request details or missing tokens");
        Check(view.Selected!.Fields.All(f => !f.Value.Contains("hidden-marker")), "Unsafe request detail");
        Check(view.Selected.Fields.Contains(new HistoryField("Маршрут", "Через AdapterHost")), "RU request route");
        await Task.Delay(160);
        Capture(window.Layout, "request-route-ru", folder: "host-settings");
        await model.LanguageCommand.ExecuteAsync("en");
        await model.ThemeCommand.ExecuteAsync("Dark");
        await WaitAsync(() => view.Selected?.Fields.Any(f => f.Label == "Duration, s") == true, "Translate details");
        Check(view.Selected!.Fields.Contains(new HistoryField("Route", "Via AdapterHost")), "EN request route");
        await Task.Delay(180);
        Capture(window.Layout, "requests-en", folder: "stage7");
        window.Width = 720;
        window.Height = 520;
        await WaitAsync(() => ui.ActualWidth is > 0 and < 665 && Grid.GetRow(ui.Details) == 1, "Compact layout");
        Capture(window.Layout, "history-compact", folder: "stage7");
        for (var i = 5; i <= 14; i++) Add(i);
        await WaitAsync(() => view.Rows.Count == 10 && view.Selected == null && view.Message == view["Expired"],
            "Expired request still displayed");
        ui.Sessions.Command.Execute(ui.Sessions.CommandParameter);
        await WaitAsync(() => view.Rows.Count == 10 && view.Sessions, "Session history full");
        ui.Records.SelectedIndex = 9;
        Add(15);
        await WaitAsync(() => view.Selected == null && view.Message == view["Expired"], "Expired session");
        ui.Records.SelectedIndex = 9;
        ui.Inspect.Command.Execute(ui.Inspect.CommandParameter);
        await WaitAsync(() => view.Requests && view.Rows.Count == 1, "Inspect oldest session");
        Add(16);
        await WaitAsync(() => view.Sessions && view.Rows.Count == 10 && view.Selected == null &&
            view.Message == view["Expired"], "Expired session still open");
        ui.Records.SelectedIndex = 0;
        var pending = metrics.BeginRequest(Sample(99, "Local", "demo-small"));
        var prompts = 0;
        model.Confirm = _ => ++prompts == 2;
        await model.ResetHistoryCommand.ExecuteAsync(null);
        Check(prompts == 1 && metrics.HistoryCount == 10 && view.Selected != null, "Reset without confirmation");
        await model.ResetHistoryCommand.ExecuteAsync(null);
        await WaitAsync(() => view.Empty && view.Message == view["Cleared"], "Reset history");
        Check(prompts == 2 && view.Selected == null && model.Total == 0 && model.Active == 1 && !model.HasRequests,
            "Reset damaged in-flight request");
        Check(metrics.CompleteRequest(pending.Complete(200)), "Completion after reset");
        await WaitAsync(() => view.Rows.Count == 1 && model.Total == 1, "Post-reset history");
    }
}
