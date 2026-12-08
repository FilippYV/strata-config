@echo off
rem Copy this file to env.local.bat and edit the values for your machine.
rem env.local.bat is git-ignored: it may contain personal paths.

rem Folder where Strata is installed (contains terminal\current\bin\strata.cmd).
set "STRATA_HOME=C:\strata"

rem Folder for models/packs (the value you pass to `strata launch --data-dir`).
set "STRATA_DATA=%STRATA_HOME%\models"

rem Model folders. Point them at the folders that contain the .gguf files.
set "GYRO_S_DIR=%STRATA_DATA%\models\gyro-Gyro-S-uncensored"
set "GYRO_M_DIR=%STRATA_DATA%\models\gyro-Gyro-M"

rem Key used by the engine and by opencode. Generated automatically if missing.
set "STRATA_KEY_FILE=%SHARE_ROOT%\api-key.txt"

rem GPU index from `nvidia-smi -L` (0 for a single card).
set "STRATA_GPU=0"

rem local = only this PC, lan = the local network (key required).
set "STRATA_ACCESS=lan"
set "STRATA_PORT=8080"

rem VRAM/RAM tuning. Lower RESIDENT_BUDGET_GIB if Windows starts swapping.
set "VRAM_RESERVE_MIB=768"
set "RESIDENT_BUDGET_GIB=30"
set "KV_RESIDENT=32768"
set "POOL_WORKERS=8"

rem Optional: gguf-py from llama.cpp, only needed when Strata prepares a pack
rem from your own GGUF file.
rem set "STRATA_GGUF_PY=D:\llama.cpp\gguf-py"
