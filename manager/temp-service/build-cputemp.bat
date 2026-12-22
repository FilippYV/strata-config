@echo off
rem rebuilds temp-service\strata-cputemp.exe (csc.exe from .NET Framework 4)
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" echo [!] csc.exe not found & exit /b 1
"%CSC%" /nologo /target:exe /optimize+ ^
  /out:"%~dp0strata-cputemp.exe" ^
  /reference:System.dll /reference:System.Core.dll /reference:System.ServiceProcess.dll ^
  /reference:"%~dp0LibreHardwareMonitorLib.dll" ^
  "%~dp0cputemp.cs"
if errorlevel 1 (echo [!] compile failed & exit /b 1)
echo built: %~dp0strata-cputemp.exe
