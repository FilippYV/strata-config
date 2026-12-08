@echo off
rem Shared environment for the launch scripts.
rem Machine-specific overrides go to config\env.local.bat (not committed).

if not defined SHARE_ROOT for %%I in ("%~dp0..") do set "SHARE_ROOT=%%~fI"

rem Load local overrides first: they may change STRATA_HOME and the model folders.
if exist "%~dp0env.local.bat" call "%~dp0env.local.bat"

if not defined STRATA_HOME set "STRATA_HOME=C:\strata"
if not defined STRATA_CMD set "STRATA_CMD=%STRATA_HOME%\terminal\current\bin\strata.cmd"
if not defined STRATA_DATA set "STRATA_DATA=%STRATA_HOME%\models"
if not defined STRATA_KEY_FILE set "STRATA_KEY_FILE=%SHARE_ROOT%\api-key.txt"
if not defined GYRO_S_DIR set "GYRO_S_DIR=%STRATA_DATA%\models\gyro-Gyro-S-uncensored"
if not defined GYRO_M_DIR set "GYRO_M_DIR=%STRATA_DATA%\models\gyro-Gyro-M"

rem Single-GPU defaults (GTX 1080 Ti 11 GB). Change them in env.local.bat.
if not defined STRATA_GPU set "STRATA_GPU=0"
if not defined STRATA_ACCESS set "STRATA_ACCESS=lan"
if not defined STRATA_PORT set "STRATA_PORT=8080"
if not defined VRAM_RESERVE_MIB set "VRAM_RESERVE_MIB=768"
if not defined RESIDENT_BUDGET_GIB set "RESIDENT_BUDGET_GIB=30"
if not defined KV_RESIDENT set "KV_RESIDENT=32768"
if not defined POOL_WORKERS set "POOL_WORKERS=8"

if not exist "%STRATA_KEY_FILE%" (
  echo [env] API key file not found, generating one...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0new-key.ps1" "%STRATA_KEY_FILE%"
  if errorlevel 1 (
    echo [!] Could not create "%STRATA_KEY_FILE%".
    exit /b 1
  )
)
exit /b 0
