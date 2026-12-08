@echo off
rem Two NVIDIA GPUs, example from an RTX 3080 Ti 12 GB + Tesla P100 16 GB machine.
rem GPU 1 (RTX 3080 Ti) = main, GPU 0 (Tesla P100) = helper; 8 dense layers stay on
rem the helper, the rest + head + draft + verify run on the main card.
rem
rem This preset needs administrator rights: it locks the P100 clocks first.
rem On a machine without a P100 delete the nvidia-smi line and set CLOCK=none.
rem
rem   launch-two-gpu-3080ti-p100.bat --plan   show the plan, change nothing
rem
rem Edit paths and tuning in config\env.local.bat (copy it from env.local.example.bat).
setlocal EnableExtensions
call "%~dp0..\config\env.bat"
if errorlevel 1 exit /b 1
set "STRATA_GPU_ROLES=1=main,0=helper"
set "LAYER_SPLIT=8"
set "VRAM_RESERVE_MIB=768"
set "VRAM_RESERVE_LATER_MIB=1172"
set "RESIDENT_BUDGET_GIB=19"

if not exist "%STRATA_CMD%" (
  echo [!] strata.cmd not found: "%STRATA_CMD%"
  echo     Set STRATA_HOME in config\env.local.bat.
  exit /b 1
)
if not exist "%GYRO_M_DIR%\*.gguf" (
  echo [!] Gyro-M model not found in "%GYRO_M_DIR%"
  echo     Set GYRO_M_DIR in config\env.local.bat, or download the model first.
  exit /b 1
)

rem P100 clock lock (ignore the error on other cards).
nvidia-smi -i 0 -ac 715,1328 >nul 2>&1

set /p STRATA_SERVER_KEY=<"%STRATA_KEY_FILE%"
if not defined STRATA_SERVER_KEY (
  echo [!] Empty API key file: "%STRATA_KEY_FILE%"
  exit /b 1
)

call "%STRATA_CMD%" launch --save-preset share-best-2gpu --family gyro --model Gyro-M --model-path "%GYRO_M_DIR%" --data-dir "%STRATA_DATA%" --context 128k --kv q4_0 --vision off --drafting mtp --gpu-roles "%STRATA_GPU_ROLES%" --set layer_split=%LAYER_SPLIT% --set vram-reserve-mib=%VRAM_RESERVE_MIB% --set vram-reserve-later-mib=%VRAM_RESERVE_LATER_MIB% --set resident-budget-gib=%RESIDENT_BUDGET_GIB% --access %STRATA_ACCESS% --port %STRATA_PORT% --api-key-env STRATA_SERVER_KEY --restart --yes --no-tui %*
if errorlevel 1 exit /b %errorlevel%

echo.
echo %* | findstr /i /c:"--plan" >nul
if errorlevel 1 echo Strata is starting on http://127.0.0.1:%STRATA_PORT%/v1
echo API key: %STRATA_KEY_FILE%
exit /b 0
