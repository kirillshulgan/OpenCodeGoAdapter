# OpenCode Go Adapter

**[Русский](#русский) · [English](#english)**

[![Build and test](https://github.com/kirillshulgan/OpenCodeGoAdapter/actions/workflows/build.yml/badge.svg?branch=master&event=push)](https://github.com/kirillshulgan/OpenCodeGoAdapter/actions/workflows/build.yml?query=branch%3Amaster+event%3Apush)
[![GitHub Releases](https://img.shields.io/badge/GitHub-Releases-087E72)](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0969DA)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![MIT License](https://img.shields.io/badge/license-MIT-475569)](LICENSE.md)

## Русский

**OpenCode Go Adapter** подключает GitHub Copilot в Visual Studio 2026 к OpenCode Go и другим провайдерам с API Chat Completions. Visual Studio обращается к локальному адресу, а адаптер отправляет запрос выбранному провайдеру, передаёт потоковые ответы (SSE) и вызовы инструментов. В окне или терминале можно посмотреть сессии, расход токенов, время до первого фрагмента ответа и ошибки.

[Скачать для Windows x64](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases) · [Подключить Visual Studio](#подключение-visual-studio-2026) · [Документация](docs/00%20Старт.md) · [История изменений](CHANGELOG.md)

### Установка и выбор интерфейса

Скачайте `OpenCodeGoAdapter-<версия>-win-x64.zip` из раздела **Assets** нужного выпуска и распакуйте в отдельную папку. Установите [среды выполнения .NET 10 для Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0) для выбранного приложения.

| Приложение | Для чего подходит | Что установить |
| --- | --- | --- |
| [Desktop](docs/UserGuide/Desktop.md) · `AdapterDesktop.exe` | Графики, фильтры, управление из трея и автозапуск | ASP.NET Core Runtime 10 x64 и Windows Desktop Runtime 10 x64 |
| [CLI](docs/UserGuide/Консоль.md) · `AdapterCLI.exe` | Панель в терминале, управление с клавиатуры и журнал | ASP.NET Core Runtime 10 x64 |

В общем архиве можно оставить один EXE и `LICENSE.txt`. В [выпуске 0.0.1](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases/tag/v0.0.1) есть только терминал `OpenCodeGoAdapter.exe`. Инструкции ниже относятся к [текущей сборке из исходников](#сборка-из-исходников), в которой доступны оба интерфейса.

Перед обновлением завершите адаптер и сохраните копию каталога данных. По умолчанию это `%LOCALAPPDATA%\OpenCodeGoAdapter`. [Как восстановить настройки](docs/Releases/0.0.3/Этап%202.md#настройки-и-откат).

### Подключение Visual Studio 2026

1. Запустите Desktop или CLI. В мастере укажите [ключ OpenCode Go](https://opencode.ai/docs/console/go/) и создайте **отдельный локальный ключ** для Visual Studio.
2. Скопируйте локальный ключ до сохранения. В Desktop выберите **Создать → Копировать → Сохранить и запустить**. В мастере CLI нажмите **F2**, подтвердите копирование и сохраните настройки клавишей **F5**.
3. В чате Copilot откройте список моделей → **Manage Models → Add a model**. Если эта команда недоступна, проверьте [настройки пользовательских моделей](https://learn.microsoft.com/en-us/visualstudio/ide/copilot-select-add-models?view=visualstudio).
4. Заполните поля по таблице. Если настроены профили, используйте адрес и локальный ключ выбранного профиля.

| Поле | Значение для подключения по умолчанию |
| --- | --- |
| Провайдер | OpenAI с пользовательским URL |
| Базовый URL | `http://127.0.0.1:5150/v1` без `/chat/completions` |
| API key | Локальный ключ адаптера без префикса `Bearer` |
| API | Chat Completions, если доступен выбор |
| Модель | Точный ID модели из списка доступных моделей |

Проверьте сервер в PowerShell. Запрос не требует ключа и не обращается к провайдеру:

```powershell
Invoke-RestMethod http://127.0.0.1:5150/health
```

Ожидаются `status = ok` и номер версии. Для проверки всего пути выберите добавленную модель в Copilot и отправьте «Ответь только OK». В истории адаптера найдите `POST /v1/chat/completions` со статусом `200`.

> [!IMPORTANT]
> В Visual Studio вводите только локальный ключ. Ключ провайдера храните в адаптере. По умолчанию Windows защищает сохранённые ключи с помощью DPAPI текущего пользователя. Сообщения, контекст кода и результаты инструментов передаются провайдеру и могут расходовать квоту.

### Управление и профили

Оба интерфейса используют общие настройки, профили и ключи. **Один каталог данных может занимать только один процесс.** Для смены интерфейса завершите CLI через **F10** или выберите **Выход** в меню значка Desktop. Скрытие окна и остановка сервера не освобождают каталог.

| Задача | Desktop | CLI |
| --- | --- | --- |
| Профили и подключения | Ctrl+2 | F2 → P |
| Управление ключами | Ctrl+2 → API-ключи | F12 или Ctrl+K |
| Журнал и настройки | Ctrl+3 и Ctrl+4 | F2 для настроек журнала |
| Сессии и статистика | Ctrl+5 и Ctrl+6 | F3 и F4 |
| Язык интерфейса (русский или английский) | Ctrl+4 → Язык интерфейса | F6 |

Чтобы управлять пулом ключей для подключения из мастера, сначала создайте из него профиль. В Desktop при запущенном сервере выберите **Ctrl+2 → Импортировать текущее подключение**. В CLI нажмите **F2 → P → I** для импорта или **F2 → P → N** для нового профиля.

В **Ctrl+4 → Автозапуск** можно включить запуск Desktop при входе в Windows и скрытие в трей. По умолчанию автозапуск выключен. Из [меню трея](docs/UserGuide/Desktop.md#управление-сервером-из-трея) можно запустить, остановить или перезапустить сервер.

[Профили](docs/UserGuide/Профили%20и%20пулы.md) позволяют назначить провайдерам разные локальные пути или порты. Для каждого пула доступны автоматический выбор ключа, приоритет с резервом и закрепление одного ключа. При HTTP 429 резервный ключ можно использовать только до начала ответа. В режиме `Pinned` переключения нет.

### Локальный API и ограничения

| Маршрут по умолчанию | Назначение | Авторизация |
| --- | --- | --- |
| `GET /health` | Состояние и версия адаптера | Не требуется |
| `GET /v1/models` | Список моделей провайдера | Локальный Bearer-ключ |
| `POST /v1/chat/completions` | Чат, SSE и вызовы инструментов | Локальный Bearer-ключ |

Адаптер принимает подключения только с этого компьютера. Responses API не поддерживается. История запросов хранится в памяти и не переносится между процессами. В режиме Copilot одинаковые первые сообщения могут объединить разные чаты в одну сессию.

[Проверка API](docs/UserGuide/Проверка%20API.md) · [Ключи](docs/UserGuide/Ключи%20и%20подключение.md) · [Настройки](docs/UserGuide/Настройки.md) · [Сессии и метрики](docs/UserGuide/Сессии%20и%20метрики.md) · [Справочник метрик](docs/UserGuide/Справочник%20метрик.md)

### Сборка из исходников

Установите .NET SDK 10. Из корня репозитория выполните в PowerShell команду для одного из интерфейсов:

```powershell
# Терминал
dotnet run --project src/Adapter.CLI --no-launch-profile

# Или графический интерфейс
dotnet run --project src/Adapter.Desktop --no-launch-profile
```

Для сборки и проверки общего ZIP в PowerShell 7 выполните:

```powershell
./Publish-Release.ps1
$version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
./.github/scripts/Test-Package.ps1 -Version $version
```

ZIP и файл SHA-256 появятся в `artifacts/<версия>/single-file/`. [Проверка пакета](docs/Releases/0.0.3/Этап%209.md#запуск-test-packageps1) запускает оба приложения отдельно, с профилями и без них, и проверяет конфликты экземпляров.

[Архитектура](docs/Development/Архитектура.md) · [Участие в разработке](CONTRIBUTING.md) · [GitHub Actions](docs/Development/GitHub%20Actions.md) · [Планы](ROADMAP.md) · [Безопасность](SECURITY.md) · [Лицензия MIT](LICENSE.md) · [Лицензии зависимостей](THIRD-PARTY-NOTICES.md)

---

## English

**OpenCode Go Adapter** connects GitHub Copilot in Visual Studio 2026 to OpenCode Go and other providers that support the Chat Completions API. Visual Studio sends requests to a local URL. The adapter forwards them to the selected provider and relays streamed responses (SSE) and tool calls. Both the desktop app and the terminal show sessions, token usage, time to first chunk, and errors.

[Download for Windows x64](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases) · [Connect Visual Studio](#connect-visual-studio-2026) · [Documentation in Russian](docs/00%20Старт.md) · [Changelog](CHANGELOG.md) · [Русский](#русский)

### Installation and interface options

Download `OpenCodeGoAdapter-<version>-win-x64.zip` from the **Assets** section of the release and extract it to a separate folder. Install the [.NET 10 runtimes for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0) required by your chosen app.

| App | Best for | Required runtimes |
| --- | --- | --- |
| [Desktop](docs/UserGuide/Desktop.md) · `AdapterDesktop.exe` | Charts, filters, tray controls, and startup at sign-in | ASP.NET Core Runtime 10 x64 and Windows Desktop Runtime 10 x64 |
| [CLI](docs/UserGuide/Консоль.md) · `AdapterCLI.exe` | Terminal dashboard, keyboard controls, and logs | ASP.NET Core Runtime 10 x64 |

With the combined package, you can keep just one executable and `LICENSE.txt`. [Release 0.0.1](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases/tag/v0.0.1) contains only the terminal app, named `OpenCodeGoAdapter.exe`. The instructions below cover the [current source build](#build-from-source), which includes both apps.

Before upgrading, exit the adapter and back up the data directory. The default is `%LOCALAPPDATA%\OpenCodeGoAdapter`. See [how to restore settings](docs/Releases/0.0.3/Этап%202.md#настройки-и-откат).

### Connect Visual Studio 2026

1. Start Desktop or CLI. In the setup wizard, enter your [OpenCode Go key](https://opencode.ai/docs/console/go/) and generate a **separate local key** for Visual Studio.
2. Copy the local key before saving. In Desktop, select **Generate → Copy → Save and start**. In the CLI wizard, press **F2**, confirm the copy, then press **F5** to save.
3. Open the model picker in Copilot Chat and select **Manage Models → Add a model**. If the command is unavailable, check the [custom model settings](https://learn.microsoft.com/en-us/visualstudio/ide/copilot-select-add-models?view=visualstudio).
4. Use the values below. If you have configured profiles, use the URL and local key for the selected profile instead.

| Field | Default connection |
| --- | --- |
| Provider | OpenAI with a custom URL |
| Base URL | `http://127.0.0.1:5150/v1` without `/chat/completions` |
| API key | The adapter’s local key without the `Bearer` prefix |
| API | Chat Completions, if prompted |
| Model | Exact model ID from the list of available models |

Check the server in PowerShell. This request needs no key and does not contact the provider:

```powershell
Invoke-RestMethod http://127.0.0.1:5150/health
```

Expect `status = ok` and a version number. For an end-to-end check, select the new model in Copilot and send “Reply with OK only.” Look for `POST /v1/chat/completions` with status `200` in the adapter’s request history.

> [!IMPORTANT]
> Enter only the local key in Visual Studio. Keep the provider key in the adapter. On Windows, the adapter protects saved keys with the current user’s DPAPI by default. Messages, code context, and tool results are sent to the provider and may count against your quota.

### Controls and profiles

Both apps share settings, profiles, and keys. **Only one process can use a data directory at a time.** To switch apps, press **F10** in the CLI or choose **Exit** from the Desktop tray menu. Hiding the window or stopping the server does not release the directory.

| Task | Desktop | CLI |
| --- | --- | --- |
| Profiles and connections | Ctrl+2 | F2 → P |
| Manage keys | Ctrl+2 → API keys | F12 or Ctrl+K |
| Events and settings | Ctrl+3 and Ctrl+4 | F2 for log settings |
| Sessions and statistics | Ctrl+5 and Ctrl+6 | F3 and F4 |
| Interface language (English or Russian) | Ctrl+4 → Interface language | F6 |

To manage a key pool for the connection you set up in the wizard, first import it as a profile. In Desktop, with the server running, select **Ctrl+2 → Import current connection**. In the CLI, press **F2 → P → I** to import the connection or **F2 → P → N** to create a new profile.

Under **Ctrl+4 → Startup**, you can start Desktop at Windows sign-in and optionally start it in the tray. Startup is off by default. Use the [tray menu](docs/UserGuide/Desktop.md#управление-сервером-из-трея) to start, stop, or restart the server.

[Profiles](docs/UserGuide/Профили%20и%20пулы.md) let you route requests to different providers using separate local paths or ports. Each key pool supports automatic selection, a preferred key with fallback, or a pinned key. On HTTP 429, the adapter can try a fallback key only before the response starts. In `Pinned` mode, it never switches keys.

### Local API and limitations

| Default route | Purpose | Authentication |
| --- | --- | --- |
| `GET /health` | Adapter status and version | None |
| `GET /v1/models` | Models available from the provider | Local bearer token |
| `POST /v1/chat/completions` | Chat, SSE, and tool calls | Local bearer token |

The adapter listens only on loopback addresses. It does not support the Responses API. Request history stays in memory and does not carry over between processes. In Copilot mode, chats that begin with the same message may be grouped into one session.

[API checks](docs/UserGuide/Проверка%20API.md) · [Keys](docs/UserGuide/Ключи%20и%20подключение.md) · [Settings](docs/UserGuide/Настройки.md) · [Sessions and metrics](docs/UserGuide/Сессии%20и%20метрики.md) · [Metrics reference](docs/UserGuide/Справочник%20метрик.md)

### Build from source

Install the .NET 10 SDK. From the repository root, run one of the following commands in PowerShell:

```powershell
# Terminal
dotnet run --project src/Adapter.CLI --no-launch-profile

# Or desktop app
dotnet run --project src/Adapter.Desktop --no-launch-profile
```

To build and verify the combined ZIP, run these commands in PowerShell 7:

```powershell
./Publish-Release.ps1
$version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
./.github/scripts/Test-Package.ps1 -Version $version
```

The ZIP and its SHA-256 checksum are written to `artifacts/<version>/single-file/`. The [package test](docs/Releases/0.0.3/Этап%209.md#запуск-test-packageps1) runs each app independently, with and without profiles, and checks how both handle a second instance.

[Architecture](docs/Development/Архитектура.md) · [Contributing](CONTRIBUTING.md) · [GitHub Actions](docs/Development/GitHub%20Actions.md) · [Roadmap](ROADMAP.md) · [Security](SECURITY.md) · [MIT license](LICENSE.md) · [Third-party notices](THIRD-PARTY-NOTICES.md) · [Back to top](#opencode-go-adapter)
