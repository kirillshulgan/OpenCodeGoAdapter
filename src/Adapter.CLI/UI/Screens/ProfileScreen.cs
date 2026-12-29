using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;
using System.Security.Cryptography;
using System.Text;

namespace OpenCodeGoAdapter.UI.Screens;

public sealed class ProfileScreen(ProfileManager manager, AdapterProfile[] profiles,
    ConnectionTerminal terminal, LocalizationService language, CredentialService credentials,
    IOptions<OpenCodeAdapterOptions> options, IProviderChecks checks, ConsoleSettingsService settings,
    RouteOverview routes)
{
    public bool Active => profiles.Length > 0;
    private string T(string key) => language["Profiles." + key];

    public async Task ShowAsync(bool edit, CancellationToken token)
    {
        var index = 0;
        var slot = 0;
        var notice = "";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var list = edit ? manager.Read() : profiles;
                index = Math.Clamp(index, 0, Math.Max(0, list.Length - 1));
                var current = list.ElementAtOrDefault(index);
                var draft = current?.Settings;
                slot = Math.Clamp(slot, 0, Math.Max(0, (current?.Keys.Length ?? 0) - 1));
                var page = new StringBuilder().AppendLine(T(edit ? "Title" : "Pool"));
                if (edit)
                {
                    page.AppendLine(routes.HostStatus);
                    if (list.Length == 0) page.AppendLine(T("Import"));
                    for (int i = 0; i < list.Length; i++)
                    {
                        var s = list[i].Settings;
                        page.AppendLine($"{(index == i ? ">" : " ")} {s.Label}  {s.Url}  {s.Compatibility}  {language["Route." + s.RouteMode]}  {(s.Enabled ? "" : T("Disabled"))}");
                    }
                    page.AppendLine(T("EditKeys"));
                }
                else
                {
                    if (current == null || draft == null) return;
                    await ProfileManager.RefreshQuotaAsync(current, checks, token);
                    RenderPool(page, current, slot);
                }

                terminal.Show(page.AppendLine(notice).ToString());
                notice = "";
                using var refresh = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (!edit && draft?.Quota == QuotaSource.Go) refresh.CancelAfter(TimeSpan.FromMinutes(1));
                ConsoleKey key;
                try { key = (await terminal.ReadAsync(refresh.Token)).Key; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
                if (key == ConsoleKey.Escape) return;
                if (key is ConsoleKey.RightArrow or ConsoleKey.LeftArrow && list.Length > 0)
                {
                    index = (index + (key == ConsoleKey.RightArrow ? 1 : -1) + list.Length) % list.Length;
                    slot = 0;
                    continue;
                }
                if (edit)
                {
                    OperationResult result;
                    if (key == ConsoleKey.I && list.Length == 0)
                        result = manager.Import(credentials, options.Value, settings.Current.PrimaryRouteMode);
                    else if (key == ConsoleKey.N) result = await EditAsync(null, token);
                    else if (draft == null) continue;
                    else if (key == ConsoleKey.Enter) result = await EditAsync(draft, token);
                    else if (key == ConsoleKey.Spacebar) result = manager.Toggle(draft.Identity);
                    else if (key == ConsoleKey.Delete && await Confirm(token)) result = manager.Delete(draft.Identity);
                    else if (key == ConsoleKey.C && current != null && await Confirm(token))
                    {
                        await terminal.CopyLocalKeyAsync(current.LocalKey, token);
                        notice = language["Connection.Copied"];
                        continue;
                    }
                    else continue;
                    notice = language[result.MessageKey];
                }
                else if (draft != null)
                {
                    if (key == ConsoleKey.UpArrow) slot--;
                    else if (key == ConsoleKey.DownArrow) slot++;
                    else if (key == ConsoleKey.M && current != null)
                        notice = await CheckModelsAsync(current, token);
                    else notice = await EditPoolAsync(slot, key, draft, token);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or CryptographicException or System.Text.Json.JsonException or FormatException or ArgumentException
                or OverflowException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
            {
                terminal.Show(T("Invalid"));
                if ((await terminal.ReadAsync(token)).Key == ConsoleKey.Escape) return;
            }
        }
    }

    private async Task<string> CheckModelsAsync(AdapterProfile profile, CancellationToken token)
    {
        var mode = profile.Settings.RouteMode;
        if (!profile.Settings.Enabled) return T("Disabled");
        if (mode is not (RouteMode.Direct or RouteMode.AdapterHost)) return language["Route.Invalid"];
        terminal.Show($"{profile.Settings.Url} · {language["Route." + mode]}\n{language["Connection.ModelsLoading"]}");
        // Use the running loopback listener, never the selected row's key or the primary upstream URL.
        var models = await ProfileModels.LoadAsync(profile, token);
        var result = models.Result;
        if (result.Succeeded)
            return language.Format("Connection.ModelsCount", models.Truncated ? $"{models.Ids.Count}+" : models.Ids.Count);
        if (mode == RouteMode.AdapterHost && result.HttpStatus is 429 or 502 or 503 or 504)
            return language.Format("Connection.ModelsHostError", result.HttpStatus);
        return result.HttpStatus is int code ? language.Format(result.MessageKey, code) : language[result.MessageKey];
    }

    private void RenderPool(StringBuilder page, AdapterProfile profile, int slot)
    {
        var s = profile.Settings;
        page.AppendLine($"{s.Label}   {s.Url}   {s.Selection}   {language["Route." + s.RouteMode]}")
            .AppendLine(routes.HostStatus)
            .AppendLine(language["Connection.Pool"]);
        for (var i = Math.Max(0, slot - 4); i < Math.Min(profile.Keys.Length, slot + 5); i++)
        {
            var usage = profile.Keys[i].Usage();
            var seconds = Math.Max(0, Math.Ceiling((usage.AvailableAt - DateTimeOffset.UtcNow).TotalSeconds));
            var state = s.DisabledKeys.Contains(s.KeyEnvs[i]) ? T("Disabled") :
                s.SelectedKey == s.KeyEnvs[i] ? "*" : "";
            page.AppendLine($"{(i == slot ? ">" : " ")} {s.Alias(i)} {state}   {usage.Attempts}   {usage.Active}   " +
                $"{usage.RateLimited}   {usage.Errors}   {usage.InputTokens} / {usage.OutputTokens}   {seconds}");
        }
        var stats = profile.Keys[slot].Usage();
        if (stats.Quota is { } quota)
        {
            page.AppendLine($"{quota.CheckedAt.LocalDateTime:g}  {quota.Model}  {(stats.Stale ? T("Stale") : "")}");
            foreach (var limit in quota.Windows)
            {
                var reset = DateTimeOffset.TryParse(limit.Reset, out var time) ? time.LocalDateTime.ToString("g") : limit.Reset;
                page.AppendLine($"{limit.Name}   {T("Remaining")} {limit.Remaining}/{limit.Total?.ToString() ?? "?"}   {reset}");
            }
        }
        else page.AppendLine(stats.Stale ? $"{T("Unknown")}  {T("Stale")}" : T("Unknown"));
        page.AppendLine(language["Connection.PoolKeys"]).AppendLine(T("Actions"));
    }

    private async Task<string> EditPoolAsync(int slot, ConsoleKey key, ProfileSettings draft, CancellationToken token)
    {
        PoolAction? action = key switch
        {
            ConsoleKey.A => PoolAction.Auto,
            ConsoleKey.P => PoolAction.Priority,
            ConsoleKey.S => PoolAction.Pin,
            ConsoleKey.Spacebar => PoolAction.Toggle,
            ConsoleKey.Home => PoolAction.MoveFirst,
            ConsoleKey.Delete => PoolAction.Delete,
            ConsoleKey.N => PoolAction.Add,
            ConsoleKey.R => PoolAction.Replace,
            _ => null
        };
        if (action == null) return "";
        string? name = null, secret = null;
        if (action is PoolAction.Add or PoolAction.Replace)
        {
            name = await Input("Name", "", token);
            secret = await Input("Secret", "", token, true);
        }
        if (action is PoolAction.Delete or PoolAction.Replace && !await Confirm(token)) return "";
        var result = manager.ChangePool(draft.Identity, draft.KeyEnvs[slot], action.Value, name, secret);
        return language[result.MessageKey];
    }

    private async Task<OperationResult> EditAsync(ProfileSettings? old, CancellationToken token)
    {
        var name = await Input("Name", old?.Name ?? "", token);
        var url = await Input("Url", old?.Url ?? "http://127.0.0.1:5150/go/v1", token);
        var upstream = await Input("Upstream", old?.UpstreamBaseUrl ?? "https://opencode.ai/inference/go/v1/", token);
        var mode = Enum.Parse<ClientMode>(await Input("Mode", old?.Compatibility.ToString() ?? "Auto", token), true);
        var quota = Enum.Parse<QuotaSource>(await Input("Quota", old?.Quota.ToString() ?? "Headers", token), true);
        var timeout = int.Parse(await Input("Timeout", (old?.RequestTimeoutMinutes ?? 30).ToString(), token));
        var pause = int.Parse(await Input("Pause", (old?.CooldownSeconds ?? 60).ToString(), token));
        var secret = old == null || old.UpstreamBaseUrl != upstream
            ? await Input("Secret", "", token, true) : null;
        if (!await Confirm(token)) throw new OperationCanceledException();
        return manager.Save(old?.Identity, new ProfileEdit(name, url, upstream, mode, quota, timeout, pause), secret);
    }

    private async Task<bool> Confirm(CancellationToken token)
    {
        terminal.Show(T("Confirm"));
        return (await terminal.ReadAsync(token)).Key == ConsoleKey.Enter;
    }

    private async Task<string> Input(string field, string initial, CancellationToken token, bool secret = false)
    {
        var value = new StringBuilder(initial);
        while (true)
        {
            terminal.Show(T(field) + "\n" + (secret ? new string('*', Math.Min(32, value.Length)) : value.ToString()) + "\n" + T("Input"));
            var key = await terminal.ReadAsync(token);
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Enter) return value.ToString();
            if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
            if (key.Key == ConsoleKey.U && key.Modifiers.HasFlag(ConsoleModifiers.Control)) value.Clear();
            if (!char.IsControl(key.KeyChar) && value.Length < 4096) value.Append(key.KeyChar);
        }
    }
}
