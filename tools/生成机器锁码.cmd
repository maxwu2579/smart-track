@echo off
chcp 65001 >nul
"C:\Dev\SmartTrackV2\backend\.venv\Scripts\python.exe" -I "%~dp0machine_lock_tool.py" %*
pause
