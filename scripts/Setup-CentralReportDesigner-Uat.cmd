@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Setup-CentralReportDesigner-Uat.ps1" %*
pause
