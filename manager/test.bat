@echo off
rem manager tests: dashboard state derivation (Node), transition state (C#),
rem full load/unload cycle against a fake strata CLI (Node + compiled manager)
setlocal
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" echo [!] csc.exe not found at "%CSC%". & exit /b 1

echo [1/3] dashboard view-model
node --test "%~dp0tests\dashboard-view.test.js"
if errorlevel 1 exit /b 1
node --test "%~dp0tests\harness-view.test.js"
if errorlevel 1 exit /b 1
node --test "%~dp0tests\chat-view.test.js"
if errorlevel 1 exit /b 1

echo.
echo [2/3] manager transition state
"%CSC%" /nologo /target:exe /warn:4 /out:"%~dp0tests\manager-state-tests.exe" ^
  /reference:System.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll ^
  "%~dp0json.cs" "%~dp0config.cs" "%~dp0engine.cs" "%~dp0launch.cs" "%~dp0manager.cs" ^
  "%~dp0router.cs" "%~dp0status.cs" "%~dp0profiles.cs" "%~dp0chat.cs" "%~dp0tests\manager-state-tests.cs"
if errorlevel 1 exit /b 1
"%~dp0tests\manager-state-tests.exe"
if errorlevel 1 exit /b 1

echo.
echo [3/3] integration: load and unload a fake model
"%CSC%" /nologo /target:winexe /warn:4 /out:"%~dp0tests\manager-under-test.exe" ^
  /reference:System.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll ^
  /reference:System.Drawing.dll /reference:System.Windows.Forms.dll ^
  "%~dp0json.cs" "%~dp0config.cs" "%~dp0engine.cs" "%~dp0launch.cs" "%~dp0manager.cs" ^
  "%~dp0router.cs" "%~dp0status.cs" "%~dp0ui.cs" "%~dp0profiles.cs" "%~dp0settings.cs" ^
  "%~dp0launchedit.cs" "%~dp0chat.cs" "%~dp0chatui.cs" "%~dp0program.cs"
if errorlevel 1 exit /b 1
set STRATA_MANAGER_EXE=%~dp0tests\manager-under-test.exe
node --test "%~dp0tests\integration.test.js"
if errorlevel 1 exit /b 1
node --test "%~dp0tests\timeout.test.js"
if errorlevel 1 exit /b 1
node --test "%~dp0tests\queue.test.js"
if errorlevel 1 exit /b 1
node --test "%~dp0tests\functional.test.js"
if errorlevel 1 exit /b 1
node --test "%~dp0tests\chat.test.js"
exit /b %errorlevel%
