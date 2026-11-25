# kouki-module-ah

Модуль наблюдаемости, журналов и телеметрии Kouki (`id: "ah"`, T168): объединяет бывшие модули `journal` и `telemetry`.

## Возможности

- **Точка входа:** `Kouki.Ah.AhModule` (`module.json`: `id: "ah"`, `capabilities.db: "own"`, `auth: "host"`).
- **БД и данные:**
  - `telemetry.sqlite` — транзитный буфер кадров телеметрии (`frames`, ретенция 7 дней) + резолверы (`WakeSessionResolver` → `wake_sessions`);
  - `wake-telemetry.sqlite` + аудио (`Kouki__Telemetry__Directory` / legacy `Kouki__TelemetryDirectory`) — сэмплы wake-word, фоновый VAD (`WakeVadWorker`), страница аудита `/telemetry/review`, ретенция (`TelemetryLifecycle`);
  - журналы ядра (`actions`, `classifications`) через `IActionLog` / `IClassificationJournal` + создание задачи из разметки через `ITaskFactory`.
- **Команды и MCP:** `list_actions`, `list_classifications`, `label_classification`, `export_dataset`, `list_telemetry`, `telemetry_list`, MCP-обёртки (`kouki_telemetry`, `kouki_unresolved_classifications`, `kouki_task_history`, `kouki_label_classification`).
- **HTTP-эндпоинты:** `POST /api/telemetry/frames`, `/api/v1/telemetry/*`, `/telemetry/review*`, `/api/actions`, `/api/telemetry`, `/api/classifications`, `/api/audio/{id}`, `/api/classifications/{id}/label`, `/api/dataset`.
- **Хуки:** `ah.wake`, `ah.audio`, `ah.health`, `ah.wake.dataset`, `ah.journal.audit`.

## Сборка и тесты

```bash
cd modules/kouki-module-ah
dotnet test kouki-module-ah.slnx --artifacts-path ../../_scratch/art-ah -m:1 -nodeReuse:false
```

Подробная документация — в банке знаний [`kouki-knowledge/docs/modules/ah.md`](../../kouki-knowledge/docs/modules/ah.md).
