# Дизайн-система Nexus Island

Вдохновение: Apple Dynamic Island, macOS, Windows 11 Fluent, Raycast, Linear. Цель — собственный цельный язык, без копирования.

## Принципы

Минимализм, плотность полезной информации, плавные анимации, естественные скругления, работа с прозрачностью, без декоративных градиентов и вложенных карточек-карточек.

## Токены

Файлы: `src/NexusIsland/DesignSystem/Dark.xaml`, `Light.xaml`. Ключи: `IslandBg`, `IslandBorder`, `TextPrimary/Secondary/Tertiary`, `Accent` (+Hover), `CardBg`, `CardBorder`, `HoverBg`, `ChipBg`, `TrackBg`, `Danger`, `Success`, `Warning`. Тёмная тема — основная; светлая — зеркальная по семантике. Авто = тема Windows (`AppsUseLightTheme`).

## Типографика

Segoe UI Variable Text → Segoe UI. Шкала: Title 15 SemiBold, Body 13, Secondary 12, Caption 11, Metric 13–17 SemiBold.

## Компоненты (Controls.xaml)

- `IconButton` 28×28, `TransportButton` 36×36 — hover-подложка, векторный Path внутри.
- `SectionCard` — радиус 16, полупрозрачный фон, тонкая рамка, паддинг 12.
- `SearchBox`, `NexusSlider` (тонкий трек 4px, белый ползунок).
- Иконки: `StreamGeometry` 16×16 viewBox, stroke 1.6 — Play/Pause/Next/Prev/Bell/BellOff/EyeOff/Search/Pin/Volume/Mute/Focus/Trash/Music и др. Эмодзи запрещены.

## Формы и размеры состояний

Idle 240×44 r22 · Focus 150×36 r18 · Hover 340×52 r26 · Notification 360×64 r28 · Expanded 430×636 r24 (DEV-9: 600→636 под строку репозитория на Главной; PageHome теперь в ScrollViewer — высота контента плавает). Все умножаются на настройку Scale (0.85–1.30). Анимации: CubicEase 280 мс; Expanded — BackEase (лёгкий overshoot) 360 мс; кроссфейд контента 180 мс.

## Правила

- Нерабочих кнопок нет. Недоступные данные — «—», не выдумка.
- Текст не обрезаем молча: `TextTrimming=CharacterEllipsis` с осмысленным MaxWidth.
- Новые модули используют только эти токены и компоненты.
