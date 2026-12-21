# История изменений (Changelog)

Все заметные изменения в проекте документируются в этом файле.
Формат версионирования основан на [Semantic Versioning](https://semver.org/).

## [1.0.0] - 2026-12-21

### Добавлено
- Реализован HTTP Reverse Proxy для OpenCode Go API.
- Добавлен алгоритм **Conversation Anchor** для детерминированного вычисления `x-opencode-session` на основе корня диалога Visual Studio.
- Поддержка многошаговых вызовов инструментов (Agent Mode & Tool Calling).
- Защита локального эндпоинта через Bearer-токен с валидацией `FixedTimeEquals`.
- Конфигурация через `appsettings.json` со строгой валидацией настроек при старте (`ValidateOnStart`).
- Потоковая ретрансляция Server-Sent Events (SSE).