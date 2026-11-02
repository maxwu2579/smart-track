@echo off
rem Requests administrator rights, then runs Setup-CameraFtp.ps1.
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File ""%~dp0Setup-CameraFtp.ps1""'"
