namespace OpenCodeGoAdapter.UI;

/// <summary>
/// High-level console UI actions.
/// </summary>
public enum ConsoleInputAction
{
    None = 0,

    NavigateUp,
    NavigateDown,
    NavigateLeft,
    NavigateRight,
    PageUp,
    PageDown,

    Activate,
    ToggleValue,
    Back,

    ShowHelp,
    ShowSettings,
    ShowSessions,
    ShowStatistics,

    ClearHistory,
    ToggleLanguage,
    TogglePause,
    ToggleDisplayMode,
    ResetSettings,
    ExitApplication,
    ShowConnection,
    ShowProfiles
}

/// <summary>
/// Reads and maps console keys without storing global UI state.
/// </summary>
public sealed class KeyboardHandler
{
    /// <summary>
    /// Attempts to read one available key without blocking.
    /// </summary>
    public bool TryReadAction(out ConsoleInputAction action)
    {
        action = ConsoleInputAction.None;

        if (Console.IsInputRedirected)
        {
            return false;
        }

        try
        {
            if (!Console.KeyAvailable)
            {
                return false;
            }

            var key = Console.ReadKey(intercept: true);

            action = MapKey(key);

            return action != ConsoleInputAction.None;
        }
        catch (InvalidOperationException)
        {
            // Console input became unavailable.
            return false;
        }
        catch (IOException)
        {
            // Console input was closed or redirected.
            return false;
        }
    }

    /// <summary>
    /// Maps a console key to a UI action.
    /// Kept separate to simplify future unit testing.
    /// </summary>
    public static ConsoleInputAction MapKey(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.K && key.Modifiers == ConsoleModifiers.Control)
            return ConsoleInputAction.ShowConnection;

        return key.Key switch
        {
            ConsoleKey.P => ConsoleInputAction.ShowProfiles,
            ConsoleKey.UpArrow =>
                ConsoleInputAction.NavigateUp,

            ConsoleKey.DownArrow =>
                ConsoleInputAction.NavigateDown,

            ConsoleKey.LeftArrow =>
                ConsoleInputAction.NavigateLeft,

            ConsoleKey.RightArrow =>
                ConsoleInputAction.NavigateRight,

            ConsoleKey.PageUp =>
                ConsoleInputAction.PageUp,

            ConsoleKey.PageDown =>
                ConsoleInputAction.PageDown,

            ConsoleKey.Enter =>
                ConsoleInputAction.Activate,

            ConsoleKey.Spacebar =>
                ConsoleInputAction.ToggleValue,

            ConsoleKey.Escape =>
                ConsoleInputAction.Back,

            ConsoleKey.F1 =>
                ConsoleInputAction.ShowHelp,

            ConsoleKey.F2 =>
                ConsoleInputAction.ShowSettings,

            ConsoleKey.F3 =>
                ConsoleInputAction.ShowSessions,

            ConsoleKey.F4 =>
                ConsoleInputAction.ShowStatistics,

            ConsoleKey.F5 =>
                ConsoleInputAction.ClearHistory,

            ConsoleKey.F6 =>
                ConsoleInputAction.ToggleLanguage,

            ConsoleKey.F7 =>
                ConsoleInputAction.TogglePause,

            ConsoleKey.F8 =>
                ConsoleInputAction.ToggleDisplayMode,

            ConsoleKey.F9 =>
                ConsoleInputAction.ResetSettings,

            ConsoleKey.F10 =>
                ConsoleInputAction.ExitApplication,

            ConsoleKey.F12 => ConsoleInputAction.ShowConnection,

            _ => ConsoleInputAction.None
        };
    }
}
