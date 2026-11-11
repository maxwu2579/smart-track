@echo off
rem Requests administrator rights, then runs Setup-SapFolders.ps1 for the account that double-clicked it.
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File ""%~dp0Setup-SapFolders.ps1"" -SmartTrackUser ""%USERDOMAIN%\%USERNAME%""'"
