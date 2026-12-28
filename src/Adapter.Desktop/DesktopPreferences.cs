using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCodeGoAdapter.Configuration;

namespace Adapter.Desktop;

public sealed class DesktopPreferences(ApplicationPaths paths)
{
    private readonly string _file = Path.Combine(paths.DirectoryPath, "desktopsettings.json");
    private JsonObject _document = new();

    public string DirectoryPath => paths.DirectoryPath;
    public bool Dark { get; private set; }
    public bool Invalid { get; private set; }

    public async Task LoadAsync()
    {
        try
        {
            _document = JsonNode.Parse(await File.ReadAllTextAsync(_file)) as JsonObject ?? throw new JsonException();
            Dark = _document["Theme"]?.GetValue<string>() switch
            {
                "Dark" => true, "Light" or null => false, _ => throw new JsonException()
            };
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Invalid = true;
        }
    }

    public async Task SaveAsync(bool dark)
    {
        if (Invalid) throw new InvalidOperationException();
        var next = (JsonObject)_document.DeepClone();
        next["Theme"] = dark ? "Dark" : "Light";
        var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, next.ToJsonString());
            File.Move(temporary, _file, true);
            _document = next;
            Dark = dark;
        }
        finally { File.Delete(temporary); }
    }
}
