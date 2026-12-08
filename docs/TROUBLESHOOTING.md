# Неполадки

## `strata.cmd` не найден

Проверьте путь в `config\env.local.bat`:

```bat
set "STRATA_HOME=C:\strata"
```

Внутри должна быть папка `terminal\current\bin\strata.cmd`. Проверка:

```bat
"%STRATA_CMD%" --version
"%STRATA_CMD%" doctor
```

## `cannot pin ... MiB` / не хватает VRAM

- Закройте llama-server, игры и другие программы, занявшие видеопамять.
- Уменьшите контекст (`--context 128k`) или KV (`--kv q4_0`).
- Уменьшите `RESIDENT_BUDGET_GIB` — эксперты будут чаще читаться с SSD.
- Для двух карт уменьшите `--set layer_split`.
- Проверьте `nvidia-smi` перед запуском: свободная VRAM должна быть больше нуля.

## `gguf-py was not found`

Нужен только при подготовке pack из собственного `.gguf`. Укажите путь:

```bat
set "STRATA_GGUF_PY=D:\llama.cpp\gguf-py"
```

Официальные модели, скачанные через Strata, обычно не требуют этой переменной.

## 401 Unauthorized

Ключ движка и ключ клиента не совпадают.

```bat
"%STRATA_CMD%" launch --show-key --preset share-gyro-s-256k
```

Сравните с `api-key.txt` и с `{env:STRATA_API_KEY}` в opencode. После смены
ключа перезапустите движок (и менеджер, если он используется).

## `address already in use` / порт занят

- Прямой запуск движка использует 8080.
- Менеджер занимает 8080 и держит движок на 8081.
- Не запускайте прямой пресет и менеджер одновременно.

```bat
"%STRATA_CMD%" launch --status
"%STRATA_CMD%" launch --stop --yes
```

## Менеджер: `HttpListener` — отказано в доступе

Один раз из консоли администратора:

```bat
netsh http add urlacl url=http://+:8080/ user=%USERNAME%
```

Без этого менеджер работает только на localhost.

## Dashboard: `Missing from the app bundle`

Укажите папку `app\host\dist` установленного Strata Desktop:

```bat
set "STRATA_APP_DIST=C:\strata\app\host\dist"
```

## Модель не найдена

Проверьте, что в папке есть `.gguf`:

```bat
dir "%GYRO_S_DIR%\*.gguf"
```

Путь задаётся в `config\env.local.bat` (`GYRO_S_DIR`, `GYRO_M_DIR`).

## Первый ответ очень долгий

После старта движок читает экспертов и строит/подгружает pack. Первый запрос
может занять минуты; последующие — секунды. Если долго каждый раз, проверьте
`RESIDENT_BUDGET_GIB` и свободную RAM.

## opencode не видит модель

1. Проверьте API с ключом:

```bat
curl -H "Authorization: Bearer <ключ>" http://127.0.0.1:8080/v1/models
```

2. В `opencode.json` должны совпадать `baseURL` и id модели:
   - напрямую к движку — канонический id (`qwen3.8-flash-next-gyro-gyro-s`);
   - через менеджер — id из `router.json` (`gyro-s-256k`).
3. Перезапустите opencode после правки конфига.
4. Ключ должен быть в переменной `STRATA_API_KEY` (или заменён в файле).

## P100 не держит частоты

Запускайте `.bat` от имени администратора. Проверка:

```bat
nvidia-smi -i 0 -q -d CLOCK
```

На 1080 Ti/3080 Ti фиксация не нужна.
