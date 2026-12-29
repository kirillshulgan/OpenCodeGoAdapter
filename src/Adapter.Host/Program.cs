using OpenCodeGoAdapter;
using OpenCodeGoAdapter.Host;

if (args is ["--version"])
{
    Console.WriteLine(AdapterVersion.Value);
    return 0;
}

if (args is ["--help"])
{
    Console.WriteLine("AdapterHost [--config FILE] | --version | --help");
    Console.WriteLine($"Default: {HostSettings.DefaultUrl}. Set ADAPTERHOST_CONFIG or pass --config.");
    return 0;
}

HostSettings settings;
try
{
    settings = HostSettings.Load(args);
}
catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException
    or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine("Invalid AdapterHost configuration. Check the file and arguments. See --help.");
    return 2;
}

try
{
    await HostApplication.RunAsync(settings, Console.Out, CancellationToken.None);
    return 0;
}
catch (Exception)
{
    // Never print configuration, request data or exception messages to service logs.
    Console.Error.WriteLine("AdapterHost failed to run. Check the listener address and port availability.");
    return 1;
}
