using System.Net;
using System.Net.Http;
using System.Windows;
using Adapter.Desktop;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private async Task ExerciseModelsAsync(AdapterServer server, DesktopViewModel model, SlowHandler provider,
        SettingsHost host, string url)
    {
        var manager = server.RunningServices!.GetRequiredService<ProfileManager>();
        // The preceding pool test leaves its only key cooling down, even across host restarts.
        var original = manager.Read().Single().Settings;
        Check(manager.ChangePool(original.Identity, original.KeyEnvs.Single(), PoolAction.Replace,
            "Models", "models-test-provider").Succeeded, "Prepare independent model key");
        var extra = new ProfileEdit("Example", url + "/example/v1/", "https://example.invalid/custom/",
            ClientMode.Auto, QuotaSource.Headers, 1, 30);
        Check(manager.Save(null, extra, "example-provider").Succeeded, "Create model profile");
        await model.LoadProfilesAsync();
        Check(!model.Profiles[1].ModelsAvailable, "Pending profile available");
        await model.ControlCommand.ExecuteAsync("Restart");
        Check(model.Profiles.Count == 2 && model.Profiles.All(p => p.ModelsAvailable), "Applied model profiles");
        var first = model.Profiles[0];
        var second = model.Profiles[1];
        // A non-cooperative source can return a successful result after the user switched twice.
        var stale = new TaskCompletionSource<ModelListResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = new ModelsViewModel(server.Language, [first, second], first, (_, _) =>
        {
            entered.TrySetResult();
            return stale.Task;
        });
        var pending = race.CheckAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        race.Selected = second;
        race.Selected = first;
        stale.SetResult(new(new(OperationStatus.Http, 200), ["late"]));
        await pending;
        Check(!race.Loading && race.Ids.Count == 0 && race.Notice == race["ModelsPrompt"], "Stale reply");

        var calls = 0;
        var cancelled = 0;
        var firstRouteMatched = false;
        var delayed = true;
        var code = 200;
        var body = """{"data":[{"id":"demo-small"},{"id":"demo-large"}]}""";
        provider.Models = async (request, token) =>
        {
            Interlocked.Increment(ref calls);
            if (delayed)
            {
                firstRouteMatched = request.RequestUri == new Uri(new Uri(first.Upstream), "models") &&
                    request.Headers.Authorization?.Parameter == "models-test-provider";
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Interlocked.Increment(ref cancelled); }
            }
            Check(request.RequestUri?.AbsoluteUri == "https://example.invalid/custom/models" &&
                request.Headers.Authorization?.Parameter == "example-provider", "Wrong provider or pool");
            return new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body) };
        };

        async Task<ModelsWindow> OpenAsync(ProfileItem item)
        {
            _ = Dispatcher.InvokeAsync(() => model.OpenModelsCommand.Execute(item.Identity));
            await WaitAsync(() => Windows.OfType<ModelsWindow>().Any(w => w.IsVisible), "Missing models window");
            return Windows.OfType<ModelsWindow>().Single();
        }

        var running = server.RunningServices!;
        var activeManager = running.GetRequiredService<ProfileManager>();
        var remote = second.Identity;
        Check(activeManager.SetRouteMode(remote, RouteMode.AdapterHost).Succeeded, "Select Host for second profile");
        await model.LoadProfilesAsync();
        var countBefore = server.Metrics!.HistoryCount;
        var remoteCalls = 0;
        host.Models = (request, _) =>
        {
            Check(request.Headers.GetValues(HostProtocol.TargetHeader).Single() == "https://example.invalid/custom/models" &&
                request.Headers.GetValues(HostProtocol.KeyHeader).Single() == "example-provider", "Wrong Host model target");
            var ok = ++remoteCalls == 1;
            var response = new HttpResponseMessage(ok ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            {
                Content = new StringContent(ok ? """{"data":[{"id":"remote-model"}]}""" : "private-detail")
            };
            response.Headers.Add(HostProtocol.SourceHeader, ok ? "provider" : "host");
            return Task.FromResult(response);
        };
        var mixed = await OpenAsync(model.Profiles[1]);
        var selection = (ModelsViewModel)mixed.DataContext;
        Check(mixed.Route.Text == "Via AdapterHost" && remoteCalls == 0, "Host selection or implicit probe");
        Click(mixed.RunCheck);
        await WaitAsync(() => !selection.Loading, "Mixed Host models");
        Check(selection.Ids is ["remote-model"] && calls == 0, "Host models bypassed route");
        Click(mixed.RunCheck);
        await WaitAsync(() => !selection.Loading, "Rejected Host models");
        Check(selection.Ids.Count == 0 && selection.Error == server.Language.Format("Connection.ModelsHostError", 502) &&
            remoteCalls == 2 && calls == 0 && model.Running && server.Metrics.HistoryCount == countBefore &&
            running.GetRequiredService<AdapterProfile[]>()[1].Keys.Single().Usage().Errors == 0, "Host refusal affected pool");
        mixed.Picker.SelectedIndex = 0;
        Check(mixed.Route.Text == "Direct" && selection.Error == "", "Stale Host selection");
        mixed.Close();
        await WaitAsync(() => !model.Busy, "Close mixed models");
        host.Models = null;
        Check(activeManager.SetRouteMode(remote, RouteMode.Direct).Succeeded, "Restore second profile");
        await model.LoadProfilesAsync();
        var dialog = await OpenAsync(first);
        var view = (ModelsViewModel)dialog.DataContext;
        Check(!view.Loading && calls == 0 && view.Selected == first && dialog.Picker.Items.Count == 2,
            "Unsolicited models request");
        Click(dialog.RunCheck);
        await WaitAsync(() => firstRouteMatched || !view.Loading, "Slow models request");
        Check(firstRouteMatched && calls == 1 && view.Loading,
            $"First profile route: calls={calls}, matched={firstRouteMatched}, loading={view.Loading}, status={view.Error}");
        Check(dialog.Picker.IsEnabled && view.Notice == server.Language["Connection.ModelsLoading"], "Models blocked UI");
        dialog.Picker.SelectedIndex = 1;
        await WaitAsync(() => cancelled == 1 && !view.Loading, "Switch did not cancel");
        Check(view.Selected == second && calls == 1 && view.Notice == view["ModelsPrompt"], "Switch retried");
        delayed = false;
        Click(dialog.RunCheck);
        await WaitAsync(() => !view.Loading, "Models success");
        Check(view.Ids is ["demo-small", "demo-large"] && dialog.Results.Items.Count == 2 &&
            view.Error.Length == 0 && calls == 2, "Model identifiers or route");
        Capture((FrameworkElement)dialog.Content, "models-en", folder: "stage7");
        body = """{"data":[]}""";
        Click(dialog.RunCheck);
        await WaitAsync(() => !view.Loading, "Empty models");
        Check(view.Ids.Count == 0 && view.Notice == view["ModelsEmpty"], "Stale models");
        body = "private-detail";
        foreach (var status in new[] { 401, 403, 504, 429 })
        {
            code = status;
            Click(dialog.RunCheck);
            await WaitAsync(() => !view.Loading, "Models HTTP status");
            var expected = code == 504 ? server.Language["Connection.Timeout"] : view["Models" + code];
            Check(view.Error == expected && view.Ids.Count == 0 && view.Notice.Length == 0, "Unsafe models error");
        }
        dialog.Close();
        await WaitAsync(() => !model.Busy, "Models close");
        await model.LanguageCommand.ExecuteAsync("ru");
        await model.ThemeCommand.ExecuteAsync("Light");
        dialog = await OpenAsync(second);
        view = (ModelsViewModel)dialog.DataContext;
        dialog.Width = 430;
        dialog.Height = 380;
        Click(dialog.RunCheck);
        await WaitAsync(() => !view.Loading, "Russian models check");
        Check(view.Error == view["Models429"] && calls == 7, "Cooldown after 429");
        Capture((FrameworkElement)dialog.Content, "models-429-ru", folder: "stage7");
        delayed = true;
        dialog.Picker.SelectedIndex = 0;
        Click(dialog.RunCheck);
        await WaitAsync(() => calls == 8, "Manual cancellation start");
        Click(dialog.RunCheck);
        await WaitAsync(() => cancelled == 2 && view.Notice == view["ModelsCancelled"], "Manual cancellation");
        Click(dialog.RunCheck);
        await WaitAsync(() => calls == 9, "Close cancellation start");
        dialog.Close();
        await WaitAsync(() => cancelled == 3 && !model.Busy, "Close did not cancel");
        Check(!model.Events.Any(e => e.Message.Contains("example-provider") || e.Message.Contains("private-detail")),
            "Models log exposure");
    }
}
