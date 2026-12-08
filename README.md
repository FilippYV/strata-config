# Strata: переносимый конфиг

Набор конфигов и скриптов для запуска локальной **Strata** на своей машине и
подключения её к **opencode**. Репозиторий не содержит моделей, ключей и
бинарников — только текстовые конфиги, которые друг адаптирует под своё железо.

Проверено на:

| Машина | Запуск |
|---|---|
| GTX 1080 Ti 11 ГБ | Gyro-S/M, 256k, k8v4, vision на CPU |
| RTX 3080 Ti 12 ГБ + Tesla P100 16 ГБ | Gyro-M, 128k, q4_0, сплит 8 |

## Что внутри

```
config\
  env.bat                    общие переменные для всех .bat
  env.local.example.bat      шаблон: скопировать в env.local.bat и править
  new-key.ps1                создаёт api-key.txt, если его нет
  opencode.local.example.json    opencode -> движок напрямую (:8080)
  opencode.manager.example.json  opencode -> менеджер (:8080)
  AGENTS.example.md          пример правил для opencode
launch\
  launch-single-gyro-s-256k.bat   один GPU, Gyro-S, 256k, k8v4
  launch-single-gyro-m-256k.bat   один GPU, Gyro-M, 256k, k8v4
  launch-two-gpu-3080ti-p100.bat  два GPU, 3080 Ti + P100, 128k q4_0
  check-server.bat                статус и /v1/models
  stop-server.bat                 остановить движок
manager\                     необязательный менеджер моделей (C#) + примеры router/groups
dashboard\                   необязательная веб-панель Monitor (Python)
docs\HARDWARE.md             как подобрать контекст/KV/резервы под свою карту
docs\TROUBLESHOOTING.md      частые ошибки
```

## Требования

- Windows 10/11 x64.
- NVIDIA GPU. Примеры рассчитаны на 11–16 ГБ VRAM; на 8 ГБ начните с 64k и q4_0.
- 32 ГБ RAM желательно: часть экспертов живёт в памяти.
- Место на диске: Gyro-S ~55 ГБ, Gyro-M ~86 ГБ, плюс pack (может занимать десятки ГБ).
- Установленная Strata (`strata --version`).
- Python 3.10+ — только для dashboard.
- .NET Framework 4 — только для сборки менеджера (входит в Windows).

## 1. Установить Strata

Установщик (`Strata-setup.exe`) и модели в репозиторий не входят. Установите
Strata обычным способом и проверьте:

```bat
strata --version
strata doctor
```

Для Tesla P100 нужен **cuda12**-движок: в cuda13 нет кода для P100. Для GTX 1080 Ti
(sm_61) тоже используйте cuda12. Strata при обновлении сохраняет cuda12.

Модель можно скачать через меню `strata launch` (выбрать семейство и размер) или
указать свой `.gguf` через `--model-path`. Модели и pack'и занимают много места,
поэтому держите их вне git, например в `C:\strata-models`.

Примеры в `launch\` указывают на файлы `gyro-Gyro-S-uncensored` и `gyro-Gyro-M`.
Если у вас их нет, используйте официальную модель из каталога Strata: удалите
`--model-path` из `.bat` (или задайте свой путь) и оставьте `--model Gyro-S` /
`--model Gyro-M` — Strata возьмёт модель из `--data-dir`.

## 2. Клонировать и настроить

> Репозиторий приватный: попросите владельца добавить вас в Collaborators
> (GitHub → Settings → Collaborators), иначе `git clone` вернёт 404.

```bat
git clone https://github.com/FilippYV/strata-config C:\strata-share
cd C:\strata-share
copy config\env.local.example.bat config\env.local.bat
```

Откройте `config\env.local.bat` и поправьте:

```bat
set "STRATA_HOME=C:\strata"          rem где установлена Strata
set "STRATA_DATA=C:\strata-models"   rem куда качать модели/pack'и
set "GYRO_S_DIR=%STRATA_DATA%\models\gyro-Gyro-S-uncensored"
set "GYRO_M_DIR=%STRATA_DATA%\models\gyro-Gyro-M"
set "STRATA_GPU=0"                   rem индекс карты из nvidia-smi -L
```

`env.local.bat` в git не попадает — это ваши личные пути.

Проверьте план запуска (ничего не меняет):

```bat
launch\launch-single-gyro-s-256k.bat --plan
```

## 3. Первый запуск

```bat
launch\launch-single-gyro-s-256k.bat
```

Скрипт сам создаст `api-key.txt`, если файла ещё нет, и запустит движок на
`http://127.0.0.1:8080/v1`. Проверка:

```bat
launch\check-server.bat
```

- Администратор нужен только для фиксации частот Tesla P100.
- Логи: `%LOCALAPPDATA%\Strata\launch\<пресет>.engine.log`.
- Остановить: `launch\stop-server.bat`.
- Первый ответ после старта медленный (движок читает экспертов с диска) —
  это нормально.

## 4. Подключить opencode

Скопируйте пример, сохранив старый конфиг:

```bat
copy "%USERPROFILE%\.config\opencode\opencode.json" "%USERPROFILE%\.config\opencode\opencode.json.bak"
copy config\opencode.local.example.json "%USERPROFILE%\.config\opencode\opencode.json"
```

Ключ передаётся через переменную окружения, а не лежит в JSON:

```bat
setx STRATA_API_KEY "<ключ из api-key.txt>"
```

После `setx` откройте новый терминал и перезапустите opencode. В списке моделей
появятся `Gyro-S` и `Gyro-M`.

- `config\opencode.local.example.json` — движок напрямую (порт 8080).
- `config\opencode.manager.example.json` — через менеджер (см. ниже).

Правила для агента (необязательно):

```bat
copy config\AGENTS.example.md "%USERPROFILE%\.config\opencode\AGENTS.md"
```

## 5. Менеджер моделей (необязательно)

Менеджер держит один порт и сам переключает пресет при смене модели в opencode.

```bat
manager\build.bat
copy manager\router.example.json manager\router.json
copy manager\groups.example.json manager\groups.json
```

В `manager\router.json` поправьте пути (`strata_cmd`, `api_key_file`, `work_dir`,
`--model-path`, `--data-dir`). Проверка без запуска:

```bat
manager\manager.exe --self-check
manager\manager.exe
```

Менеджер слушает 8080, движок — 8081. Для доступа по LAN один раз выполните от
администратора:

```bat
netsh http add urlacl url=http://+:8080/ user=%USERNAME%
```

Подробности — в `manager\README.md`. Не запускайте менеджер и прямой пресет на
8080 одновременно.

## 6. Dashboard (необязательно)

```bat
set "STRATA_APP_DIST=C:\strata\app\host\dist"
python dashboard\server.py --port 8090 --engine http://127.0.0.1:8080
```

Откройте `http://127.0.0.1:8090/`. Подробности — в `dashboard\README.md`.

## 7. Подогнать под свою карту

Коротко:

- Начните с `--context 128k --kv q4_0 --vision off`, затем поднимайте.
- 11–12 ГБ одна карта: `vision cpu`, `VRAM_RESERVE_MIB=768`,
  `RESIDENT_BUDGET_GIB=19-30`.
- Две карты: `--gpu-roles "1=main,0=helper"` и `--set layer_split=8`;
  индексы смотрите в `nvidia-smi -L`.
- Мало VRAM: уменьшайте контекст, KV и `layer_split`.
- Мало RAM: уменьшайте `RESIDENT_BUDGET_GIB`.
- Свободной VRAM после загрузки должно оставаться ~1 ГБ.

Полная таблица флагов и ориентиры по KV — в `docs\HARDWARE.md`.
Ошибки и их лечение — в `docs\TROUBLESHOOTING.md`.

## Безопасность

- `api-key.txt`, `config\env.local.bat`, модели, логи и `*.exe` уже в `.gitignore`.
- Ключи в конфигах opencode — только через `{env:STRATA_API_KEY}`.
- Не публикуйте `%LOCALAPPDATA%\Strata\launch\*.json`: там лежат ключи пресетов.
- `--access lan` открывает движок в локальную сеть; без ключа не оставляйте.
