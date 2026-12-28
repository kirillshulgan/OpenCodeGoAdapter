using OpenCodeGoAdapter.Credentials;
using OpenCodeGoAdapter.Localization;
using OpenCodeGoAdapter.UI.Screens;

namespace OpenCodeGoAdapter.Hosting;

public static class ConsoleStartup
{
    public static async Task<bool> SetupAsync(IServiceProvider services, string url, CancellationToken token)
    {
        var language = services.GetRequiredService<LocalizationService>();
        var credentials = services.GetRequiredService<CredentialService>();
        if (credentials.ReadFailed || Console.IsInputRedirected || Console.IsOutputRedirected ||
            (credentials.LocalFromEnvironment && !CredentialService.IsValid(credentials.LocalKey)) ||
            (credentials.UpstreamFromEnvironment && !CredentialService.IsValid(credentials.UpstreamKey)) ||
            (credentials.LocalFromEnvironment && credentials.UpstreamFromEnvironment))
        {
            Console.Error.WriteLine(language[credentials.ReadFailed ? "Connection.ReadFailed" : "Connection.Missing"]);
            Environment.ExitCode = 1;
            return false;
        }

        var saved = await services.GetRequiredService<ConnectionScreen>().ShowAsync(true, url, token);
        Console.Clear();
        if (saved) Console.WriteLine(language["Connection.Saved"]);
        return saved;
    }
}
