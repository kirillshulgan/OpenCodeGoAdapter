namespace OpenCodeGoAdapter.UI;

/// <summary>
/// Shared state indicating whether the interactive Dashboard
/// currently owns the console.
/// </summary>
public sealed class ConsoleUiState
{
    private volatile bool _isDashboardActive;

    public bool IsDashboardActive => _isDashboardActive;

    public void SetDashboardActive(bool value)
    {
        _isDashboardActive = value;
    }
}