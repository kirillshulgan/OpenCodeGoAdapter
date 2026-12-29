using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls.Primitives;
using Adapter.Desktop;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private async Task ExercisePoolAsync(ApplicationPaths paths, AdapterServer server, DesktopViewModel model,
        MainWindow window, HttpClient client, SlowHandler provider)
    {
        var first = model.Profiles.Single();
        Check(first.PoolAvailable, "No live pool");
        var live = server.RunningServices!.GetRequiredService<AdapterProfile[]>();
        _ = Dispatcher.InvokeAsync(() => model.OpenPoolCommand.Execute(first.Identity));
        await WaitAsync(() => Windows.OfType<PoolWindow>().Any(w => w.IsVisible), "Missing pool window");
        var dialog = Windows.OfType<PoolWindow>().Single();
        var pool = (PoolViewModel)dialog.DataContext;
        var approve = false;
        var prompts = 0;
        dialog.ConfirmPrompt = _ => { prompts++; return approve; };
        async Task Run(ButtonBase button)
        {
            Check(button.IsEnabled, "Disabled pool action");
            Click(button);
            await WaitAsync(() => pool.Ready, "Pool write did not finish");
        }

        Check(model.Busy && !window.RestartButton.IsEnabled && pool.Mode == "Auto" &&
            !pool.CanRefresh && dialog.Picker.Items.Count == 1, "Initial pool");
        await Run(dialog.Toggle);
        Check(pool.Error.Length > 0 && live[0].Candidates().Length == 1, "Last enabled key");
        Click(dialog.Add);
        dialog.AliasBox.Text = "Резерв";
        dialog.Secret.Password = live[0].Keys[0].Secret;
        await Run(dialog.SaveEdit);
        Check(dialog.Editor.IsVisible && pool.Error.Length > 0 && live[0].Keys.Length == 1, "Duplicate key");
        var extra = CredentialService.GenerateLocalKey();
        dialog.Secret.Password = extra;
        await Run(dialog.SaveEdit);
        Check(pool.Alias == "Резерв" && dialog.Secret.Password.Length == 0 && live[0].Keys.Length == 2, "Add key");
        Click(dialog.Rename);
        Check(!dialog.Secret.IsVisible, "Alias-only edit");
        dialog.AliasBox.Text = "Backup";
        await Run(dialog.SaveEdit);
        Check(pool.Alias == "Backup" && live[0].Keys[1].Secret == extra, "Rename");
        await Run(dialog.First);
        Check(dialog.Picker.SelectedIndex == 0 && live[0].Keys[0].Secret == extra, "Move first");
        await Run(dialog.Toggle);
        Check(!pool.CanSelect && live[0].Candidates().Length == 1, "Disable backup");
        await Run(dialog.Toggle);
        Click(dialog.Replace);
        var replacement = CredentialService.GenerateLocalKey();
        dialog.Secret.Password = replacement;
        await Run(dialog.SaveEdit);
        Check(prompts == 1 && dialog.Editor.IsVisible && live[0].Keys[0].Secret == extra, "Replace declined");
        approve = true;
        await Run(dialog.SaveEdit);
        Check(prompts == 2 && live[0].Keys[0].Secret == replacement && dialog.Secret.Password.Length == 0,
            "Replace approved");
        var json = File.ReadAllText(Path.Combine(paths.DirectoryPath, "profiles.json"));
        Check(!json.Contains(extra) && !json.Contains(replacement) &&
            !pool.Choices.Any(s => s.Contains(replacement)), "Secret in display or manifest");

        dialog.Picker.SelectedIndex = 1;
        await Run(dialog.Priority);
        Check(pool.Mode == "Priority" && live[0].Candidates()[0] == live[0].Keys[1], "Priority order");
        provider.ExercisePool = true;
        var request = client.GetAsync(first.Url.TrimEnd('/') + "/models");
        await provider.PoolEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await WaitAsync(() => pool.Active == 1, "Live attempt not visible"); }
        finally { provider.PoolRelease.TrySetResult(); }
        using var success = await request;
        Check(success.StatusCode == HttpStatusCode.OK && provider.PoolCalls == 2, "429 fallback");
        await WaitAsync(() => pool.Limited == 1 && pool.Active == 0 && pool.Errors > 0, "429 counters");
        Check(pool.Cooldown != "–" && pool.Quota.Contains("20") && pool.Quota.Contains(pool["PoolUpdated"].Split(':')[0]),
            "Cooldown or quota timestamp");
        Capture((FrameworkElement)dialog.Content, "pool-priority-ru", folder: "stage7");
        dialog.Picker.SelectedIndex = 0;
        Check(pool.Quota.Contains("18") && pool.Attempts == 1, "Fallback quota");
        // Supply a fresh, eligible reserve. The original preferred key is still cooling down.
        Click(dialog.Add);
        dialog.AliasBox.Text = "Reserve";
        dialog.Secret.Password = CredentialService.GenerateLocalKey();
        await Run(dialog.SaveEdit);
        Check(live[0].Keys.Length == 3 && live[0].Keys[2].Usage().AvailableAt < DateTimeOffset.UtcNow,
            "Missing eligible reserve");
        dialog.Picker.SelectedIndex = 0;
        await Run(dialog.Pin);
        Check(AdapterProfiles.Load(paths).Single().Settings.Selection == KeyMode.Pinned, "Pin persisted");
        using var limited = await client.GetAsync(first.Url.TrimEnd('/') + "/models");
        using var again = await client.GetAsync(first.Url.TrimEnd('/') + "/models");
        Check(limited.StatusCode == HttpStatusCode.TooManyRequests && again.StatusCode == HttpStatusCode.TooManyRequests &&
            provider.PoolCalls == 3, "Pinned must not retry, including during cooldown");
        await Run(dialog.Auto);
        Check(pool.Mode == "Auto", "Auto mode");
        approve = false;
        await Run(dialog.Delete);
        Check(prompts == 3 && live[0].Keys.Length == 3, "Delete declined");
        approve = true;
        await Run(dialog.Delete);
        dialog.Picker.SelectedIndex = 1;
        await Run(dialog.Delete);
        Check(prompts == 5 && live[0].Keys.Length == 1 && dialog.Picker.Items.Count == 1 &&
            HasProfileSecrets(paths, 2), "Delete and DPAPI cleanup");
        dialog.Close();
        await WaitAsync(() => !model.Busy, "Pool close");
        Check(!model.RestartPending && model.Profiles.Single().PoolAvailable, "Pool triggered restart");
        await model.LanguageCommand.ExecuteAsync("en");
        await model.ThemeCommand.ExecuteAsync("Dark");
        await CheckQuotaAsync(server, paths, window);
    }

    private async Task CheckQuotaAsync(AdapterServer server, ApplicationPaths paths, MainWindow window)
    {
        var s = AdapterProfiles.Load(paths).Single().Settings with
        {
            UpstreamBaseUrl = "https://opencode.ai/inference/go/v1/", Quota = QuotaSource.Go,
            RouteMode = RouteMode.AdapterHost,
            KeyEnvs = Enumerable.Range(1, 21).Select(i => $"SAMPLE_{i}").ToArray(),
            LocalKeyEnv = "LOCAL", Aliases = [], DisabledKeys = [], Selection = KeyMode.Auto, SelectedKey = null
        };
        var sample = AdapterProfiles.Create([s], name => name);
        var fake = new UsageHandler();
        var pool = new PoolViewModel(server.Language, new ProfileManager(paths, new ProfileStore(paths), sample),
            () => sample[0], fake);
        var dialog = new PoolWindow(pool) { Owner = window, Width = 460, Height = 600 };
        dialog.Show();
        Check(dialog.Picker.Items.Count == 20 && pool.HasNext && fake.Calls == 0, "Bounded page or unsolicited Go call");
        Click(dialog.NextPage);
        Check(dialog.Picker.Items.Count == 1 && dialog.Picker.SelectedIndex == 0 &&
            pool.HasPrevious && !pool.HasNext, "Last key page");
        Click(dialog.PreviousPage);
        Check(dialog.Picker.Items.Count == 20 && !pool.HasPrevious && pool.HasNext, "First key page");
        Click(dialog.RefreshGo);
        await WaitAsync(() => !pool.Busy, "Go refresh");
        Check(pool.Quota.Contains("75%") && pool.Quota.Contains("Updated") && fake.Calls == 1, "Go quota");
        Click(dialog.RefreshGo);
        await WaitAsync(() => !pool.Busy, "Go cache");
        Check(fake.Calls == 1, "Repeated quota fetch");
        var content = (FrameworkElement)dialog.Content;
        content.UpdateLayout();
        var closeCorner = dialog.CloseButton.TranslatePoint(
            new Point(dialog.CloseButton.ActualWidth, dialog.CloseButton.ActualHeight), content);
        Check(closeCorner.X < content.ActualWidth && closeCorner.Y < content.ActualHeight, "Clipped pool footer");
        Capture(content, "pool-go-en", folder: "stage7");
        dialog.Picker.SelectedIndex = 1;
        Click(dialog.RefreshGo);
        await WaitAsync(() => !pool.Busy, "Go error");
        Check(pool.Error == pool["PoolStale"] && fake.Calls == 2, "Go failure state");
        dialog.Close();
    }

    private sealed class UsageHandler : IProviderChecks
    {
        public int Calls;
        public ProviderRead Capture(RouteMode mode, HostOperation operation)
        {
            Check(mode == RouteMode.AdapterHost && operation == HostOperation.GoUsage, "Go route");
            return SendAsync;
        }
        private Task<HttpResponseMessage> SendAsync(string key, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Check(key == $"SAMPLE_{Calls}", "Go slot");
            return Task.FromResult(new HttpResponseMessage(Calls == 1 ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""
                    {"usage":{
                      "rolling":{"percent":25,"status":"ok","resetsAt":"2030-01-01T10:00:00Z"},
                      "weekly":{"percent":40,"status":"ok","resetsAt":"2030-01-02T10:00:00Z"},
                      "monthly":{"percent":10,"status":"ok","resetsAt":"2030-01-03T10:00:00Z"}}}
                    """)
            });
        }
    }
}
