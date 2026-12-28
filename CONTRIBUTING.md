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

При подготовке 0.0.3 проверяйте рабочий CLI и предварительную сборку Desktop командой `./tests/Test-Stage1.ps1`. Для этого нужны Windows x64, ASP.NET Core Runtime 10 и Windows Desktop Runtime 10. Проверочный ZIP создаётся в отдельном каталоге `artifacts/stage1/`. Переход между опубликованными EXE проверяйте на рабочем столе Windows через `./tests/Test-Stage4.ps1 -PreviewDirectory` с путём из [протокола этапа 6](docs/Releases/0.0.3/Этап%206.md).

Из корня в PowerShell 7 запустите `.\Publish-Release.ps1`. Готовые ZIP и SHA-256 находятся в `artifacts/<версия>/single-file`. Для 0.0.2 выполните `.\.github\scripts\Test-Package.ps1 -Version 0.0.2`. Проверка запускает AdapterCLI.exe из архива в прежнем режиме и с тремя профилями. После этого в PowerShell 7.2 или новее запустите `./tests/Test-Stage4.ps1` и `./tests/Test-Stage5.ps1`. [Проверка терминала и совместимости](docs/Releases/0.0.3/Этап%205.md).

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
