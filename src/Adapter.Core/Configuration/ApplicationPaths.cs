namespace OpenCodeGoAdapter.Configuration;

public sealed class ApplicationPaths(string directory)
{
    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public string CredentialsPath => Path.Combine(DirectoryPath, "credentials.json");
    public string HostConnectionPath => Path.Combine(DirectoryPath, "hostconnection.json");
    public string SettingsPath => Path.Combine(DirectoryPath, "consolesettings.json");

    public static ApplicationPaths ForCurrentUser()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
            throw new InvalidOperationException("LocalApplicationData is unavailable.");

        return new ApplicationPaths(Path.Combine(root, "OpenCodeGoAdapter"));
    }
}
