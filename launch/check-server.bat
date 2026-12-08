@echo off
rem Prints the Strata status and asks the local API for its model catalog.
rem Use it instead of restarting the engine when you only want to check it.
setlocal EnableExtensions
call "%~dp0..\config\env.bat"
if errorlevel 1 exit /b 1

echo === strata launch --status ===
call "%STRATA_CMD%" launch --status
echo.

if not exist "%STRATA_KEY_FILE%" exit /b 0
set /p STRATA_SERVER_KEY=<"%STRATA_KEY_FILE%"
echo === GET http://127.0.0.1:%STRATA_PORT%/v1/models ===
curl.exe -s -H "Authorization: Bearer %STRATA_SERVER_KEY%" "http://127.0.0.1:%STRATA_PORT%/v1/models"
echo.
exit /b 0
