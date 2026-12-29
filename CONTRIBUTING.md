# Участие в разработке

Установите Git и .NET SDK 10. Из корня репозитория выполните команды в PowerShell.

```powershell
dotnet build OpenCodeGoAdapter.slnx -c Release -warnaserror
dotnet test OpenCodeGoAdapter.slnx -c Release --no-build
dotnet run --project tests/LoggingChecks -c Release
dotnet run --project tests/ScreenChecks -c Release
dotnet run --project tests/DesktopChecks -c Release
```

Для восстановления пакетов нужен доступ к NuGet. Автоматические проверки используют локальные серверы и тестовые данные. Для ручной проверки см. [запуск](README.md) и [сценарии тестирования](docs/Development/Проверки.md).

## Публикация Windows x64

Для проверки обоих EXE нужны Windows x64, ASP.NET Core Runtime 10 и Windows Desktop Runtime 10. В PowerShell 7.2 или новее выполните [команды упаковки и проверки](docs/Releases/0.0.3/Этап%209.md). Скрипт `./Publish-Release.ps1` помещает ZIP с двумя EXE и общей лицензией и файл SHA-256 в `artifacts/<версия>/single-file`. Последняя строка вывода содержит путь к распакованной сборке для `./tests/Test-Stage4.ps1 -PreviewDirectory`.

Отдельный скрипт `./tests/Test-Stage1.ps1` создаёт проверочный архив в `artifacts/stage1/`, не заменяя основной ZIP. Он проверяет зависимости, тип каждого EXE, самостоятельный запуск и распаковку нативных библиотек. См. также [проверку терминала и совместимости](docs/Releases/0.0.3/Этап%205.md).

## Перед отправкой изменений

- Соблюдайте соглашения C# проекта. Обоснуйте новые зависимости и обновите уведомления об их лицензиях.
- Добавьте проверку изменённого поведения. Для интерфейса проверьте RU и EN, для прокси — JSON, SSE и отмену.
- Обновите соответствующие заметки в `docs/` и историю изменений.
- Укажите в PR цель, проведённые проверки и оставшиеся ограничения. Исключите реальные ключи и данные чатов из примеров, коммитов и снимков экрана.
- Об уязвимостях сообщайте [приватно](SECURITY.md).

## Документация и локальные файлы

Оглавление находится в [docs/00 Старт.md](docs/00%20Старт.md). Инструкции для пользователей размещайте в `docs/UserGuide`, технические заметки в `docs/Development`, протоколы выпуска в `docs/Releases/<версия>`. Используйте относительные Markdown-ссылки с расширением `.md` и кодируйте пробелы как `%20`.

В Git не включаются `docs/.obsidian/`, локальные файлы Development и результаты сборки в `artifacts/`. При необходимости меняйте параметры сервера через переменные окружения. Образец несекретных параметров хранится в [appsettings.json](src/Adapter.CLI/appsettings.json).

## GitHub Actions

[Проверки в GitHub Actions](docs/Development/GitHub%20Actions.md) выполняются при push и для pull request в master. Для обычной проверки тег не нужен. При создании нового тега vX.Y.Z версия должна совпадать с версией проекта. После проверки ZIP создаётся черновик релиза.
