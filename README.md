# OpenCode Go Adapter

[![Сборка и тесты master](https://github.com/kirillshulgan/OpenCodeGoAdapter/actions/workflows/build.yml/badge.svg?branch=master&event=push)](https://github.com/kirillshulgan/OpenCodeGoAdapter/actions/workflows/build.yml?query=branch%3Amaster+event%3Apush)
[![Версия 0.0.1](https://img.shields.io/badge/release-v0.0.1-087E72)](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases/tag/v0.0.1)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0969DA)](docs/UserGuide/Запуск.md)
[![Лицензия MIT](https://img.shields.io/badge/license-MIT-475569)](LICENSE.md)

Подключите **Visual Studio 2026** к **OpenCode Go** через локальный API Chat Completions. Адаптер передаёт потоковые ответы и вызовы инструментов, а в терминале показывает сессии, расход токенов, время до первого фрагмента и ошибки.

**[Скачать ZIP для Windows x64](https://github.com/kirillshulgan/OpenCodeGoAdapter/releases/download/v0.0.1/OpenCodeGoAdapter-0.0.1-win-x64.zip)** · [Документация](docs/00%20Старт.md) · [История версий](CHANGELOG.md)

## Быстрый старт

Понадобятся Windows x64, ASP.NET Core Runtime 10 x64, доступ к пользовательским моделям Copilot и [ключ OpenCode Go](https://opencode.ai/docs/console/go/).

1. Распакуйте ZIP и запустите `OpenCodeGoAdapter.exe`. Оставьте терминал открытым.
2. В мастере нажмите **F2**, скопируйте локальный ключ, введите отдельный ключ Go и сохраните настройки клавишей **F5**.
3. В чате Copilot откройте список моделей → **Manage Models** → **Add a model**. Укажите параметры из таблицы.
4. Выберите модель и отправьте «Ответь только OK». На панели должен появиться запрос `POST /v1/chat/completions` со статусом `200`.

| Параметр Visual Studio | Значение |
| --- | --- |
| Провайдер | OpenAI с пользовательским URL |
| Базовый URL | `http://127.0.0.1:5150/v1` |
| API key | **Локальный ключ** из мастера без префикса `Bearer` |
| API и модель | Chat Completions и точный ID модели из списка |

> [!IMPORTANT]
> Адаптер передаёт провайдеру сообщения, контекст кода и результаты инструментов. Запросы расходуют квоту Go. Храните ключ провайдера в адаптере. По умолчанию в Windows используется DPAPI текущего пользователя.

[Подробная установка и сборка](docs/UserGuide/Запуск.md) · [Смена ключей](docs/UserGuide/Ключи%20и%20подключение.md) · [Проверка API и устранение неполадок](docs/UserGuide/Проверка%20API.md)

## Панель в терминале

Пример вывода Dashboard на тестовых данных. Вторая попытка получила HTTP 429. В журнале последние запросы отображаются сверху.

```text
OpenCode Go Adapter v0.0.1  РАБОТАЕТ

Время работы    00:00:00  Активные  0
Всего запросов  2         Сессии    1
Успешные        1         Ошибки    1

╭───────────────────────┬──────────────────┬─────────────────────────┬────────────┬────────────────╮
│ Время                 │ Сессия           │ Инициатор               │ HTTP       │ Время          │
├───────────────────────┼──────────────────┼─────────────────────────┼────────────┼────────────────┤
│ 00:54:51              │ sample           │ USER                    │ 429        │ 0,00 с         │
│ 00:54:51              │ sample           │ Прочее                  │ 200        │ 0,00 с         │
╰───────────────────────┴──────────────────┴─────────────────────────┴────────────┴────────────────╯
```

| Клавиши панели | Что можно сделать |
| --- | --- |
| <kbd>F1</kbd> / <kbd>F2</kbd> | Открыть справку или настройки |
| <kbd>F3</kbd> / <kbd>F4</kbd> | Посмотреть запросы одной сессии или общую статистику |
| <kbd>F6</kbd> / <kbd>F7</kbd> | Сменить язык RU/EN или приостановить обновление экрана |
| <kbd>F12</kbd> / <kbd>Ctrl</kbd> + <kbd>K</kbd> | Управлять ключами и проверить доступ к моделям |
| <kbd>F10</kbd> | Завершить работу |

[Все клавиши](docs/UserGuide/Консоль.md) · [Настройки сервера](docs/UserGuide/Настройки.md) · [Справочник метрик](docs/UserGuide/Справочник%20метрик.md)

## Подключение и ограничения

| Маршрут | Назначение | Авторизация |
| --- | --- | --- |
| `GET /health` | Статус и версия локального приложения | Нет |
| `GET /v1/models` | Список доступных моделей | Локальный Bearer |
| `POST /v1/chat/completions` | Чат, SSE и инструменты | Локальный Bearer |

Адаптер слушает только локальный интерфейс. API Responses не поддерживается. История запросов хранится в памяти до остановки процесса.

**SessionId вычисляет адаптер.** Visual Studio не передаёт ему нативный идентификатор чата в используемом сценарии. Одинаковые первые сообщения могут объединить диалоги, а сокращение истории может разделить сессию. [Как определяется сессия](docs/UserGuide/Сессии%20и%20метрики.md).

## Разработка

Для сборки установите .NET SDK 10. Из корня репозитория запустите приложение в интерактивном терминале.

```powershell
dotnet run --project OpenCodeGoAdapter --no-launch-profile
```

[Архитектура](docs/Development/Архитектура.md) · [Тесты и участие в разработке](CONTRIBUTING.md) · [GitHub Actions](docs/Development/GitHub%20Actions.md) · [Планы](ROADMAP.md) · [Безопасность](SECURITY.md) · [Лицензии зависимостей](THIRD-PARTY-NOTICES.md)
