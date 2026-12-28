using System.Reflection;

namespace OpenCodeGoAdapter;

public static class AdapterVersion
{
    public static string Value { get; } = typeof(AdapterVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static string UserAgent => $"OpenCodeGoAdapter/{Value}";
}
