using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;

namespace OpenCodeGoAdapter.Localization;

/// <summary>
/// Предоставляет локализованные сообщения приложения.
/// </summary>
public sealed class LocalizationService
{
    private const string DefaultLanguage = "en";

    private readonly ILogger<LocalizationService> _logger;

    private readonly FrozenDictionary<
        string,
        FrozenDictionary<string, string>> _translations;

    private string _currentLanguage = DefaultLanguage;

    /// <summary>
    /// Инициализирует сервис локализации.
    /// </summary>
    public LocalizationService(
        ILogger<LocalizationService> logger)
    {
        _logger = logger;

        _translations = LoadTranslations();

        ValidateTranslations();
    }

    /// <summary>
    /// Текущий язык интерфейса.
    /// </summary>
    public string CurrentLanguage =>
        Volatile.Read(ref _currentLanguage);

    /// <summary>
    /// Количество доступных языков.
    /// </summary>
    public int LanguageCount => _translations.Count;

    /// <summary>
    /// Список доступных языков.
    /// </summary>
    public IReadOnlyList<string> AvailableLanguages =>
        _translations.Keys
            .OrderBy(language => language)
            .ToArray();

    /// <summary>
    /// Событие изменения языка интерфейса.
    /// </summary>
    public event Action<string>? LanguageChanged;

    /// <summary>
    /// Возвращает перевод по ключу.
    /// </summary>
    public string this[string key] => Get(key);

    /// <summary>
    /// Устанавливает язык интерфейса.
    /// </summary>
    public bool SetLanguage(string language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return false;

        var normalized = language
            .Trim()
            .ToLowerInvariant();

        if (!_translations.ContainsKey(normalized))
        {
            _logger.LogWarning(
                "{Message}",
                Format(
                    "Localization.UnsupportedLanguage",
                    normalized));

            return false;
        }

        var previousLanguage = Interlocked.Exchange(
            ref _currentLanguage,
            normalized);

        if (string.Equals(
            previousLanguage,
            normalized,
            StringComparison.Ordinal))
        {
            return true;
        }

        NotifyLanguageChanged(normalized);

        return true;
    }

    /// <summary>
    /// Проверяет наличие указанного языка.
    /// </summary>
    public bool IsLanguageSupported(string language)
    {
        return !string.IsNullOrWhiteSpace(language)
               && _translations.ContainsKey(
                   language.Trim());
    }

    /// <summary>
    /// Возвращает перевод на текущем языке.
    /// </summary>
    public string Get(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return GetTranslation(
            CurrentLanguage,
            key);
    }

    /// <summary>
    /// Возвращает перевод на указанном языке,
    /// не изменяя текущий язык интерфейса.
    /// </summary>
    public string Get(
        string key,
        string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);

        return GetTranslation(
            language.Trim(),
            key);
    }

    /// <summary>
    /// Возвращает форматированное локализованное сообщение.
    /// </summary>
    public string Format(
        string key,
        params object?[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var language = CurrentLanguage;

        var template = GetTranslation(
            language,
            key);

        try
        {
            return string.Format(
                GetCulture(language),
                template,
                args);
        }
        catch (FormatException)
        {
            _logger.LogWarning(
                "Invalid localization format: {Key}",
                key);
        }

        // При ошибке используем английский шаблон.
        if (!string.Equals(
            language,
            DefaultLanguage,
            StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var fallback = GetTranslation(
                    DefaultLanguage,
                    key);

                return string.Format(
                    CultureInfo.InvariantCulture,
                    fallback,
                    args);
            }
            catch (FormatException)
            {
                // Некорректен и резервный шаблон.
            }
        }

        // Не прерываем выполнение приложения
        // из-за ошибки в переводе.
        return key;
    }

    /// <summary>
    /// Проверяет наличие перевода на текущем языке.
    /// </summary>
    public bool HasTranslation(string key)
    {
        return HasTranslation(
            key,
            CurrentLanguage);
    }

    /// <summary>
    /// Проверяет наличие перевода на конкретном языке.
    /// Резервная локализация не учитывается.
    /// </summary>
    public bool HasTranslation(
        string key,
        string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);

        return _translations.TryGetValue(
                   language,
                   out var dictionary)
               && dictionary.ContainsKey(key);
    }

    /// <summary>
    /// Возвращает количество переводов выбранного языка.
    /// </summary>
    public int GetTranslationCount(string language)
    {
        return _translations.TryGetValue(
            language,
            out var dictionary)
                ? dictionary.Count
                : 0;
    }

    /// <summary>
    /// Возвращает отсутствующие ключи относительно
    /// базового английского словаря.
    /// </summary>
    public IReadOnlyList<string> GetMissingKeys(
        string language)
    {
        var defaultDictionary =
            _translations[DefaultLanguage];

        if (!_translations.TryGetValue(
            language,
            out var dictionary))
        {
            return defaultDictionary.Keys
                .OrderBy(key => key)
                .ToArray();
        }

        return defaultDictionary.Keys
            .Except(
                dictionary.Keys,
                StringComparer.Ordinal)
            .OrderBy(key => key)
            .ToArray();
    }

    /// <summary>
    /// Получает перевод с поддержкой резервного языка.
    /// </summary>
    private string GetTranslation(
        string language,
        string key)
    {
        if (_translations.TryGetValue(
                language,
                out var dictionary)
            && dictionary.TryGetValue(
                key,
                out var translatedValue))
        {
            return translatedValue;
        }

        if (_translations[DefaultLanguage]
            .TryGetValue(
                key,
                out var fallbackValue))
        {
            return fallbackValue;
        }

        // Если перевод вообще отсутствует,
        // отображаем сам ключ.
        return key;
    }

    /// <summary>
    /// Загружает доступные словари локализации.
    /// </summary>
    private FrozenDictionary<
        string,
        FrozenDictionary<string, string>> LoadTranslations()
    {
        var translations =
            new Dictionary<
                string,
                FrozenDictionary<string, string>>(
                    StringComparer.OrdinalIgnoreCase);

        var directory = Path.Combine(
            AppContext.BaseDirectory,
            "Localization");

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException(
                $"Localization directory not found: {directory}");
        }

        var files = Directory.EnumerateFiles(
            directory,
            "*.json",
            SearchOption.TopDirectoryOnly);

        foreach (var file in files)
        {
            var language = Path
                .GetFileNameWithoutExtension(file)
                .ToLowerInvariant();

            try
            {
                var dictionary = LoadDictionary(file);

                if (dictionary.Count == 0)
                {
                    _logger.LogWarning(
                        "Empty localization dictionary: {Language}",
                        language);

                    continue;
                }

                translations[language] = dictionary;
            }
            catch (JsonException)
            {
                _logger.LogWarning(
                    "Invalid localization JSON: {Language}",
                    language);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(
                    "Cannot read localization file " +
                    "{Language}: {ErrorType}",
                    language,
                    ex.GetType().Name);
            }
            catch (UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    "Access to localization file denied: " +
                    "{Language}",
                    language);
            }
        }

        if (!translations.ContainsKey(DefaultLanguage))
        {
            throw new InvalidOperationException(
                "The default English localization " +
                "dictionary is missing or invalid.");
        }

        return translations.ToFrozenDictionary(
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Загружает отдельный JSON-словарь.
    /// </summary>
    private static FrozenDictionary<string, string>
        LoadDictionary(string filePath)
    {
        using var stream = File.OpenRead(filePath);

        using var document = JsonDocument.Parse(
            stream,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

        if (document.RootElement.ValueKind
            != JsonValueKind.Object)
        {
            throw new JsonException(
                "Localization JSON must be an object.");
        }

        var dictionary = new Dictionary<string, string>(
            StringComparer.Ordinal);

        foreach (var property in
                 document.RootElement.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name))
                continue;

            if (property.Value.ValueKind !=
                JsonValueKind.String)
            {
                throw new JsonException(
                    "Localization values must be strings.");
            }

            var value = property.Value.GetString();

            if (string.IsNullOrWhiteSpace(value))
                continue;

            if (!dictionary.TryAdd(
                property.Name,
                value))
            {
                throw new JsonException(
                    $"Duplicate localization key: {property.Name}");
            }
        }

        return dictionary.ToFrozenDictionary(
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Проверяет полноту словарей локализации.
    /// </summary>
    private void ValidateTranslations()
    {
        foreach (var language in _translations.Keys)
        {
            if (string.Equals(
                language,
                DefaultLanguage,
                StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var missingKeys = GetMissingKeys(language);

            if (missingKeys.Count == 0)
                continue;

            _logger.LogWarning(
                "Localization '{Language}' contains " +
                "{Count} missing translations.",
                language,
                missingKeys.Count);

            foreach (var key in missingKeys)
            {
                _logger.LogDebug(
                    "Missing translation: {Language} / {Key}",
                    language,
                    key);
            }
        }
    }

    /// <summary>
    /// Возвращает культуру для форматирования чисел и дат.
    /// </summary>
    private static CultureInfo GetCulture(
        string language)
    {
        try
        {
            return language switch
            {
                "ru" => CultureInfo.GetCultureInfo("ru-RU"),

                "en" => CultureInfo.GetCultureInfo("en-US"),

                _ => CultureInfo.GetCultureInfo(language)
            };
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    /// <summary>
    /// Уведомляет подписчиков об изменении языка.
    /// </summary>
    private void NotifyLanguageChanged(
        string language)
    {
        var handlers = LanguageChanged;

        if (handlers is null)
            return;

        foreach (Action<string> handler
                 in handlers.GetInvocationList())
        {
            try
            {
                handler(language);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    "Language change handler failed: {ErrorType}",
                    ex.GetType().Name);
            }
        }
    }
}