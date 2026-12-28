using OpenCodeGoAdapter.Configuration;

namespace OpenCodeGoAdapter.Logging;

/// <summary>
/// Потокобезопасный ограниченный журнал событий.
/// </summary>
public sealed class LogBuffer : IDisposable
{
    private readonly object _syncRoot = new();

    private readonly Queue<AdapterLogEntry> _entries = new();

    private readonly ConsoleSettingsService _settingsService;

    private int _capacity;
    private long _revision;
    private AdapterLogEntry? _lastError;

    public long Revision { get { lock (_syncRoot) return _revision; } }

    public AdapterLogEntry? LastError
    {
        get
        {
            lock (_syncRoot)
                return _lastError;
        }
    }

    private void RemoveOldest()
    {
        if (ReferenceEquals(_entries.Dequeue(), _lastError))
            _lastError = null;
    }

    public LogBuffer(
        ConsoleSettingsService settingsService)
    {
        _settingsService = settingsService;

        _capacity = settingsService
            .Current
            .MaxLogEntries;

        _settingsService.SettingsChanged +=
            OnSettingsChanged;
    }

    /// <summary>
    /// Текущее количество записей.
    /// </summary>
    public int Count
    {
        get
        {
            lock (_syncRoot)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Максимальное количество хранимых записей.
    /// </summary>
    public int Capacity
    {
        get
        {
            lock (_syncRoot)
            {
                return _capacity;
            }
        }
    }

    /// <summary>
    /// Добавляет событие в журнал.
    /// </summary>
    public void Add(AdapterLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_syncRoot)
        {
            while (_entries.Count >= _capacity)
            {
                RemoveOldest();
            }

            _entries.Enqueue(entry);
            _revision++;
            if (entry.Level >= LogLevel.Error)
                _lastError = entry;
        }
    }

    /// <summary>
    /// Возвращает снимок всего журнала.
    /// </summary>
    public IReadOnlyList<AdapterLogEntry> GetSnapshot()
    {
        lock (_syncRoot)
        {
            return _entries.ToArray();
        }
    }

    /// <summary>
    /// Возвращает указанное количество последних записей.
    /// </summary>
    public IReadOnlyList<AdapterLogEntry> GetLast(int count)
    {
        if (count <= 0)
            return Array.Empty<AdapterLogEntry>();

        lock (_syncRoot)
        {
            return _entries
                .TakeLast(count)
                .ToArray();
        }
    }

    /// <summary>
    /// Очищает журнал событий.
    /// </summary>
    public void Clear()
    {
        lock (_syncRoot)
        {
            _entries.Clear();
            _lastError = null;
            _revision++;
        }
    }

    /// <summary>
    /// Изменяет максимальный размер журнала.
    /// </summary>
    public void Resize(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacity));
        }

        lock (_syncRoot)
        {
            if (_capacity == capacity) return;
            _capacity = capacity;
            _revision++;

            while (_entries.Count > _capacity)
            {
                RemoveOldest();
            }
        }
    }

    private void OnSettingsChanged(
        ConsoleSettings settings)
    {
        Resize(settings.MaxLogEntries);
    }

    public void Dispose()
    {
        _settingsService.SettingsChanged -=
            OnSettingsChanged;
    }
}
