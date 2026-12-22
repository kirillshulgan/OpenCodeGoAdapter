# Оформление GitHub

[Старт](../00%20Старт.md) · [GitHub Actions](GitHub%20Actions.md) · [Репозиторий](https://github.com/kirillshulgan/OpenCodeGoAdapter)

## Бейджи README

| Бейдж | Источник и назначение |
| --- | --- |
| Build and test | GitHub показывает состояние workflow `build.yml` для события push в master. Ссылка открывает историю этих запусков. |
| release | Номер опубликованной версии и ссылка на страницу конкретного тега. |
| .NET | Версия платформы и ссылка на загрузку. Для приложения требуется ASP.NET Core Runtime x64. |
| Windows | Архитектура дистрибутива и переход к инструкции по запуску. |
| license | Лицензия MIT и переход к LICENSE.md. |

Статус сборки обновляется автоматически. Остальные четыре бейджа используют [статические изображения Shields.io](https://shields.io/badges/static-badge). В адреса изображений переданы только подписи, значения и цвета. Для приватного репозитория статус Actions доступен только авторизованным читателям с доступом к проекту.

При выпуске новой версии обновите в README подпись и URL бейджа release, ссылку на тег и прямую ссылку на ZIP. Проверьте скачивание после публикации. При переименовании основной ветки или файла workflow поменяйте обе ссылки бейджа сборки.

## Social Preview

Файл в репозитории — `.github/assets/social-preview.jpg`. Обложка имеет размер 1280 × 640 пикселей и не содержит номера версии. При очередном выпуске её можно оставить прежней.

GitHub хранит выбранную обложку в настройках репозитория. Добавление файла в Git само по себе её не устанавливает.

1. В [Settings → General](https://github.com/kirillshulgan/OpenCodeGoAdapter/settings) найдите **Social preview**.
2. Выберите **Edit → Upload an image** и укажите локальный JPEG из `.github/assets`.
3. Проверьте миниатюру после обновления страницы. Внешние сайты могут некоторое время показывать предыдущую картинку из кеша.

Для первой загрузки GitHub требует публичный репозиторий. Перед изменением видимости отдельно проверьте историю коммитов и файлы предыдущих версий.

[Требования GitHub к изображению](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/customizing-your-repository/customizing-your-repositorys-social-media-preview) · [Документация бейджа Actions](https://docs.github.com/en/actions/how-tos/monitor-workflows/add-a-status-badge)
