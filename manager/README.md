# Strata Manager (необязательный компонент)

Один процесс `manager.exe`, который держит движок Strata за фиксированным портом и
переключает модель по запросу из opencode. Без менеджера opencode подключается к
движку напрямую, но смена модели означает перезапуск пресета вручную.

```
opencode :8080  ->  manager.exe  ->  strata engine :8081
```

## Сборка

Нужен только .NET Framework 4 (входит в Windows), без SDK:

```bat
manager\build.bat
```

Появится `manager\manager.exe`. Готовый exe в git не лежит.

## Настройка

1. Скопируйте `router.example.json` в `router.json`.
2. Скопируйте `groups.example.json` в `groups.json`.
3. В `router.json` поправьте пути под свою машину:
   - `strata_cmd` — путь к `strata.cmd`;
   - `api_key_file` — файл с ключом (тот же, что у opencode и launch-скриптов);
   - `work_dir` — папка, где запускается Strata;
   - `groups_file`, `log` — файлы менеджера;
   - в каждом `launch`: `--model-path` и `--data-dir`.
4. Проверьте конфиг без запуска портов:

```bat
manager\manager.exe --self-check
```

5. Запустите:

```bat
manager\manager.exe
```

Менеджер слушает `public_port` (по умолчанию 8080), движок — `engine_port` (8081).
Модели из `router.json` появляются в `/v1/models`; при выборе модели opencode
менеджер сам останавливает старый пресет и поднимает новый.

## Доступ по сети

Для LAN/Tailscale менеджер регистрирует wildcard-адрес. Один раз из консоли
администратора:

```bat
netsh http add urlacl url=http://+:8080/ user=%USERNAME%
```

Без этого менеджер откатится на `localhost` и запишет причину в `bind.log`.
Запросы не с loopback требуют ключ из `api_key_file`.

## Полезные команды

```bat
curl -H "Authorization: Bearer <key>" http://127.0.0.1:8080/v1/models
curl http://127.0.0.1:8080/manager/state
curl -X POST "http://127.0.0.1:8080/manager/start?model=gyro-s-256k"
curl -X POST http://127.0.0.1:8080/manager/stop
```

Встроенная панель: `http://127.0.0.1:8080/dash/`.
Внешняя панель Monitor: `dashboard\server.py` на порту 8090 (см. `dashboard\README.md`).

## Страница `/harness`: добавить модели в opencode

В секции **Модели** на `/dash` есть кнопка «Импортировать в Harness (OpenCode) →» —
она открывает `http://127.0.0.1:8080/harness/`. На странице выбирается группа
моделей, галочками отмечаются нужные модели, и собираются два блока с кнопками
«Скопировать»:

- JSON провайдера `strata_engine` для `opencode.json` (ключи — псевдо-id менеджера,
  `baseURL` — `http://localhost:8080/v1`, capability/limit/variants по каждой модели);
- самодостаточная инструкция по добавлению отмеченных моделей в opencode (JSON уже
  внутри неё) — её можно отдать агенту или выполнить вручную.

Данные страница берёт из `GET /manager/harness` (группы, модели, ключ движка; как и
остальные данные, для не-loopback нужен `Authorization: Bearer <ключ>`). Если модели
или группы изменились в менеджере, нажмите **Reload config** на `/dash` и обновите
страницу.

## Ограничения

- Код рассчитан на семейство Gyro: канонические имена собираются как
  `qwen3.8-flash-next-gyro-gyro-*`. Для другого семейства поправьте
  `Manager.CanonicalFor` в `manager\manager.cs` и поля `canonical` в `router.json`.
- Пути в `router.json` не раскрывают переменные окружения — пишите абсолютные.
- `clock_args`/`clock_script` нужны только для фиксации частот Tesla P100;
  на обычной карте оставьте их пустыми.
- Свои сборки (в `launch` есть `--custom-label`) должны нести и `--save-preset <id>`:
  менеджер передаёт его только для них (у обычных карточек по-прежнему отбрасывает).
  Иначе Strata 0.1.78 называет launch-профиль по базовой модели и контексту, и
  официальная сборка с файнтюном конфликтуют за один `launch\<model>-<ctx>.json`.
- Закрытие менеджера не останавливает движок (keep-warm): выгружайте модель через Stop
  или `strata launch --stop`.
- `manager.exe` привязан к своей папке: `router.json`, `dashboard.html`,
  `dashboard-view.js`, `harness.html` и `harness-view.js` должны лежать рядом с exe.
- Тесты: `manager\test.bat` (Node: `dashboard-view` и `harness-view`, C#: состояния
  менеджера и `/manager/harness`, интеграционный тест с фейковым `strata` — без GPU
  и реальной модели).
