# OpenCode Go Adapter for Visual Studio 2026

Высокопроизводительный локальный шлюз-адаптер (Reverse Proxy), обеспечивающий интеграцию между **GitHub Copilot Chat в Visual Studio 2026** (механизм *Bring Your Own Model / Custom OpenAI Endpoint*) и API **OpenCode Go** (`https://opencode.ai/zen/go/v1/`).

Адаптер автоматически управляет жизненным циклом сессий диалогов и преобразует запросы Visual Studio в контекстные сессии OpenCode (`x-opencode-session`) без необходимости установки сторонних VSIX-расширений.

---

## Архитектура работы

```text
┌────────────────────────────────────────────────────────┐
│ Visual Studio 2026 (Copilot Chat / BYOM)               │
│                                                        │
│  [Чат 1: "Создай класс User"]  ──► HTTP POST           │
│  [Чат 2: "Напиши тесты"]      ──► HTTP POST           │
└──────────────────────────┬─────────────────────────────┘
                           │
                           ▼ http://127.0.0.1:5150/v1
┌────────────────────────────────────────────────────────┐
│ OpenCode Go Adapter                                    │
│                                                        │
│  1. Валидация локального ключа (AdapterKey)            │
│  2. Извлечение первого сообщения чата (Root Anchor)    │
│  3. Расчет детерминированного GUID сессии              │
│  4. Проксирование SSE-стрима ответа                    │
└──────────────────────────┬─────────────────────────────┘
                           │
                           ▼ https://opencode.ai/zen/go/v1/
┌────────────────────────────────────────────────────────┐
│ OpenCode Go API                                        │
│                                                        │
│  Чат 1 ──► x-opencode-session: 64294ae1-...            │
│  Чат 2 ──► x-opencode-session: 387f39e2-...            │
└────────────────────────────────────────────────────────┘
```

---

## Ключевые возможности

- **Автоматическое отслеживание сессий (Smart Session Resolver):** Вычисляет стабильный SessionId на основе корня цепочки сообщений.

    - Каждая новая вкладка чата получает свой изолированный контекст.

    - Поддерживается многошаговый режим агента (**Agent Mode** с Tool Calling) без потери сессии.

    - При переключении на старые диалоги из истории Visual Studio их `SessionId` восстанавливается автоматически.

- **Потоковая передача данных (SSE):** Прозрачное проксирование `text/event-stream` с нулевой задержкой вывода токенов.

- **Безопасная аутентификация:** Защита локального эндпоинта через Bearer-токен с проверкой за константное время (`CryptographicOperations.FixedTimeEquals`), исключающей timing-атаки.

- **Строгая типизация настроек:** Конфигурация через `appsettings.json` с валидацией обязательных полей при старте (`ValidateOnStart`).

---

## Требования

- **.NET 9.0 SDK** или новее.

- Visual Studio 2026 (версия с поддержкой Bring Your Own Model / Custom Models).

- Активный API-ключ OpenCode Go.

---

## Установка и настройка

### 1. Конфигурация (appsettings.json)

Создайте или отредактируйте файл appsettings.json в корне проекта:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "System.Net.Http": "Warning"
    }
  },
  "OpenCodeAdapter": {
    "ListenUrl": "http://127.0.0.1:5150",
    "AdapterKey": "sk-local-adapter-secret-key-123",
    "UpstreamApiKey": "your-actual-opencode-api-key",
    "UpstreamBaseUrl": "https://opencode.ai/zen/go/v1/"
  }
}
```

#### Описание параметров:

| Параметр | Описание | Обязательный |
| --- | --- | --- |
| `ListenUrl` | Локальный адрес и порт, на котором слушает адаптер. | Нет (по умолч. `http://127.0.0.1:5150`) |
| `AdapterKey` | Секретный токен для авторизации запросов от Visual Studio к локальному адаптеру. | **Да** |
| `UpstreamApiKey` | Ваш API-ключ от сервиса OpenCode Go. | **Да** |
| `UpstreamBaseUrl` | Базовый URL апстрим-сервиса OpenCode. | Нет (по умолч. `https://opencode.ai/zen/go/v1/`) |

> ***Совет по безопасности:*** *В продакшене передавайте* `UpstreamApiKey` *через переменную окружения* `OpenCodeAdapter__UpstreamApiKey`. 
*Для локальной разработки используйте .NET User Secrets.*

### 2. Запуск адаптера

```bash
# Перейдите в папку проекта
cd OpenCodeGoAdapter

# Запуск приложения
dotnet run -c Release
```

При успешном запуске в консоли отобразится:

```text
10:00:00 info: OpenCode Go Adapter is running at http://127.0.0.1:5150/v1
10:00:00 info: Microsoft.Hosting.Lifetime[14] Now listening on: http://127.0.0.1:5150
```

### 3. Настройка Visual Studio 2026

1. Откройте Visual Studio 2026.

2. Перейдите в настройки Copilot: **Tools** → **Options** → **GitHub** → **Copilot** → **Custom Models** (или окно управления моделями в интерфейсе чата).

3. Добавьте новую пользовательскую модель (**Add Custom Model / OpenAI-compatible endpoint**):
- **Base URL / Endpoint:** `http://127.0.0.1:5150/v1`
- **API Key:** значение поля `AdapterKey` из вашего `appsettings.json` (например, `sk-local-adapter-secret-key-123`).
- **Model Name:** укажите поддерживаемую модель OpenCode (или выберите из списка `/v1/models`).

4. Сохраните настройки и выберите добавленную модель в окне **Copilot Chat**.

---

## Доступные эндпоинты

| Метод | URL | Описание | Авторизация |
| --- | --- | --- | --- |
| `GET` | `/health` | Проверка жизнеспособности (Health check) адаптера | Не требуется |
| `GET` | `/v1/models` | Получение списка доступных моделей от OpenCode | Bearer Token |
| `POST` | `/v1/chat/completions` | Генерация ответов чата и поддержка функций (Agent Mode) | Bearer Token |

---

## Пример лога работы

```text
10:27:54 info: OpenCodeGoAdapter[0] Chat Session: 64294ae1-66d4-a358-5bc6-28b1d6b623f1
10:27:54 info: OpenCodeGoAdapter[0] POST /v1/chat/completions
10:27:55 info: OpenCodeGoAdapter[0] Upstream HTTP 200 for chat/completions
10:28:23 info: OpenCodeGoAdapter[0] Chat Session: 387f39e2-7f91-c8b0-bcdd-276416a63877 (Создан новый чат)
10:28:35 info: OpenCodeGoAdapter[0] Chat Session: 64294ae1-66d4-a358-5bc6-28b1d6b623f1 (Возврат к первому чату)
```

---

## Глубокий технический разбор (Under the Hood)

### 1. Почему не подошел заголовок `x-interaction-id`?

В процессе анализа трафика между Visual Studio 2026 и локальным адаптером было установлено:

- Заголовок `x-interaction-id` генерируется клиентом Stainless / Visual Studio на **каждый отдельный виток диалога (Turn ID / Roundtrip ID)**.
- При отправке 1-го сообщения в чат: `x-interaction-id: 3dec313a-...`
- При отправке 2-го сообщения в тот же чат: `x-interaction-id: d5eb4dcf-...`
- При вызове инструментов в режиме агента (Agent Step): `x-interaction-id: 3dec313a-...` (заголовок совпадает только внутри одного шага рассуждения).

> **Вывод:** Использование `x-interaction-id` в качестве сессии привело бы к разрыву контекста в **OpenCode Go** на каждом новом сообщении пользователя.

---

### 2. Алгоритм «Якоря корня диалога» (Conversation Anchor Algorithm)

Поскольку механизм **BYOM (Bring Your Own Model)** работает по стандартному stateless-протоколу 
OpenAI Chat Completions, Visual Studio передает в массиве `messages` полную историю диалога с каждым запросом.

#### Схема вычисления SessionId:

```text
[HTTP POST /v1/chat/completions]
         │
         ▼
[Чтение payload: messages[0..N]]
         │
         ▼
[Поиск первого сообщения с role == "user"]
         │
         ├─► Текстовый формат: content: "<current_datetime>2026-12-21T... Привет"
         └─► Мультимодальный формат: content: [{ type: "text", text: "..." }]
         │
         ▼
[Нормализация строки: "conversation-anchor:" + raw_content]
         │
         ▼
[SHA-256 Хеширование (32 байта)]
         │
         ▼
[Преобразование первых 16 байт в RFC 4122 UUID (GUID)]
         │
         ▼
[Заголовок x-opencode-session: 64294ae1-66d4-a358-5bc6-28b1d6b623f1]
```

#### Роль метки времени `<current_datetime>` в Visual Studio 2026:

Visual Studio автоматически внедряет системный тег времени создания диалога в первое пользовательское сообщение.
Благодаря этому:

1. Даже если вы создадите два разных чата и отправите в них одинаковое слово `"Привет"`, их якорные тексты будут различаться меткой времени.

2. Каждый диалог гарантированно получает **100% уникальный** `SessionId`.

3. При открытии старого диалога из истории VS его корневой текст и временная метка остаются неизменными, что мгновенно возвращает прежний `SessionId`.

---

### 3. Поддержка многошагового режима агента (Agent Mode & Tool Calling)

В режиме Agent Mode одно действие пользователя может порождать серию подзапросов:

1. Запрос модели → Модель запрашивает вызов функции (`tool_calls`).

2. Visual Studio локально выполняет действие → Отправляет результат функции (`role: "tool"`).

3. Модель анализирует результат и формирует итоговый ответ.

Благодаря алгоритму **Conversation Anchor**, все промежуточные итерации внутри одного шага агента сохраняют единый `x-opencode-session`, предотвращая фрагментацию сессий в OpenCode Go.

---

## Сетевая модель и оптимизация производительности

#### 1. Неблокирующий стриминг (Zero-Memory Overhead SSE):

- Использование `HttpCompletionOption.ResponseHeadersRead` позволяет сразу передавать поток байтов клиенту, не дожидаясь завершения генерации ответа моделью.

- Буфер размером `8192 байта` с немедленным вызовом `FlushAsync()` минимизирует задержку (Time-To-First-Token) для пользователя.

#### 2. Переиспользование соединений (Connection Pooling):

- Для исходящих вызовов к OpenCode Go используется оптимизированный `SocketsHttpHandler` с параметрами:

    - `PooledConnectionLifetime = 10 минут` — предотвращает устаревание DNS-записей при долгом аптайме.

    - `ConnectTimeout = 30 секунд` — быстрый сбой при недоступности внешнего шлюза.

    - `Timeout.InfiniteTimeSpan` на уровне `HttpClient` с контролем через `CancellationToken` (до 30 минут) — предотвращает аварийный разрыв соединения при длинных генерациях кода.

#### 3. Защита от утечек памяти при разборе JSON:

- Метод `request.EnableBuffering()` переключает ASP.NET Core на потоковую буферизацию тела запроса (в памяти до определенного порога, затем во временный файл).

- Вызов `request.Body.Position = 0` в блоке `finally` гарантирует корректную пересылку исходного потока байтов в OpenCode Go без повторной сериализации.

---

## Диагностика и устранение неполадок (Troubleshooting)

### Типичные ошибки и их решение

| Код ошибки / Симптом | Причина | Способ устранения |
| --- | --- | --- |
| **401 Unauthorized** | Неверный или отсутствующий `AdapterKey` в запросе от Visual Studio. | Проверьте, что в настройках Custom Model в Visual Studio указан тот же ключ, что и в поле `OpenCodeAdapter:AdapterKey` файла `appsettings.json`. |
| **502 Bad Gateway** | Ошибка подключения к серверу `opencode.ai` или недействительный `UpstreamApiKey`. | Проверьте интернет-соединение, доступность `https://opencode.ai/zen/go/v1/` и корректность API-ключа `UpstreamApiKey`. |
| **504 Gateway Timeout** | Сервер OpenCode Go не ответил за отведенный таймаут (30 минут) или соединение зависло. | Проверьте статус сервиса OpenCode или уменьшите контекст запроса. |
| **Случайный SessionId на каждый запрос** | Не удалось распарсить JSON тела запроса или в запросе отсутствует массив `messages`. | Включите подробный уровень логирования и проверьте структуру тела запроса. |

### Включение расширенного логирования для отладки

Для просмотра детальной информации о заголовках и маршрутизации увеличьте уровень логирования в `appsettings.json`:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "OpenCodeGoAdapter": "Debug",
      "System.Net.Http.HttpClient": "Information"
    }
  }
}
```
