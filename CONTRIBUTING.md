# Руководство по участию в разработке (Contributing)

Спасибо за интерес к проекту! Мы приветствуем Pull Request'ы и сообщения об ошибках.

## Требования к окружению
- .NET 9.0 SDK
- Visual Studio 2026 / VS Code / JetBrains Rider
- Установленный git

## Сборка и локальный запуск

```bash
git clone https://github.com/your-username/OpenCodeGoAdapter.git
cd OpenCodeGoAdapter
dotnet restore
dotnet build
dotnet run
```

## Правила оформления кода

1. Придерживайтесь стандартных соглашений C# (.editorconfig).
2. Не используйте сторонние тяжелые зависимости без необходимости — проект спроектирован как легковесный Minimal API.
3. Перед отправкой PR убедитесь, что код компилируется без предупреждений (`TreatWarningsAsErrors`).


---

## Шаблоны для GitHub (`.github/`)
Если репозиторий хостится на GitHub, рекомендуется создать папку `.github` со следующими файлами:

1. **`.github/PULL_REQUEST_TEMPLATE.md`** — шаблон описания PR:
   ```markdown
   ## Описание изменений
   Кратко опишите, какую проблему решает данный PR.

   ## Чек-лист перед отправкой
   - [ ] Проект успешно собирается локально (`dotnet build`)
   - [ ] Проверено проксирование потоковых ответов (SSE)
   - [ ] В коде и коммитах отсутствуют реальные API-ключи
   ```
2. `.github/ISSUE_TEMPLATE/bug_report.md` — шаблон для сообщения об ошибке.
3. `.github/ISSUE_TEMPLATE/feature_request.md` — шаблон для предложений нового функционала.