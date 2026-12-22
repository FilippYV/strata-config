@echo off
rem compiles manager.cs with the built-in .NET Framework 4 compiler; no SDK needed
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" echo [!] csc.exe not found at "%CSC%". & exit /b 1
"%CSC%" /nologo /target:winexe /optimize+ ^
  /reference:System.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll ^
  /reference:System.Drawing.dll /reference:System.Windows.Forms.dll ^
  /out:"%~dp0manager.exe" "%~dp0json.cs" "%~dp0config.cs" "%~dp0engine.cs" "%~dp0launch.cs" "%~dp0manager.cs" "%~dp0router.cs" "%~dp0status.cs" "%~dp0ui.cs" "%~dp0profiles.cs" "%~dp0settings.cs" "%~dp0launchedit.cs" "%~dp0chat.cs" "%~dp0chatui.cs" "%~dp0program.cs"
if errorlevel 1 (echo [!] compile failed. & exit /b 1)
echo built: %~dp0manager.exe
