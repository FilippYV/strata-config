@echo off
rem Single NVIDIA GPU (GTX 1080 Ti 11 GB and similar): Gyro-M, 256k, k8v4 KV,
rem vision reader on CPU, MTP drafting. Gyro-M is the larger, slower model;
rem use it when answer quality matters more than decode speed.
rem
rem   launch-single-gyro-m-256k.bat                 start it
rem   launch-single-gyro-m-256k.bat --plan          show the plan, change nothing
rem   launch-single-gyro-m-256k.bat --context 128k  override the context for this start
rem
rem Edit paths and tuning in config\env.local.bat (copy it from env.local.example.bat).
setlocal EnableExtensions
call "%~dp0..\config\env.bat"
if errorlevel 1 exit /b 1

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

set /p STRATA_SERVER_KEY=<"%STRATA_KEY_FILE%"
if not defined STRATA_SERVER_KEY (
  echo [!] Empty API key file: "%STRATA_KEY_FILE%"
  exit /b 1
)

call "%STRATA_CMD%" launch --save-preset share-gyro-m-256k --family gyro --model Gyro-M --model-path "%GYRO_M_DIR%" --data-dir "%STRATA_DATA%" --context 256k --kv k8v4 --vision cpu --drafting mtp --gpu %STRATA_GPU% --set vram-reserve-mib=%VRAM_RESERVE_MIB% --set resident-budget-gib=%RESIDENT_BUDGET_GIB% --set kv-resident=%KV_RESIDENT% --set pool-workers=%POOL_WORKERS% --set host-core=sibling --access %STRATA_ACCESS% --port %STRATA_PORT% --api-key-env STRATA_SERVER_KEY --restart --yes --no-tui %*
if errorlevel 1 exit /b %errorlevel%

echo.
echo %* | findstr /i /c:"--plan" >nul
if errorlevel 1 echo Strata is starting on http://127.0.0.1:%STRATA_PORT%/v1
echo API key: %STRATA_KEY_FILE%
exit /b 0
