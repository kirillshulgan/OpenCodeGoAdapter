using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Text;
using Adapter.Desktop;
using Microsoft.Extensions.DependencyInjection;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;

internal sealed partial class Checks
{
    private async Task ExerciseRouteSwitchAsync(AdapterServer server, DesktopViewModel model, MainWindow window,
        SlowHandler provider, SettingsHost host)
    {
        var services = server.RunningServices!;
        var manager = services.GetRequiredService<ProfileManager>();
        var live = services.GetRequiredService<AdapterProfile[]>();
        var settings = live[1].Settings;
        // The model check just put the second key into cooldown.
        Check(manager.ChangePool(settings.Identity, settings.KeyEnvs.Single(), PoolAction.Replace,
            "Switch", "switch-test-provider").Succeeded, "Prepare SSE key");
        await model.LoadProfilesAsync();
        var edited = live[1];
        var neighbor = live[0];
        var metrics = server.Metrics!;
        var done = DoneEvent;
        var pipes = new[] { new Pipe(), new Pipe() };
        var direct = 0;
        var relayed = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var sse = new SseClient(client, token);

        provider.Chat = request =>
        {
            var index = Interlocked.Increment(ref direct) - 1;
            Check(index < 2 && request.Headers.Authorization?.Parameter ==
                (index == 0 ? "models-test-provider" : "switch-test-provider"), "Unexpected direct POST or key");
            return StreamResponse(pipes[index], false);
        };
        host.Chat = request =>
        {
            Check(Interlocked.Increment(ref relayed) == 1 &&
                request.Headers.GetValues(HostProtocol.TargetHeader).Single() == settings.UpstreamBaseUrl + "chat/completions" &&
                request.Headers.GetValues(HostProtocol.KeyHeader).Single() == "switch-test-provider", "Host POST or key");
            var content = new ByteArrayContent([.. FirstEvent, .. done]);
            content.Headers.ContentType = new("text/event-stream");
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            result.Headers.Add(HostProtocol.SourceHeader, "provider");
            return result;
        };
        try
        {
            foreach (var pipe in pipes) await pipe.Writer.WriteAsync(FirstEvent, token);
            using var first = await sse.OpenAsync(neighbor);
            using var second = await sse.OpenAsync(edited);
            await WaitAsync(() => model.Active == 2, "Two active SSE before editing");
            window.Navigation.SelectedIndex = (int)DesktopPage.Profiles;
            var editor = await RouteEditorAsync(model, settings.Identity);
            editor.Route.HostRoute.IsChecked = true;
            await WaitAsync(() => editor.Route.CheckRoute.IsEnabled, "Host verification unavailable during SSE");
            Click(editor.Route.CheckRoute);
            await WaitAsync(() => editor.Save.IsEnabled, "Cannot verify route during SSE");
            var confirmed = false;
            editor.Route.TrustPrompt = text => confirmed = text.Contains("two.invalid") && text.Contains(settings.Url.TrimEnd('/'));
            Click(editor.Save);
            await WaitAsync(() => !model.Busy, "Cannot save during active SSE");
            window.Width = 1060;
            window.Height = 780;
            window.Navigation.SelectedIndex = (int)DesktopPage.Overview;
            await WaitAsync(() => model.Addresses is [{ Mode: RouteMode.Direct }, { Mode: RouteMode.AdapterHost }],
                "Overview did not reflect hot update");
            Check(confirmed && !model.RestartPending && server.RunningServices == services &&
                live[0] == neighbor && live[1].Keys == edited.Keys && model.Active == 2 &&
                metrics.ActiveRequestCount == 2 && direct == 2 && relayed == 0, "Route edit disturbed SSE");
            using var next = await sse.OpenAsync(edited);
            await sse.FinishAsync(next);
            await WaitAsync(() => metrics.ActiveRequestCount == 2 && model.Active == 2, "Original SSE lost");
            Check(metrics.GetRecentRequests().First().Route == RouteMode.AdapterHost, "Missing new Host request");
            Capture(window.Layout, "route-switch-ru", folder: "host-settings");
            await sse.FinishAsync(second, pipes[1]);
            await WaitAsync(() => metrics.ActiveRequestCount == 1, "Neighbor did not stay active");
            await sse.FinishAsync(first, pipes[0]);
            await WaitAsync(() => metrics.ActiveRequestCount == 0, "Unfinished SSE");
            var rows = metrics.GetRecentRequests().Take(3).ToArray();
            Check(direct == 2 && relayed == 1 && rows.All(r => r.IsSuccessful && r.IsStreaming && !r.IsStreamAborted)
                && rows.Select(r => r.Route).SequenceEqual([RouteMode.Direct, RouteMode.Direct, RouteMode.AdapterHost]),
                "Wrong SSE history after Ctrl+2");
            Console.WriteLine("PASS Ctrl+2: two active SSE, confirmed Host route, live overview, three clean completions");
        }
        finally
        {
            provider.Chat = null;
            host.Chat = null;
            foreach (var pipe in pipes) await pipe.Writer.CompleteAsync();
        }
    }

    private static readonly byte[] DoneEvent = "data: [DONE]\n\n"u8.ToArray();

    private static HttpResponseMessage StreamResponse(Pipe pipe, bool relayed)
    {
        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new("text/event-stream");
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        if (relayed) response.Headers.Add(HostProtocol.SourceHeader, "provider");
        return response;
    }

    private sealed class SseClient(HttpClient client, CancellationToken token)
    {
        public async Task<HttpResponseMessage> OpenAsync(AdapterProfile profile)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, profile.Settings.Url.TrimEnd('/') + "/chat/completions")
            {
                Content = new StringContent("""{"model":"demo-switch","stream":true,"messages":[]}""",
                    Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new("Bearer", profile.LocalKey);
            request.Headers.Add("Accept", "text/event-stream");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            try
            {
                response.EnsureSuccessStatusCode();
                var input = await response.Content.ReadAsStreamAsync(token);
                var bytes = new byte[FirstEvent.Length];
                await input.ReadExactlyAsync(bytes, token);
                Check(bytes.SequenceEqual(FirstEvent), "Missing initial SSE event");
                return response;
            }
            catch { response.Dispose(); throw; }
        }

        public async Task FinishAsync(HttpResponseMessage response, Pipe? pipe = null)
        {
            if (pipe != null)
            {
                await pipe.Writer.WriteAsync(DoneEvent, token);
                await pipe.Writer.CompleteAsync();
            }
            var input = await response.Content.ReadAsStreamAsync(token);
            var bytes = new byte[DoneEvent.Length];
            await input.ReadExactlyAsync(bytes, token);
            Check(bytes.SequenceEqual(DoneEvent) && await input.ReadAsync(new byte[1], token) == 0, "Missing DONE or EOF");
        }
    }
}
