using System.Globalization;

namespace OpenCodeGoAdapter.UI;

internal static class DisplayText
{
    internal static string Model(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "—";

        var text = new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        var info = new StringInfo(text);
        return info.LengthInTextElements > 24 ? info.SubstringByTextElements(0, 23) + "…" : text;
    }
}
