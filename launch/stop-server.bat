@echo off
rem Stops the engine started by these scripts (the manager has its own Stop button).
setlocal EnableExtensions
call "%~dp0..\config\env.bat"
if errorlevel 1 exit /b 1
call "%STRATA_CMD%" launch --stop --yes
exit /b %errorlevel%
