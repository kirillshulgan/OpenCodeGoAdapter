using Microsoft.Extensions.Options;
using OpenCodeGoAdapter.Configuration;
using OpenCodeGoAdapter.Localization;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OpenCodeGoAdapter.UI.Screens;

public sealed class HelpScreen(LocalizationService language, IOptions<OpenCodeAdapterOptions> options)
{
    public IRenderable Render()
    {
        var lines = new List<IRenderable> { new Rule(language["Help.Title"]) };
        void Line(string key) => lines.Add(new Text(language["Help." + key]));

        Line("Screens");
        Line("Actions");
        Line("Controls");
        Line("Navigation");
        Line("Editing");
        lines.Add(new Rule(language["Settings.LogMode"]));
        Line("Modes");
        Line("Diagnostics");
        lines.Add(new Rule(language["Statistics.Title"]));
        Line("Load");
        Line("Outcomes");
        Line("Tokens");
        Line("Timing");
        Line("Speed");
        Line("Tools");
        lines.Add(new Rule(language["Sessions.Title"]));
        Line("Anchor");
        Line("Limitations");
        Line("Fallback");
        lines.Add(new Rule(language["Help.VisualStudioTitle"]));
        Line("VisualStudioProvider");
        Line("VisualStudioEndpoint");
        if (options.Value.Profiles.Length == 0)
            lines.Add(new Text(language.Format("Help.VisualStudioUrl", options.Value.ApiBaseUrl)));
        foreach (var profile in options.Value.Profiles.Where(p => p.Settings.Enabled))
            lines.Add(new Text($"{profile.Settings.Label}  {profile.Settings.Url}"));
        Line("VisualStudioKey");
        Line("VisualStudioModel");
        return new Rows(lines);
    }
}
