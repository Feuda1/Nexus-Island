# Цикл разработки Nexus Island

## Внутренняя итерация (ручная/агент)

1. Изучить `PROJECT_STATE.md`, `BACKLOG.md`, `KNOWN_ISSUES.md`.
2. Проверить сборку/тесты; красное дерево — чиним до фич.
3. Выбрать 1–2 маленькие независимые задачи, сформулировать критерии.
4. Реализовать → сборка → тесты → скриншот (если UI) → документация → коммит.
5. Заполнить следующую итерацию из бэклога; пустой бэклог → продуктовый анализ и пополнение.

## Внешний цикл (`scripts/run-iteration.ps1`)

Отдельный процесс PowerShell, не зависит от контекста модели:

- Режимы: `Single`, `Continuous`, `Maintenance`, `Feature`, `BugFix`, `UiRefinement`, `Performance`, `Testing`.
- Lock-файл `development/.iteration.lock` против параллельных итераций; STOP-файл `development/STOP` для ручной остановки.
- Baseline build+test до агента; агент вызывается через `claude -p` (headless) с контекстом состояния, экспоненциальный backoff (5с → 300с), максимум `MaxAttempts` попыток на задачу.
- После агента — повторные build+test; коммит только при зелёном результате и только если есть изменения.
- Отчёт каждой итерации: `development/reports/iteration-<timestamp>.md`.
- Continuous-режим стартует **только вручную** пользователем (`-Mode Continuous -MaxIterations N`); автоматически при установке не включается. Лимиты провайдера и подтверждения Claude Code не обходятся.

Примеры:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/run-iteration.ps1                 # check-only
powershell -ExecutionPolicy Bypass -File scripts/run-iteration.ps1 -Agent           # одна агентная итерация
powershell -ExecutionPolicy Bypass -File scripts/run-iteration.ps1 -Mode Continuous -Agent -MaxIterations 10
```
