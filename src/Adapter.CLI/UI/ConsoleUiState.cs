namespace OpenCodeGoAdapter.UI;

/// <summary>
/// Shared state indicating whether the interactive Dashboard
/// currently owns the console.
/// </summary>
public sealed class ConsoleUiState
{
    private readonly object _gate = new();
    internal event Action<bool>? DashboardChanged;

    public void WriteWhenInactive(Action write)
    {
        lock (_gate)
        {
            if (!_isDashboardActive)
                write();
        }
    }

    private volatile bool _isDashboardActive;

    public bool IsDashboardActive => _isDashboardActive;

    public void SetDashboardActive(bool value)
    {
        lock (_gate)
        {
            _isDashboardActive = value;
            DashboardChanged?.Invoke(value);
        }
    }
}
