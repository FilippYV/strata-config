Strata CPU temperature service
================================

strata-cputemp.exe  Windows service StrataCpuTemp (LocalSystem, startup Automatic).
                    Polls CPU temperature and CPU package power every 2 s and writes
                    C:\ProgramData\Strata\cpu-temp.json
                    (plus C:\ProgramData\Strata\cpu-temp.log for diagnostics).
cputemp.cs           Source (C#, built with csc.exe from .NET Framework 4).
LibreHardwareMonitorLib.dll, BlackSharp.Core.dll, DiskInfoToolkit.dll,
HidSharp.dll, RAMSPDToolkit-NDD.dll, System.*.dll
                    LibreHardwareMonitorLib 0.9.6 (MPL-2.0) and its dependencies,
                    https://github.com/LibreHardwareMonitor/LibreHardwareMonitor
PawnIO_setup.exe    Official signed PawnIO driver installer,
                    https://github.com/namazso/PawnIO.Setup (GPL-2.0 with exception)

Install as administrator:
  powershell -ExecutionPolicy Bypass -File install-cputemp-service.ps1
  (installs/updates PawnIO if needed, creates service StrataCpuTemp start=auto
   as LocalSystem, starts it and prints cpu-temp.json)

Remove:
  powershell -ExecutionPolicy Bypass -File uninstall-cputemp-service.ps1

Console/debug run (non-admin shows the error state):
  strata-cputemp.exe --console
