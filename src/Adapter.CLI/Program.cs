using Adapter.Server;
using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Logging;
using Spectre.Console;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;

if (args is ["--self-test"])
{
    await BuildCheck.RunAsync();
    AnsiConsole.WriteLine($"OK  {AdapterVersion.UserAgent}  /health  RU/EN");
    return;
}

var builder = WebApplication.CreateBuilder(args);
using var instance = new ApplicationInstance(builder.GetDataPaths);
if (instance.ExitCode != 0)
{
    Console.Error.WriteLine(instance.Error);
    Environment.ExitCode = instance.ExitCode;
    ((IDisposable)builder.Configuration).Dispose();
    return;
}

WebApplicationBuilder? initialBuilder = builder;
await using var server = new AdapterServer(
    () => Interlocked.Exchange(ref initialBuilder, null) ?? WebApplication.CreateBuilder(args),
    ConsoleHosting.AddAdapterConsole, ConsoleStartup.SetupAsync, instance.Paths);
var result = await server.StartAsync();
if (result.State == ServerState.Error)
{
    Console.Error.WriteLine(server.Language.Format(result.ErrorKey!, result.FailedAddress ?? ""));
    Environment.ExitCode = 1;
    return;
}
if (result.State != ServerState.Running) return;

var services = server.RunningServices!;
services.GetRequiredService<AdapterLogger>().Information("Connection.Shortcut");
var lifetime = services.GetRequiredService<IHostApplicationLifetime>();
var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
await stopping.Task;
await server.StopAsync();
