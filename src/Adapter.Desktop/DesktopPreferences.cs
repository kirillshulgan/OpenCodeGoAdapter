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
    public bool CloseToTray { get; private set; }
    public bool MinimizeToTray { get; private set; }
    public bool StartInTray { get; private set; }
    public bool Invalid { get; private set; }

    public async Task LoadAsync()
    {
        try
        {
            var document = JsonNode.Parse(await File.ReadAllTextAsync(_file)) as JsonObject ?? throw new JsonException();
            var dark = document["Theme"]?.GetValue<string>() switch
            {
                "Dark" => true, "Light" or null => false, _ => throw new JsonException()
            };
            bool ReadFlag(string name) => !document.TryGetPropertyValue(name, out var node)
                ? false : node?.GetValue<bool>() ?? throw new JsonException();
            var close = ReadFlag(nameof(CloseToTray));
            var minimize = ReadFlag(nameof(MinimizeToTray));
            var start = ReadFlag(nameof(StartInTray));
            _document = document;
            Dark = dark;
            CloseToTray = close;
            MinimizeToTray = minimize;
            StartInTray = start;
            Invalid = false;
        }
        catch (FileNotFoundException)
        {
            _document = new();
            Invalid = Dark = CloseToTray = MinimizeToTray = StartInTray = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            Invalid = true;
            CloseToTray = MinimizeToTray = StartInTray = false;
        }
    }

    public async Task SaveAsync(bool? dark = null, bool? closeToTray = null, bool? minimizeToTray = null,
        bool? startInTray = null)
    {
        if (Invalid) throw new InvalidOperationException();
        var next = (JsonObject)_document.DeepClone();
        if (dark.HasValue) next["Theme"] = dark.Value ? "Dark" : "Light";
        if (closeToTray.HasValue) next[nameof(CloseToTray)] = closeToTray.Value;
        if (minimizeToTray.HasValue) next[nameof(MinimizeToTray)] = minimizeToTray.Value;
        if (startInTray.HasValue) next[nameof(StartInTray)] = startInTray.Value;
        var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, next.ToJsonString());
            File.Move(temporary, _file, true);
            _document = next;
            Dark = dark ?? Dark;
            CloseToTray = closeToTray ?? CloseToTray;
            MinimizeToTray = minimizeToTray ?? MinimizeToTray;
            StartInTray = startInTray ?? StartInTray;
        }
        finally { File.Delete(temporary); }
    }
}
