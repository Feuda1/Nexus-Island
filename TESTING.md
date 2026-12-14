# Тестирование Nexus Island

## Автоматика

```powershell
powershell -ExecutionPolicy Bypass -File scripts/test.ps1
```

xUnit, проект `tests/Nexus.Tests` (таргет `net8.0-windows10.0.19041.0` — нужен для интеграционных тестов хранилища): чистая логика `Nexus.Core` (калькуляторы, поиск, история буфера, кламп настроек, изоляция модулей) + интеграция `SqliteStorage` во временных каталогах (roundtrip, миграция с legacy JSON, карантин битой БД, уведомления). Текущий объём: **157 тестов, все зелёные**.

UI и Win32 проверяются запуском, dev-check и скриншотами (ниже). Не выдавать непроверенное за проверенное.

## Сборка

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
```

Release, `net8.0-windows10.0.19041.0`. Требуется SDK .NET 8+ и доступ к NuGet при первом restore (Windows SDK ref pack, xUnit).

## Визуальная проверка

```powershell
powershell -ExecutionPolicy Bypass -File scripts/screenshot.ps1
```

Запускает Release-сборку (если процесс не поднят), снимает Idle и Expanded в `artifacts/idle.png`, `artifacts/expanded.png`, останавливает процесс. Значимые версии копировать с версией, например `artifacts/screenshot-v0.1.0-expanded.png`.

## Smoke-check взаимодействия

```powershell
powershell -ExecutionPolicy Bypass -File scripts/dev-check.ps1
```

Проверяет hover (240→340), клик-раскрытие (430×600), путь хоткея `Ctrl+Alt+N` через `WM_HOTKEY` (hide/show) и сохраняет `artifacts/devcheck-expanded.png`. Код выхода ≠ 0 при провале любого шага. Реальные клавиши на машине пользователя — отдельно (KI-1).

## Ручной чеклист на релиз

- [ ] Остров виден сверху по центру нужного монитора; мышь вне острова не перехватывается.
- [ ] Hover расширяет, клик раскрывает, уход мыши сворачивает через ~0.5с.
- [ ] Хоткеи Ctrl+Alt+N / Space / H; Esc/клик вне поиска возвращает фокус приложениям.
- [ ] Музыка: пауза/следующая работают на реальной сессии; громкость двигает системную.
- [ ] Поиск находит приложение, Enter запускает.
- [ ] Клик по истории буфера возвращает текст.
- [ ] DND не показывает попапы; уведомления лежат в истории.
- [ ] В полноэкранной игре остров скрыт (опция включена), после выхода — вернулся.
- [ ] Тема Авто/Тёмная/Светлая; прозрачность и масштаб применяются сразу.
- [ ] Автозапуск: после входа в Windows остров на месте; повторный запуск exe не плодит второй процесс.
- [ ] Логи: `%APPDATA%\NexusIsland\logs\nexus.log` без UNHANDLED за сессию.
