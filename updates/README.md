# Updates (UPD-1)

Каналы обновлений приложения. Манифест канала читается приложением с
`https://raw.githubusercontent.com/Feuda1/Nexus-Island/main/updates/<channel>.json`
и содержит: `version`, `channel` (`Stable`/`Preview`/`Dev`), `url` на zip из
GitHub Release, `sha256` zip-а и `notes`.

## Как выпустить обновление

```powershell
powershell -ExecutionPolicy Bypass -File scripts/publish-update.ps1 -Version 0.2.0 -Channel Stable -Notes "Что нового"
```

Скрипт: собирает Release, пакует bin-вывод (без PDB) в
`artifacts/nexus-island-<Version>-<channel>.zip`, считает SHA-256 и пишет
`updates/<channel>.json`. Далее вручную:

1. Поднять `AppVersionInfo.Current` в `src/Nexus.Core/UpdateInfo.cs`.
2. Создать GitHub Release с тегом `v<Version>` и загрузить zip:
   `gh release create v0.2.0 artifacts\nexus-island-0.2.0-stable.zip`
3. Закоммитить и запушить манифест. Порядок важен: zip должен существовать
   раньше манифеста, иначе клиенты канала увидят версию с битой ссылкой.

## Как применяется на клиенте

1. «Проверить» в настройках → GET манифеста канала → сравнение версий
   (`VersionComparer`: `1.0.0-dev < 1.0.0-preview < 1.0.0-rc < 1.0.0`).
2. Скачивание zip (лимит 200 МБ), проверка SHA-256, распаковка в
   `%APPDATA%\NexusIsland\updates\staged`.
3. «Применить и перезапуск» → каждый заменяемый файл сначала уезжает в
   `updates\backup\<timestamp>` (rename, разрешён даже для запущенного exe),
   новые файлы копируются на место, приложение перезапускается.
4. Pending-маркер: если первый запуск новой версии умирает до загрузки окна,
   следующий старт восстанавливает бэкап и выходит (защита от краш-цикла).
   Успешный запуск окна снимает маркер («verified» в логе).
5. «Откатить» в настройках вручную восстанавливает последнюю бэкап-папку.
