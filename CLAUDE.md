# Nexus Island — инструкции для Claude Code

Персональная модульная надстройка Windows (плавающий «остров» сверху экрана) в стиле Dynamic Island. Нативный WPF, C#, .NET 8 (windows10.0.19041.0).

## Быстрый старт

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build.ps1   # сборка Release
powershell -ExecutionPolicy Bypass -File scripts/test.ps1    # xUnit (410 тестов, вкл. SQLite-интеграцию)
.\src\NexusIsland\bin\Release\net8.0-windows10.0.19041.0\NexusIsland.exe
```

## Структура

- `src/Nexus.Core/` — чистая логика без UI/Win32: контракты модулей, настройки, калькуляторы CPU/RAM/сети, поиск лаунчера, история буфера. Покрыто тестами.
- `src/NexusIsland/` — WPF-оболочка: `MainWindow` (состояния острова), `Platform/` (Win32, SMTC, Core Audio, мониторинг, хранилище), `Modules/` (адаптеры модулей), `DesignSystem/` (темы + контролы).
- `tests/Nexus.Tests/` — xUnit только на Nexus.Core (UI не тестируется юнит-тестами).

## Правила (важно!)

1. **Не ломать сборку и тесты.** Каждая итерация: build + test зелёные.
2. **Порядок инициализации MainWindow:** настройки грузится ДО `InitializeComponent()`, а `_loadingSettings=true` на время загрузки XAML. Иначе события слайдеров при загрузке BAML перезаписывают `settings.json` минимальными значениями. Не убирать.
3. **Root Grid обязан иметь `Background="Transparent"`** — иначе клики между элементами проваливаются сквозь сетку в Border и не доходят до обработчиков острова.
4. Секреты не хранить в открытом виде; настройки — только JSON без секретов (`%APPDATA%\NexusIsland\settings.json`). API-ключи в будущем — только через DPAPI/Credential Manager.
5. Один модуль упал — остров живёт: неисправности изолируются через `ModuleRegistry`, падения UI — `DispatcherUnhandledException` (лог + Handled).
6. Иконки — только векторные `Path`-геометрии из `DesignSystem/Controls.xaml`. Никаких эмодзи.
7. Перед коммитом проверить скриншот: `scripts/screenshot.ps1` (Idle + Expanded в `artifacts/`).

## Горячие клавиши

`Ctrl+Alt+N` — показать/скрыть, `Ctrl+Alt+Space` — панель, `Ctrl+Alt+H` — скрыть.

## Состояние и задачи

Текущее состояние — `PROJECT_STATE.md`, задачи — `BACKLOG.md`, архитектура — `ARCHITECTURE.md`, правила разработки — `DEVELOPMENT_RULES.md`, цикл итераций — `ITERATION.md`.
