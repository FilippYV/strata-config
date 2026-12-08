# Strata Monitor (dashboard)

Отдельная веб-панель: показывает загрузку GPU/CPU, скорость prefill/decode, кэш
диалога и последние запросы. Данные берутся из `/metrics` движка Strata.

Панель использует вёрстку из установленного Strata Desktop, поэтому нужен путь к
`app\host\dist` (в репозиторий он не входит).

## Запуск

```bat
set STRATA_APP_DIST=C:\strata\app\host\dist
python dashboard\server.py --port 8090 --host 127.0.0.1 --engine http://127.0.0.1:8080
```

Python можно взять из комплекта Strata:

```bat
C:\strata\terminal\current\python\python.exe dashboard\server.py --port 8090 --engine http://127.0.0.1:8080
```

Откройте `http://127.0.0.1:8090/`.

- `STRATA_APP_DIST` — папка `app\host\dist` из установленного Strata Desktop.
- `--host 0.0.0.0` (по умолчанию) открывает панель всей сети; для локального
  просмотра используйте `--host 127.0.0.1`.
- Ключ движка ищется в `STRATA_API_KEY`, затем в
  `%LOCALAPPDATA%\Strata\launch\*.json` и `~/.strata/data/state.json`.
  Если ключ не находится, передайте `--key <ключ>`.
- Движок должен быть уже запущен; панель только читает его метрики.

## Firewall

Если панель не открывается с другого устройства, разрешите порт 8090:

```powershell
New-NetFirewallRule -DisplayName "Strata Monitor" -Direction Inbound -Protocol TCP -LocalPort 8090 -Action Allow -Profile Private
```
