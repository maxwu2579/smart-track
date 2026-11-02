@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Collect-SmartTrackDiagnostics.ps1" %*
pause
