# Changelog

Формат: SemVer, новые версии сверху.

## [Unreleased]

### Добавлено

- GPU% через PDH (`GPU Engine(*) Utilization Percentage`, max по движкам; сигнатуры по pdh.h). Раньше счётчик брался через PerformanceCounter и обычно был недоступен.
- Переключатель монитора ‹ N/M › в настройках острова (SET-1): переносит остров между мониторами с анимацией, значение сохраняется.

### Изменено

- Хранилище переведено с JSON на SQLite (`nexus.db`, WAL, Microsoft.Data.Sqlite): история буфера и уведомления. При первом запуске — миграция из `clipboard.json` (исходник сохраняется как `.migrated.bak`); уведомления обрезаются до 200 записей, история буфера хранится одной транзакцией.

### Добавлено

- `docs/TOOLS.md` — карта фактически доступных инструментов окружения (агенты, skills, MCP, LSP) для следующих моделей.
- `nuget.config` — источник nuget.org в репозитории (на чистой машине `dotnet nuget list source` пуст, restore падал с NU1100).

### Исправлено

- Громкость не читалась никогда: неверный IID `IMMDeviceEnumerator` (`A95664D2-9614-4F35-A746-69443E67F50E` → правильный `...DE8DB63617E6`, по Windows SDK). Добавлены dB↔scalar fallback, перебор ролей устройства, логирование HRESULT и повторный опрос при недоступности endpoint.
- Конфликты глобальных хоткеев были молчаливыми: регистрация теперь логируется (`hotkeys busy: ...`) и показывается в настройках острова.

### Добавлено

- `scripts/dev-check.ps1` — smoke-check взаимодействия: hover, клик-раскрытие, путь `WM_HOTKEY` (hide/show), скриншот expanded в `artifacts/devcheck-expanded.png`.

## [0.1.0] — 2026-12-14

Первая рабочая версия (этапы 0–3 ROADMAP).

### Добавлено

- Нативное WPF-окно острова: прозрачное, topmost, без активации и перехвата мыши вне острова; состояния Idle/Hover/Expanded/Notification/Focus/Hidden; анимации размера и позиции; per-monitor DPI; несколько мониторов.
- Системный трей, глобальные хоткеи (Ctrl+Alt+N / Space / H), автозапуск HKCU, single-instance, скрытие в D3D-fullscreen, восстановление после сна/смены разрешения.
- Дизайн-система: тёмная/светлая темы + Авто, типографика, компоненты, векторные иконки.
- Модули: System Monitor; Media Center (SMTC + громкость Core Audio); Application Launcher; Clipboard Manager (текст, закрепление, retention); Notification Center + «Не беспокоить».
- Nexus.Core: контракты модулей с изоляцией падений, чистая логика (калькуляторы, поиск, история буфера) + 20 xUnit-тестов.
- Инфраструктура: документация проекта, BACKLOG/PROJECT_STATE, скрипты build/test/screenshot/run-iteration (внешний цикл с backoff и lock-файлом).

### Исправлено в ходе первой итерации

- Слайдеры перезаписывали settings.json при загрузке XAML (настройки грузятся до InitializeComponent, `_loadingSettings`).
- Позиция считалась по DPI виртуального монитора (теперь `GetDpiForMonitor` по целевому).
- Детект фулскрина срабатывал на QUNS_BUSY от браузера (оставлен только D3D_FULL_SCREEN).
- Клики проваливались сквозь Grid без фона (добавлен `Background="Transparent"`); клик не был подключён в XAML.
- `MainWindowHandle=0` при стартовом падении XAML: конструктор окна обёрнут, зомби-процесса нет.
