# Roadmap Nexus Island

## Этап 0. Подготовка — ✅

Окружение (.NET 9 SDK, таргет net8.0-windows LTS), репозиторий, структура, документация, бэклог, скрипты сборки/тестов.

## Этап 1. Рабочее ядро — ✅ (v0.1.0)

Прозрачное окно без рамки, topmost/no-activate, позиция top-center, состояния Idle/Hover/Expanded/Notification/Focus/Hidden с анимациями, мышь, трей, настройки, корректный выход, single-instance.

## Этап 2. Дизайн-система — ✅ (базовая, v0.1.0)

Токены Dark/Light, типографика, компоненты (IconButton, SectionCard, SearchBox, Slider), векторная иконография, темы Авто/Тёмная/Светлая. Расширять по мере модулей.

## Этап 3. Первые модули — ✅ (v0.1.0)

System Monitor, Media Center (SMTC), Launcher, Clipboard (text), Notification Center.

## Этап 4. Расширяемость — 🔜

Контракты и реестр есть; дальше: настройки модулей в UI, изолированные процессы (MOD-1), marketplace-локальный каталог, совместимость версий.

## Этап 5. Инфраструктура непрерывной разработки — 🔜 (частично)

`scripts/run-iteration.ps1` готов (Single/Continuous/режимы, backoff, lock, отчёты, коммит только на зелёном). Панель наблюдения за разработкой (DEV-1) — позже.

## Этап 6. Непрерывное развитие

Gaming Center (без инжектов в игры), Developer Center (Git/GitHub), Server Center (SSH/VPS, опасные операции — только с явными разрешениями), Personal Center (заметки/задачи/помодоро), Automation, AI Center, кастомизация. После стабилизации ядра — бэклог пополняется продуктовым анализом.
