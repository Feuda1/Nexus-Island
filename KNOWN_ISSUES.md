# Известные проблемы

_Дата проверки: 2026-12-14 (v0.1.0)._

## KI-1. Ctrl+Alt+Space занят чужим приложением (частично решено UI-1, 2026-12-14)

- Регистрация хоткеев теперь логируется и показывается в настройках («Хоткеи заняты: Ctrl+Alt+Space») вместо молчаливого отказа. На тестовой машине Space занят сторонним приложением — так задумано, подсказка видна пользователю.
- Hover подтверждён `scripts/dev-check.ps1` (240→340→430×600), путь хоткея подтверждён через `WM_HOTKEY` PostMessage (hide/show).
- **Осталось:** подтвердить реальной клавиатурой на машине пользователя; рассмотреть переназначаемые хоткеи в настройках, если конфликт мешает.

## KI-2. Громкость Core Audio не читалась — ✅ РЕШЕНО (MED-2, 2026-12-14)

- Причина: неверный IID `IMMDeviceEnumerator` (был `...A746-69443E67F50E`, правильный — `...A746-DE8DB63617E6`, сверено с Windows SDK `mmdeviceapi.h`). QueryInterface падал с E_NOINTERFACE, endpoint не находился никогда.
- Добавлены: fallback dB↔scalar, перебор ролей устройства (Multimedia → Console), логирование HRESULT, повторный опрос при null. Подпись громкости показывает реальное значение (82% на тестовой машине).

## KI-3. GPU% — ✅ решено PDH (SYS-2, итерация 4)

- PDH `GPU Engine(*) Utilization Percentage` работает без админа; на тестовой машине живые значения (1% в покое, max по движкам). Если счётчика нет на железе/драйвере — по-прежнему честное «—».

## KI-4. Полноэкранный детект срабатывает, даже если игра свёрнута

- `SHQueryUserNotificationState == QUNS_RUNNING_D3D_FULL_SCREEN` может держаться, пока D3D-приложение живёт в фоне (наблюдалось с Dota 2): остров скрывается и на рабочем столе.
- **Действие:** при жалобах пользователя — дополнительное условие «окно приложения в форграунде», настройка уже есть (`HideOnFullscreen`).

## KI-5. Сеть показывала 0.0 Mbps в покое — ✅ решено NET-1 (итерация 10)

- Раньше брался первый инстанс «Network Interface» (часто простаивающий виртуальный адаптер). Теперь раз в 30 сэмплов пробуются все инстансы, активный выбирает `NetworkInstanceSelector` в Core (виртуальные — штраф 0.5x, туннель с реальным трафиком всё равно побеждает); при смене старые счётчики диспоузяся. Подтверждено логом: выбран Intel Wi-Fi 6E AX211.

## KI-6. Claude CLI subagent iterations — ✅ решено через fcc-claude (итерация 10)

- Plain `claude -p` fails in shell context («Not logged in»); the `fcc-claude` wrapper (~/.local/bin/fcc-claude, Claude Code 2.1.345) is authenticated and smoke-tested headless («OK» reply). `scripts/run-iteration.ps1 -Agent` now prefers fcc-claude. Direct claude.exe subagent attempts: don't use until /login for CLI profile.
