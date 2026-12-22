namespace OpenCodeGoAdapter.UI;

public sealed class ActionConfirmation
{
    private ConsoleInputAction _pending;

    public string? Prompt => _pending switch
    {
        ConsoleInputAction.ClearHistory => "Dashboard.ClearPrompt",
        ConsoleInputAction.ResetSettings => "Settings.ResetConfirmation",
        ConsoleInputAction.ExitApplication => "Common.ExitConfirmation",
        ConsoleInputAction.ToggleDisplayMode => "Dashboard.ConsolePrompt",
        _ => null
    };

    public ConsoleInputAction Resolve(ConsoleInputAction action)
    {
        if (Prompt is null)
        {
            _pending = action;
            return Prompt is null ? action : ConsoleInputAction.None;
        }

        var pending = _pending;
        if (action is ConsoleInputAction.Back or ConsoleInputAction.Activate)
            _pending = ConsoleInputAction.None;

        return action == ConsoleInputAction.Activate ? pending : ConsoleInputAction.None;
    }
}
