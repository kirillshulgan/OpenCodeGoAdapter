using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.Proxy;

namespace OpenCodeGoAdapter.UI.Screens;

public sealed class ConnectionScreen(
    CredentialService credentials,
    ConnectionTerminal terminal,
    LocalizationService language,
    ConsoleSettingsService settings,
    IProviderChecks checks,
    RouteOverview routes)
{
    private enum Item { Local, Generate, Copy, Upstream, Storage, Save, Check, Folder, Delete }

    private string T(string key) => language["Connection." + key];

    // True means that the host should continue running.
    public async Task<bool> ShowAsync(bool firstRun, string listenUrl, CancellationToken token)
    {
        var items = Enum.GetValues<Item>()
            .Where(item => !firstRun || item is not (Item.Check or Item.Delete))
            .ToArray();
        var draft = credentials.Saved;
        var index = credentials.LocalFromEnvironment ? Array.IndexOf(items, Item.Upstream) : 0;
        var notice = "";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string Field(string? value, bool fromEnv) => fromEnv ? T("Environment") :
                value == null ? T("MissingKey") : "********";
            var page = new StringBuilder()
                .AppendLine("OpenCode Go Adapter    /    " + T(firstRun ? "First" : "Title"))
                .AppendLine(listenUrl.TrimEnd('/') + "/v1")
                .AppendLine(language["Route." + settings.Current.PrimaryRouteMode])
                .AppendLine(routes.HostStatus)
                .AppendLine(credentials.Location).AppendLine();

            for (var i = 0; i < items.Length; i++)
            {
                var value = items[i] switch
                {
                    Item.Local => Field(draft.AdapterKey, credentials.LocalFromEnvironment),
                    Item.Upstream => Field(draft.UpstreamApiKey, credentials.UpstreamFromEnvironment),
                    Item.Storage => T(draft.Protection.ToString()),
                    _ => ""
                };
                page.Append(i == index ? " > " : "   ").Append(T(items[i].ToString())).Append("   ").AppendLine(value);
            }
            if (draft.Protection == CredentialProtection.PlainText)
                page.AppendLine(T("Warning"));
            if (credentials.ReadFailed)
                page.AppendLine(T("ReadFailed"));
            if (draft != credentials.Saved)
                page.AppendLine(language["Settings.UnsavedChanges"]);
            page.AppendLine().AppendLine(T("Keys")).AppendLine(notice);
            terminal.Show(page.ToString());
            var key = (await terminal.ReadAsync(token)).Key;
            notice = "";
            if (key == ConsoleKey.Escape)
            {
                if (draft != credentials.Saved && !await Confirm("Discard", token))
                    continue;
                return !firstRun;
            }
            if (key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
            {
                index = (index + (key == ConsoleKey.UpArrow ? -1 : 1) + items.Length) % items.Length;
                continue;
            }

            try
            {
                if (key == ConsoleKey.F6)
                {
                    var next = language.CurrentLanguage == "ru" ? "en" : "ru";
                    await settings.SaveAsync(settings.Current with { Language = next }, token);
                    language.SetLanguage(next);
                    continue;
                }
                if (key is not (ConsoleKey.Enter or ConsoleKey.F2 or ConsoleKey.F5))
                    continue;

                var item = key switch
                {
                    ConsoleKey.F2 => Item.Generate,
                    ConsoleKey.F5 => Item.Save,
                    _ => items[index]
                };
                if ((item is Item.Local or Item.Generate && credentials.LocalFromEnvironment) ||
                    (item == Item.Upstream && credentials.UpstreamFromEnvironment))
                {
                    notice = T("Locked");
                    continue;
                }

                switch (item)
                {
                    case Item.Local:
                    case Item.Upstream:
                        var input = await ReadSecret(item, token);
                        if (input == null)
                            break;
                        if (!CredentialService.IsValid(input))
                        {
                            notice = T("Invalid");
                            break;
                        }
                        draft = item == Item.Local ? draft with { AdapterKey = input } :
                            draft with { UpstreamApiKey = input };
                        index = Array.IndexOf(items, item == Item.Local ? Item.Upstream : Item.Storage);
                        break;
                    case Item.Generate:
                        if (draft.AdapterKey != null && !await Confirm("Replace", token))
                            break;
                        draft = draft with { AdapterKey = CredentialService.GenerateLocalKey() };
                        index = Array.IndexOf(items, Item.Copy);
                        notice = T("Generated");
                        break;
                    case Item.Copy:
                        var local = credentials.LocalFromEnvironment ? credentials.LocalKey : draft.AdapterKey;
                        if (string.IsNullOrEmpty(local))
                        {
                            notice = T("MissingKey");
                            break;
                        }
                        if (local == credentials.UpstreamKey || local == draft.UpstreamApiKey)
                        {
                            notice = T("Invalid");
                            break;
                        }
                        if (await Confirm("Clipboard", token))
                        {
                            await terminal.CopyLocalKeyAsync(local, token);
                            notice = T("Copied");
                        }
                        break;
                    case Item.Storage:
                        if (!OperatingSystem.IsWindows())
                        {
                            notice = T("WindowsOnly");
                            break;
                        }
                        draft = draft with { Protection = draft.Protection == CredentialProtection.WindowsDpapi
                            ? CredentialProtection.PlainText : CredentialProtection.WindowsDpapi };
                        break;
                    case Item.Save:
                        if (credentials.ReadFailed)
                        {
                            notice = T("ReadFailed");
                            break;
                        }
                        if (draft == credentials.Saved && !firstRun)
                        {
                            notice = T("Unchanged");
                            break;
                        }
                        if (draft.Protection == CredentialProtection.PlainText && !await Confirm("Warning", token))
                            break;
                        var save = credentials.TrySave(draft);
                        notice = language[save.MessageKey];
                        if (!save.Succeeded) break;
                        if (firstRun)
                            return true;
                        draft = credentials.Saved;
                        break;
                    case Item.Check:
                        if (draft != credentials.Saved)
                        {
                            notice = language["Settings.UnsavedChanges"];
                            break;
                        }
                        var route = settings.Current.PrimaryRouteMode;
                        if (route is not (RouteMode.Direct or RouteMode.AdapterHost))
                        {
                            notice = language["Route.Invalid"];
                            break;
                        }
                        terminal.Show(T("Checking"));
                        var result = await ConnectionCheck.CheckModelsAsync(route, credentials, checks, token);
                        notice = result.HttpStatus is int status ? language.Format(result.MessageKey, status)
                            : language[result.MessageKey];
                        break;
                    case Item.Folder:
                        terminal.OpenFolder(Path.GetDirectoryName(credentials.Location)!);
                        break;
                    case Item.Delete:
                        if (await Confirm("DeleteConfirm", token))
                        {
                            credentials.Delete();
                            return false;
                        }
                        break;
                }
            }
            catch (ArgumentException) { notice = T("Invalid"); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { notice = T("Timeout"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
                or HttpRequestException or Win32Exception or PlatformNotSupportedException or InvalidOperationException)
            {
                notice = T("Failed");
            }
        }
    }

    private async Task<bool> Confirm(string key, CancellationToken token)
    {
        terminal.Show($"{T(key)}\n\nEnter — {language["Common.Confirm"]}   Esc — {language["Common.Cancel"]}");
        return (await terminal.ReadAsync(token)).Key == ConsoleKey.Enter;
    }

    private async Task<string?> ReadSecret(Item field, CancellationToken token)
    {
        terminal.Show($"{T(field.ToString())}\n{T("Input")}");
        var value = new StringBuilder();
        while (true)
        {
            var key = await terminal.ReadAsync(token);
            if (key.Key == ConsoleKey.Escape)
                return null;
            if (key.Key == ConsoleKey.Enter)
                return value.ToString();
            if (key.Key == ConsoleKey.Backspace && value.Length != 0)
                value.Length--;
            else if (!char.IsControl(key.KeyChar) && value.Length <= 4096)
                value.Append(key.KeyChar);
        }
    }
}
