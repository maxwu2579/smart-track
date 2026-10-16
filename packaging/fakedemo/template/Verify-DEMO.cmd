@echo off
rem Smart Track V2 - INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY
rem Runs scripts\Verify-Package.ps1 with Windows PowerShell 5.1 (execution policy bypassed for this process only).
title Smart Track V2 - Verify-DEMO - INTERNAL FAKE DEMO
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Verify-Package.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
pause
exit /b %RC%
