# Архитектура Nexus Island

## Принцип

Стабильное ядро + независимые модули. Падение модуля не роняет остров. Чистая логика отделена от UI и Win32 и покрыта тестами, чтобы слабые модели могли работать с маленькими атомарными задачами.

## Проекты (факт на v0.1.0)

| Проект | Роль |
|---|---|
| `src/Nexus.Core` | Контракты: `IslandState`, `IslandSettings`, `IIslandModule`, `ModuleManifest`, `ModuleRegistry`, `IslandNotification`. Чистая логика: калькуляторы CPU/RAM/сети, `LauncherSearch`, `ClipboardHistory`, `ByteFormatter`. Без UI и Win32. |
| `src/NexusIsland` | WPF-оболочка: окно острова и платформа. |
| `tests/Nexus.Tests` | xUnit на Nexus.Core. |

Целевая структура из ТЗ (Nexus.Shell, Nexus.Contracts, Nexus.DesignSystem, Nexus.Platform.Windows, Nexus.ModuleHost, Nexus.Storage, Nexus.Events, Nexus.Settings, Nexus.Diagnostics, Nexus.Updater, Nexus.Development) **сознательно свёрнута** на v0.1.0 в три проекта: 13 проектов на старте дали бы слабую связанность через csproj-ссылки и ломались бы от любой мелочи. Границы компонентов сохранены папками и интерфейсами (`Platform/`, `Modules/`, `DesignSystem/`), выделение проектов — по мере роста (см. ROADMAP).

## Компоненты оболочки

- `MainWindow` — владелец окна: состояния (Idle/Hover/Expanded/Notification/Focus/Hidden), анимации размера/позиции, таймеры (часы+мониторинг 1с, буфер 900мс, фуллскрин-детект 2с), хоткеи, темы, репозиционирование.
- `Platform/Win32` — стили окна (`WS_EX_NOACTIVATE|TOOLWINDOW|TOPMOST|LAYERED`), `RegisterHotKey`, детект D3D-fullscreen (`SHQueryUserNotificationState == QUNS_RUNNING_D3D_FULL_SCREEN`; QUNS_BUSY намеренно игнорируется — он срабатывает от браузера/презентаций), `MonitorPlacement` (per-monitor DPI через `GetDpiForMonitor`).
- `Platform/SystemMonitor` — `GetSystemTimes`, `GlobalMemoryStatusEx`, диск, батарея, PerformanceCounter (сеть/GPU best-effort; недоступно → null → «—» в UI).
- `Platform/MediaService` — SMTC (`GlobalSystemMediaTransportControlsSessionManager`): метаданные, обложка, таймлайн, транспорт.
- `Platform/AudioVolume` — Core Audio COM: громкость/mute системного устройства рендера.
- `Platform/LauncherService` — скан `.lnk` меню Пуск + exe из PATH (ленивый кеш), запуск через shell.
- `Platform/Storage` — `settings.json`/`clipboard.json` в `%APPDATA%\NexusIsland`, `FileLogger`, автозапуск HKCU Run.
- `Modules/BuiltInModules` — адаптеры `IIslandModule` с манифестами и разрешениями; регистрируются в `ModuleRegistry`, который изолирует падения инициализации (статус Failed, остальные работают).

## Жизненный цикл окна

`App.OnStartup` → mutex single-instance → `MainWindow` (настройки грузятся ДО `InitializeComponent`, `_loadingSettings=true` на время BAML — иначе события слайдеров перезапишут settings.json) → `Show()` → трей → `OnLoaded` (тема, позиция, таймеры, SMTC, приветственное уведомление).

Окно неактивируемо (`WS_EX_NOACTIVATE`, `ShowActivated=false`): реальная мышь работает; клавиатура включается временно (`SetKeyboardInteractive`) только пока открыт поиск лаунчера. Хоткеи регистрируются на HWND окна.

## Потоки и производительность

Один UI-поток + таймеры DispatcherTimer; мониторинг 1 с (при Hidden — опрос пропускается, кроме детекта фулскрина 2 с), буфер обмена 900 мс (поллинг, т.к. Win32 clipboard chain в WPF ненадёжен). Высокочастотного опроса в покое нет.

## Данные

`%APPDATA%\NexusIsland\`: `settings.json`, `clipboard.json`, `logs\nexus.log`. Секретов нет. SQLite запланирован (BACKLOG DB-1) взамен JSON при росте истории.
