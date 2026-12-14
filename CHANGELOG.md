# Changelog

Формат: SemVer, новые версии сверху.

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
