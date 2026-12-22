@echo off
rem Right-click -> Run as administrator, or double-click and confirm UAC.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','%~dp0uninstall-cputemp-service.ps1'"
