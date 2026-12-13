# Code review follow-up — TODO и планы тестов

Источник: ревью менеджера Strata (C#/JS) от 2026-12-13.
База: `G:\strata\manager` и `G:\strata\share\manager` (HEAD `ef07ec4`).
Номера строк — на момент ревью; после правок они сдвинутся.

Статус: **план, код не менялся.** Порядок: P0 → P1 → P2. Для каждого шага есть приёмочные критерии и тесты.

## 1. Сводка

| ID | Приоритет | Область | Файл | Суть |
|---|---|---|---|---|
| P0-1 | High | swap-очередь | `manager.cs:249-262`, `330-348` | `WaitCanonical` возвращает в очередь уже отменённый запрос |
| P0-2 | High | custom launch | `manager.cs:1115-1134` | не останавливает зависший движок; рано захватывает `active` |
| P0-3 | High | proxy timeout | `router.cs:312-320` | жёсткие 300 с рвут длинный prefill |
| P0-4 | High | очередь запросов | `manager.cs:503-525`, `330-348` | порядок запросов зависит от планировщика потоков |
| P1-5 | Medium | старт движка | `engine.cs:132-169` | 30 с на готовность, сырой JSON в ошибке |
| P1-6 | Medium | каталог | `router.cs:408-428` | `Snapshot()` внутри цикла, `Specs` без lock |
| P1-7 | Medium | статус | `status.cs:106-136` | pids обнуляются, когда движок жив |
| P1-8 | Medium | proxy cleanup | `router.cs:341-360` | response/stream не закрываются в `finally` |
| P1-9 | Medium | dashboard | `dashboard-view.js:34` | старый пресет показан RUNNING во время загрузки нового |
| P1-10 | Medium | stop fallback | `engine.cs:218-238` | не добивает движок, если `launch --stop` не сработал |
| P2-11 | Low | stop | `manager.cs:532-539` | несколько stop-переходов в очередь |
| P2-12 | Low | stop error | `manager.cs:555-568` | ошибка остановки скрывается из UI |
| P2-13 | Low | HTTP cache | `router.cs:362` | 401/ошибки могут кэшироваться |
| P2-14 | Low | лог | `manager.cs:924` | гонка append/rotate в `swaps.log` |
| P2-15 | Low | dashboard key | `dashboard.html:382-397` | хрупкий `querySelector("span")` |
| P2-16 | Low | shutdown | `manager.cs`, `Shutdown()` | движок остаётся работать после закрытия менеджера |

## 2. Общая тестовая инфраструктура

Многие шаги требуют одного и того же стенда. Сначала расширить `tests/fake_engine.py` и `tests/fake_strata.py`, потом писать тесты шагов.

### 2.1. `tests/fake_strata.py`

Добавить режимы через env/файл конфигурации:

- `FAKE_STRATA_MODE=healthy|unhealthy|slow|launch-fail|stop-fail`
- `FAKE_STRATA_CALLS=<path>` — append JSONL с `argv` и временем: тесты считают вызовы `launch --stop`, `launch --status`, `runtime stop`.
- `FAKE_STRATA_LAUNCH_SLEEP_MS` — задержка ответа `launch`.
- `FAKE_STRATA_STOP_MODE=ok|ignore|fail` — `launch --stop` убивает движок / делает вид / возвращает ошибку.
- `FAKE_STRATA_REUSE_JSON=1` — вернуть `{"ok":true,"reused":true,...}` вместо старта (для P1-5).

### 2.2. `tests/fake_engine.py`

Добавить:

- `--unhealthy`: `/v1/models` → `{"data":[]}`, `/health` → `{"loaded":false,"model":"fake-model","max_context":1024,"images":true}`.
- `--delay-ms N` — задержка ответа на `/v1/chat/completions` (для P0-3).
- `--ignore-stop` — процесс не завершается по `taskkill` (для P1-10; на Windows сложно, можно использовать отдельный PID-файл/долгоживущий процесс).
- `--pid-file <path>` — уже есть через fake_strata; сохранить.

### 2.3. Новые тестовые файлы

- `tests/concurrency.test.js` — два клиента, разные модели, проверка last-request-wins (P0-1, P0-4).
- `tests/timeout.test.js` — медленный движок и настраиваемый forward timeout (P0-3).
- `tests/stop-fallback.test.js` — движок игнорирует `launch --stop` (P1-10).
- `tests/catalog.test.js` — `/v1/models` под нагрузкой add/reload (P1-6).
- C# тесты в `tests/manager-state-tests.cs` — парсинг launch JSON, stop coalescing, errLine (P1-5, P2-11, P2-12).
- Node тест `dashboard-view.test.js` — `isRunning` при loading/unloading (P1-9).

### 2.4. Общие команды

```bat
cd G:\strata\manager
test.bat
```

```bat
node --test tests\concurrency.test.js
node --test tests\timeout.test.js
node --test tests\stop-fallback.test.js
node --test tests\catalog.test.js
```

Каждый новый тест должен:
- поднимать менеджер на свободных портах;
- использовать `--instance` с уникальным именем;
- в `finally` убивать дерево процессов менеджера и движка;
- удалять временную папку;
- не трогать реальный `router.json`/`swaps.log`/порты 8080/8081.

## 3. P0 — до следующего активного использования

### P0-1. `WaitCanonical` не должен возвращать в очередь Superseded

**Файл:** `manager.cs:249-262`, `WaitFor` `330-348`.

**Проблема.** При `WaitOutcome.Superseded` цикл делает `Thread.Sleep(400)` и на следующей итерации снова вызывает `WaitFor(spec.Preset)`. `WaitFor` в строке 333 делает `wanted = preset`, то есть старый запрос снова становится текущим и вытесняет новый.

**Изменение.**
- После `WaitFor` разбирать исход:
  ```csharp
  WaitOutcome o = WaitFor(spec.Preset, Math.Min(rem, 2000));
  if (o == WaitOutcome.Superseded) return false;
  ```
- Не вызывать `WaitFor` повторно для того же `spec`, если очередь уже другая.
- Опционально: log `switch to X superseded` уже есть в `RequestModel`; в `WaitCanonical` не логировать повторно.

**Приёмочные критерии.**
- Если `wanted` стал другим пресетом, `WaitCanonical` возвращает `false` и больше не меняет `wanted`.
- Роутер отдаёт 503 с `swap_timeout`/`superseded`, не запуская новый свап.
- Два клиента A/B не вызывают бесконечную серию `switch ...`.

**Тесты.**

- **T-P0-1a (integration, `tests/concurrency.test.js`)**
  1. Запустить менеджер с fake engine.
  2. Клиент A: `GET /manager/start?model=fake-a`.
  3. Через 200 мс клиент B: `GET /manager/start?model=fake-b`.
  4. Ждать 10 с.
  5. Проверить: `wanted`/`loaded_preset` — `fake-b`; в `FAKE_STRATA_CALLS` нет повторных стартов A после B; `swaps.log` не содержит серии `switch fake-a -> ...` после `fake-b`.
  6. Ожидаемо: A получает 503/или его ожидание завершается, B загружается.

- **T-P0-1b (unit, C#)**
  - `WaitFor` уже тестируется на `Superseded`.
  - Добавить тест на helper, если вынесем решение `ShouldContinueWait(outcome, wanted, preset)`; иначе покрыть integration.

- **T-P0-1c (manual)**
  - Две сессии OpenCode: одна просит 256K, вторая 512K почти одновременно.
  - Смотреть `/manager/state` и `swaps.log` 1–2 минуты: не должно быть качелей между моделями.

### P0-2. `RequestCustom`: stop зависшего движка и захват только после swapGate

**Файл:** `manager.cs:1115-1134`.

**Проблема.**
- Строка 1131: `if (p != null && p.Loaded && p.Id != spec.Canonical)` — если движок жив, но `/health` `loaded:false`, custom-launch не остановит его, и `Eng.Start` переиспользует зависший процесс.
- Строки 1121-1122: `active`/`phase` ставятся до `lock (swapGate)`. Если worker в этот момент грузит другую модель, его `Cancelled()` и stop-логика ломаются, возможны двойные старты.

**Изменение.**
1. Под `gate`: `wanted = spec.Preset; requestSeq++; seq = requestSeq; Monitor.PulseAll`.
2. `lock (swapGate)`:
   - `if (wanted != spec.Preset) return;` — более новый запрос владеет очередью;
   - под `gate`: `active = spec.Preset; BeginPhaseLocked("loading", spec.Preset);`
   - `ProbeResult p = ProbeNow(); if (p != null) { Eng.Stop(); ... }` — как в worker.
3. При отмене очищать `active`/phase только если `active == spec.Preset`.

**Приёмочные критерии.**
- Custom launch останавливает живой, но незагруженный движок.
- Если worker грузит A, а затем приходит custom B, нет двойного старта B; финальное состояние — B.
- Если custom B отменён stop’ом, phase/active очищаются, `wanted` не воскресает.

**Тесты.**

- **T-P0-2a (integration, custom launch + unhealthy engine)**
  1. Поднять unhealthy fake engine на engine-port, записать PID в pid-файл.
  2. Запустить менеджер, вызвать `POST /manager/...` custom launch (или использовать существующий endpoint/Launch editor; для теста — прямой вызов `RequestCustom` через API, если есть; иначе добавить тестовый endpoint или использовать `fake_strata`).
  3. Проверить: в `FAKE_STRATA_CALLS` есть `launch --stop`; в `swaps.log` — `stop before custom launch: ok`; затем `custom launch ... -> ready`.
  4. Проверить `/health loaded:true` и `loaded_preset`.
  5. Ожидаемо: unhealthy процесс убит, новый загружен.

- **T-P0-2b (integration, custom vs worker)**
  1. Запустить загрузку A (медленный fake launch, `FAKE_STRATA_LAUNCH_SLEEP_MS=2000`).
  2. Во время загрузки вызвать custom B.
  3. Проверить: B не стартует дважды (count `launch` для B == 1), финальное `loaded_preset=B`, phase пустая.
  4. Проверить, что `Cancelled`/stop не сработал на A после подмены active.

- **T-P0-2c (unit/source)**
  - Если выделить `RequestCustom` state-машину в helper, покрыть C# тестом.

### P0-3. Настраиваемый timeout forwarded-запроса

**Файл:** `router.cs:312-320`; `config.cs` (новое поле); `router.example.json`; `README.md`.

**Проблема.** `req.Timeout = 300000` и `ReadWriteTimeout = 300000`. 196k токенов при ~277 tok/s — ~12 минут только prefill; менеджер обрывает запрос через 5 минут. Удалённый клиент получает таймаут/502.

**Изменение.**
- `Config.ForwardTimeoutSeconds` (default 900 или 3600; обсудить).
- `router.json`: `forward_timeout_s`.
- `Forward`: `req.Timeout = Cfg.ForwardTimeoutSeconds * 1000; req.ReadWriteTimeout = ...`.
- При таймауте: вернуть `504` с `{"error":{"code":"gateway_timeout","message":"engine did not answer in N s"}}` и, если возможно, `Retry-After`.
- Валидация: минимум 30, максимум 86400; не переполнять `int`.

**Приёмочные критерии.**
- Длинный ответ не рвётся на 300 с, если конфиг больше.
- При превышении конфига клиент получает 504 с понятным кодом, а не пустой обрыв.
- `--self-check` принимает новый параметр.

**Тесты.**

- **T-P0-3a (C# config test)**
  - `Loader.ParseRouter` с `forward_timeout_s: 1200` → `Cfg.ForwardTimeoutSeconds == 1200`.
  - `SaveConfig` round-trip сохраняет поле.
  - Отсутствие поля → default.

- **T-P0-3b (integration, `tests/timeout.test.js`)**
  1. Fake engine с `--delay-ms 3000`.
  2. Manager config `forward_timeout_s=1`.
  3. `POST /v1/chat/completions` → ожидать 504 и `code=gateway_timeout` в течение ~2–5 с.
  4. Повторить с `forward_timeout_s=10` → ответ 200 через ~3 с.
  5. Проверить, что `Forward` не оставляет висеть поток/соединение (следующий запрос отвечает).

- **T-P0-3c (manual)**
  - 196k prompt (или близкий) и `forward_timeout_s=1800`; убедиться, что менеджер не рвёт на 300 с.
  - Отмена клиента: соединение закрывается, движок получает STOP.

### P0-4. Синхронная постановка в очередь в `RequestModel`

**Файл:** `manager.cs:503-525`, `WaitFor` `330-348`.

**Проблема.** `RequestModel` создаёт поток; только внутри потока `WaitFor` делает `wanted = preset`. Порядок записи зависит от планировщика, а не от порядка вызовов. Last-request-wins не гарантирован.

**Изменение.**
- Под `gate` в `RequestModel`: `wanted = s.Preset; requestSeq++; Monitor.PulseAll`.
- Поток ждёт `loadedDone == s.Preset` / `wanted != s.Preset` / timeout, но **не** меняет `wanted`.
- Выделить `WaitFor` на `QueueRequest` + `AwaitRequest` или передавать `seq`:
  ```csharp
  long seq = ++requestSeq;
  wanted = s.Preset;
  // wait: loadedDone == preset && requestSeq == seq?...
  ```
- Согласовать с `WaitCanonical` (P0-1) и `RequestCustom` (P0-2).

**Приёмочные критерии.**
- Два вызова `RequestModel` подряд: `wanted` сразу равен второму, даже если первый поток ещё не запустился.
- Более новый запрос не вытесняется старым.
- `requestSeq` монотонен, используется `RequestCustom` для проверки владения.

**Тесты.**

- **T-P0-4a (C# unit via reflection)**
  - Создать `Manager` с двумя spec.
  - Вызвать `RequestModel("a")`, затем сразу `RequestModel("b")` (без sleep).
  - Проверить `wanted == "b"` сразу после второго вызова (до того, как потоки отработают).
  - Дождаться завершения: `loaded_preset == "b"`.

- **T-P0-4b (integration stress)**
  - 20 чередующихся запросов A/B с интервалом 20–50 мс.
  - Проверить: финальный `wanted`/`loaded_preset` соответствует последнему запросу; нет более 2–3 стартов; нет исключений/500.

- **T-P0-4c (regression)**
  - Повторить T-P0-1a: это тот же сценарий, но проверяет порядок.

## 4. P1 — следующий спринт

### P1-5. `Engine.Start`: готовность и понятная ошибка

**Файл:** `engine.cs:132-169`, `WaitReady` `242`.

**Изменение.**
- Выделить `StartOnce(Spec)`; убрать дублирование preset/spec.
- Разобрать JSON `strata launch`: `ok`, `reused`, `error.message`.
- `WaitReady` 30 с → 120 с (или конфиг `start_ready_timeout_s`), с учётом контекста.
- Если `ok:true, reused:true` и `WaitReady` не дождался: `Stop()` + один повтор `StartOnce`.
- `OpResult.Message`: `"launch returned ok but engine is not ready"` вместо сырого JSON; в `StateJson.error` — тот же текст.

**Приёмочные критерии.**
- Ошибка в UI не выглядит как JSON `{"ok":true,...}`.
- Зависший reused-движок останавливается и перезапускается один раз.
- 1M-профиль на медленном диске не падает по 30-секундному таймауту.

**Тесты.**

- **T-P1-5a (C# unit)**
  - `ParseLaunchResult` для `ok:true,reused:true`, `ok:false,error.code=2`, пустой строки.
  - `FormatLaunchError` не содержит `schema_version`/`urls` в UI-сообщении.

- **T-P1-5b (integration)**
  - `FAKE_STRATA_REUSE_JSON=1` + unhealthy engine: менеджер делает stop+retry, лог `stop before switch`, `ready`.
  - `FAKE_STRATA_MODE=launch-fail`: `/manager/state.error` содержит человекочитаемый текст, `phase` пустая, нет бесконечного retry.

- **T-P1-5c (manual)**
  - Запуск 1M/512K на холодном кэше; засечь время, проверить `ready`.

### P1-6. `CatalogJson`: один снимок и копия `Specs`

**Файл:** `router.cs:408-428`.

**Изменение.**
- `Snapshot()` один раз до цикла.
- `Specs` копировать под `gate` в локальный список; итерировать копию.
- Убрать вызов `Snapshot()` из цикла (сейчас комментарий противоречит коду).

**Приёмочные критерии.**
- В одном ответе `/v1/models` ровно один `loaded` для варианта, совпадающего по canonical+context.
- Во время `AddModel`/`ApplyConfig` каталог всегда 200 и валидный JSON.

**Тесты.**

- **T-P1-6a (integration, `catalog.test.js`)**
  - 100 раз GET `/v1/models` параллельно с `SaveModelLaunch`/`AddModel` (или `reload-config`).
  - Проверить: все ответы 200, JSON парсится, `data.length` не меньше ожидаемого.
  - Проверить: нет 500 `InvalidOperationException`.

- **T-P1-6b (unit/C#)**
  - Если выделить `BuildCatalog(List<Spec>, State)` — тест с двумя вариантами одного canonical: только 512K `loaded`.
  - Тест: `State` зафиксирован, изменение состояния во время сборки не влияет.

- **T-P1-6c (manual)**
  - Во время свапа обновить дашборд; карточки не должны показывать два `loaded`.

### P1-7. `StatusTick`: не обнулять pids живого движка

**Файл:** `status.cs:106-136`.

**Изменение.**
- `if (running.Count == 0)`:
  - `ProbeResult p = ProbeNow();`
  - если `p == null` — обнулять pids/profile и `NoteEngineGone`;
  - если `p != null` — не обнулять pids/profile; можно оставить прежние.
- Не сбрасывать `profileSlug`, если движок отвечает.

**Приёмочные критерии.**
- При пустом `launch --status`, но живом `/health` дашборд не теряет pid’ы.
- При реально остановленном движке pids = 0.

**Тесты.**

- **T-P1-7a (integration)**
  - Fake `launch --status` всегда `{"running":[]}`; fake engine health loaded.
  - Записать ненулевые `host_pid/server_pid` (например, из launch JSON или задать в fake_strata), вызвать StatusTick несколько раз.
  - Проверить `/manager/state.host_pid/server_pid` не обнулились.
  - Остановить fake engine → pids 0.

- **T-P1-7b (manual)**
  - Dashboard: pid отображается, когда модель загружена.

### P1-8. `Forward`: cleanup в `finally`

**Файл:** `router.cs:341-360`.

**Изменение.**
- `using (HttpWebResponse res = ...)`, `using (Stream src = ...)`.
- `try/finally { try { ctx.Response.Close(); } catch {} }`.
- При ошибке чтения/записи — `req.Abort()` и закрыть response.
- Не писать в `ctx.Response` после `Abort`.

**Приёмочные критерии.**
- После 50 оборванных SSE-запросов менеджер отвечает и не растёт по потокам/памяти.
- Нет `ObjectDisposedException` в логе.

**Тесты.**

- **T-P1-8a (integration)**
  - Fake engine медленно отдаёт SSE.
  - Клиент обрывает соединение через 200 мс; повторить 50 раз.
  - После каждого — `GET /manager/state` 200; в конце — `GET /v1/models` 200.
  - Сравнить `Process.GetCurrentProcess().Threads.Count`/RSS до/после (допуск).

- **T-P1-8b (manual)**
  - Оборвать ответ в OpenCode, затем отправить новый запрос.

### P1-9. UI: `isRunning` во время loading/unloading

**Файл:** `dashboard-view.js:34`; тест `tests/dashboard-view.test.js`.

**Изменение.**
```js
function isRunning(s) {
  return !!s.loaded_preset && !phaseOf(s);
}
```
(или `phaseOf(s) === ""`).

**Приёмочные критерии.**
- При `loaded_preset=A`, `phase=loading`, `phase_preset=B`:
  - `mode=LOADING`;
  - `isRunning=false`;
  - `modelState(A)=idle`;
  - `modelState(B)=load`.
- При `phase=unloading`: A `unload`, `isRunning=false`.
- При `phase=""`, loaded A: A `run`, `isRunning=true`.

**Тесты.**

- **T-P1-9a (Node)**
  - Добавить три кейса в `dashboard-view.test.js`.
  - Проверить `hero`, `swapView`, `modelState`, `queueCount`.

- **T-P1-9b (manual)**
  - Переключить 256K → 512K; на дашборде не должно быть старой карточки RUNNING, пока идёт загрузка.

### P1-10. `Eng.Stop`: fallback, если `launch --stop` не сработал

**Файл:** `engine.cs:218-238`.

**Изменение.**
- После `launch --stop`:
  - `Probe` → если non-null, попробовать `runtime stop --profile` (из `launch --status` или из launch JSON).
  - Если всё ещё non-null — `taskkill /PID <host/child> /T /F` по pid из state/launch.
- Вернуть `OpResult` с понятной ошибкой, если не удалось.

**Приёмочные критерии.**
- Зависший/игнорирующий stop движок всё равно останавливается, worker затем стартует свежий.
- `stop: fail` в логе содержит причину, UI `error` показывает её.
- Нет бесконечного цикла `stop`/`start`.

**Тесты.**

- **T-P1-10a (integration, `stop-fallback.test.js`)**
  - Fake engine с `--ignore-stop`: `launch --stop` возвращает ok, но процесс жив.
  - Менеджер должен вызвать `runtime stop`/kill, затем `launch` стартует новый.
  - Проверить `FAKE_STRATA_CALLS`: `launch --stop`, `runtime stop`, затем `launch`.
  - Проверить `swaps.log`: `stop before switch: ok`/`fail`, затем `ready`.

- **T-P1-10b (failure case)**
  - Fake engine не убивается ничем (эмуляция): менеджер возвращает fail, не зацикливается, `/manager/state.error` содержит текст.

## 5. P2 — техдолг и UX

### P2-11. Coalesce `StopEngine`

**Файл:** `manager.cs:532-539`.
**Изменение:** под `gate`:
```csharp
if (stopPending) return;
stopPending = true;
```
Второй stop не создаёт второй `StopEngineLocked`.
**Тесты:**
- T-P2-11a: два `GET /manager/stop` подряд → в `FAKE_STRATA_CALLS` один `launch --stop`.
- T-P2-11b: stop во время загрузки → один stop, phase unloading, затем stopped.
- T-P2-11c: stop после stopped → 200, без лишних вызовов.

### P2-12. Ошибка stop в `errLine`

**Файл:** `manager.cs:555-568`.
**Изменение:** `errLine = r.Ok ? "" : "stop: " + r.Message;` (и очищать при успешном старте).
**Тесты:**
- T-P2-12a: fake stop fail → `/manager/state.error` содержит `stop:`; фаза пустая; следующий успешный start очищает error.
- T-P2-12b: успешный stop → error пустой.

### P2-13. `Cache-Control: no-store` для JSON/401

**Файл:** `router.cs:362`.
**Изменение:** в `WriteJson` добавить `Cache-Control: no-store`; для 401 — `WWW-Authenticate: Bearer`.
**Тесты:**
- T-P2-13a: `GET /manager/state` без ключа с non-loopback IP → 401 + `Cache-Control: no-store`.
- T-P2-13b: `GET /dashboard-view.js` без ключа → 200 + no-store.
- T-P2-13c: повторить после 401 с правильным ключом — браузер не отдаёт закэшированный 401.

### P2-14. `LogLine`/ротация без гонок

**Файл:** `manager.cs:924`.
**Изменение:** один `lock` на append/rotate; `FileStream(..., FileMode.Append, FileAccess.Write, FileShare.Read)` + `StreamWriter`; ошибки — в `Debug`/последнюю строку.
**Тесты:**
- T-P2-14a: 10 потоков × 1000 `LogLine`; файл существует, строк >= 1000, нет исключений.
- T-P2-14b: файл > 512 КБ; ротация в `.1`, запись продолжается.

### P2-15. Dashboard key label

**Файл:** `dashboard.html:382-397`.
**Изменение:** `<span id="keyLabel">`; `showKey` пишет в `keyLabel`; убрать `querySelector("span")`.
**Тесты:**
- T-P2-15a: Node static test: `id="keyLabel"`.
- T-P2-15b (browser): keybar с ошибкой/без — текст меняется, input предзаполнен, Enter сохраняет.
- T-P2-15c: localStorage заблокирован (симуляция) → toast, страница не падает.

### P2-16. Поведение при `Shutdown`

**Файл:** `manager.cs`, `Shutdown()`.
**Решение:** либо оставить движок (keep-warm) и задокументировать, либо добавить `stop_engine_on_exit` (default false/true — обсудить).
**Тесты:**
- T-P2-16a: закрыть менеджер; проверить, что движок остался/остановился согласно конфигу.
- T-P2-16b: `--no-ui` + Ctrl+C: listener/таймеры остановлены, процесс завершён.
- T-P2-16c: не остаётся orphan `python`/`strata.exe`, если `stop_engine_on_exit=true`.

## 6. Матрица тестов

| ID | Тип | Файл | Что проверяет |
|---|---|---|---|
| T-P0-1a | integration | `concurrency.test.js` | Superseded не возвращается в очередь |
| T-P0-2a/b | integration | `concurrency.test.js` | custom launch: stop unhealthy, нет двойного старта |
| T-P0-3a | C# unit | `manager-state-tests.cs` | config `forward_timeout_s` |
| T-P0-3b | integration | `timeout.test.js` | 504/200 по таймауту |
| T-P0-4a | C# unit | `manager-state-tests.cs` | `wanted` сразу после `RequestModel` |
| T-P0-4b | integration | `concurrency.test.js` | стресс 20 запросов A/B |
| T-P1-5a | C# unit | `manager-state-tests.cs` | парсинг launch JSON/ошибка |
| T-P1-5b | integration | `integration.test.js` | reused+unhealthy → stop/retry |
| T-P1-6a | integration | `catalog.test.js` | каталог под add/reload |
| T-P1-7a | integration | `integration.test.js` | pids не обнуляются |
| T-P1-8a | integration | `forward-cleanup.test.js` | обрыв SSE ×50 |
| T-P1-9a | Node unit | `dashboard-view.test.js` | `isRunning` при loading/unloading |
| T-P1-10a | integration | `stop-fallback.test.js` | stop-fail → runtime stop/kill |
| T-P2-11a | integration | `integration.test.js` | один stop на два вызова |
| T-P2-12a | integration | `integration.test.js` | error stop в state |
| T-P2-13a | integration | `integration.test.js` | no-store на 401/JS |
| T-P2-14a | C# stress | `manager-state-tests.cs` | 10×1000 LogLine |
| T-P2-15a | Node static | `dashboard-view.test.js` | `keyLabel` |
| T-P2-16a | manual/integration | — | shutdown/keep-warm |

## 7. Порядок выполнения

1. **P0-4** (синхронная очередь) — база для P0-1/P0-2.
2. **P0-1** (`WaitCanonical`), тест T-P0-1a.
3. **P0-2** (`RequestCustom`), тесты T-P0-2a/b.
4. **P0-3** (timeout) + config, тесты T-P0-3a/b.
5. **P1-5** (Engine.Start) + T-P1-5a/b.
6. **P1-9** (UI isRunning) + T-P1-9a.
7. **P1-6** (catalog), **P1-7** (pids), **P1-8** (cleanup).
8. **P1-10** (stop fallback).
9. **P2** по одному, с тестами.

После каждого шага:
- `test.bat` (Node + C# + integration);
- `csc /warn:4` (входит в `test.bat`);
- `node --check dashboard-view.js`;
- при UI-изменениях — ручная проверка remote `/dash` через LAN/Tailscale с ключом и без;
- обновить `REVIEW-TODO.md` (отметить `[x]` и ссылку на тест).

## 8. Definition of Done

- [ ] Все P0 закрыты, новые тесты зелёные.
- [ ] `test.bat` проходит: Node + C# + integration.
- [ ] Нет новых предупреждений `/warn:4`.
- [ ] `WaitCanonical`/`RequestModel`/`RequestCustom` покрыты конкурентным тестом.
- [ ] Длинный запрос не рвётся на 300 с; 504 при реальном таймауте.
- [ ] `/v1/models` стабилен под reload/add.
- [ ] Дашборд при переключении не показывает старую модель RUNNING.
- [ ] `README.md` обновлён (новые поля конфига, поведение stop/shutdown).
- [ ] Коммит с описанием и ссылками на тесты.

## 9. Риски

- **P0-1/P0-4** меняют семантику очереди: нужно проверить `RequestCustom`, `RestartEngine`, `WaitCanonical` и UI Start одновременно.
- **P0-3** увеличение timeout может удерживать поток/соединение дольше; проверить лимиты и отмену клиента.
- **P1-10** kill по pid опасен: валидировать, что pid принадлежит `strata`/engine, не убивать чужие процессы; использовать profile/child pid.
- **P1-6** копирование `Specs` под `gate` не должно вызывать `Snapshot()` внутри `lock` (reentrant Monitor допустим, но лучше один снимок).
- **P1-9** изменение `isRunning` влияет на кнопку Start/карточки; проверить все состояния (loaded, loading, unloading, stopped).
- **P2-16** поведение shutdown может измениться для пользователей, которые рассчитывают на keep-warm.

## 10. Прогресс

- [x] **P0-4** — `RequestModel` ставит `wanted`/`requestSeq` синхронно; `WaitCurrent` только ждёт.
- [x] **P0-1** — `WaitCanonical` возвращает `false` на `Superseded`, не возвращая старый пресет в очередь.
- [x] Тесты: `RequestModel installs the queue synchronously`, `WaitCanonical stops when superseded` (C#); коммит `7fa1c45`.
- [x] **P0-2** — `RequestCustom`: очередь синхронно, `active`/phase после `swapGate`, stop любого живого движка (`p != null`).
- [x] Тест: `RequestCustom yields to a newer request` (C#).
- [x] **P0-3** — `forward_timeout_s` (default 900, clamp 1..86400), 504 `gateway_timeout` при превышении.
- [x] Тесты: `forward timeout config parses and saves` (C#), `timeout.test.js` (integration, 504).
- [x] Коммит `e16b2e9` запушен в `origin/main`.
- [x] **P1-5** — `Engine.Start`: разбор launch JSON, `start_ready_timeout_s` (default 120, clamp 10..600), retry после `reused`+не готов, человекочитаемая ошибка.
- [x] Тесты: `launch JSON becomes a human-readable error`, config round-trip (`start_ready_timeout_s`).
- [x] **P1-9** — `isRunning` false при любой фазе; старый пресет больше не RUNNING во время загрузки нового.
- [x] Тест: `a model switch does not paint the old preset as RUNNING` (Node).
- [x] Коммит `8227562` запушен в `origin/main`.
- [x] **P1-6** — `CatalogJson`: одна копия `Specs` + один `Snapshot()` на весь ответ.
- [x] Тест: `catalog uses one snapshot for every model`.
- [x] **P1-7** — `StatusTick` не обнуляет profile/pids, пока `ProbeNow()` видит живой движок.
- [x] Тест: `status tick keeps pids while the engine is alive`.
- [x] **P1-8** — `Forward`: `res`/`src`/`ctx.Response` закрываются в `finally` при обрыве клиента.
- [x] **P1-10** — `Engine.Stop(profile)`: fallback на `runtime stop` по профилю из `StatusTick`, понятная ошибка `still running`; `StopEngineLocked` показывает её в `state.error`.
- [x] Тест: `stop reports a still-running engine instead of raw JSON` (failure path).
- [x] **P2-12** — ошибка stop больше не скрывается (`errLine = r.Ok ? "" : "stop: " + r.Message`).
- [x] Коммит `b134ea5` запушен в `origin/main`.
- [x] **P2-11** — `StopEngine` coalesce: второй stop при `stopPending` не создаёт новый переход.
- [x] Тест: `integration.test.js` — два `/manager/stop` дают один `launch --stop` (по `FAKE_STRATA_CALLS`).
- [x] **P2-13** — `WriteJson` отдаёт `Cache-Control: no-store`; 401 не кэшируется. `WWW-Authenticate` не выставляется: `HttpListenerResponse.Headers` его запрещает, 401 + no-store достаточно.
- [x] **Security (найдено при проверке P2-13)** — auth fail-closed: если `Eng.ApiKey` пуст, `Start()`/ленивый `ReloadKey()` перечитывают файл, иначе удалённые запросы получают 503 `key_unavailable`, а не открытый доступ. Проверено: без ключа/неверный ключ → 401, верный → 200.
- [x] Коммиты `8d6b005` (fail-closed auth) и `823e92b` (без restricted WWW-Authenticate) запушены.
- [x] **P2-14** — `LogLine` сериализует ротацию+append под `logFileGate`.
- [x] Тест: `LogLine survives concurrent writers` (10×100).
- [x] **P2-15** — `keyLabel` по id вместо `querySelector("span")`.
- [x] Тест: статическая проверка `id="keyLabel"` в `dashboard-view.test.js`.
- [x] **P2-16** — закрытие менеджера оставляет движок (keep-warm), это описано в README; отдельного `stop_engine_on_exit` нет.
- [x] Коммит `6c2cae3` запушен в `origin/main`.
- [x] `test.bat`: 12 Node + 19 C# + integration + timeout — зелёные.
