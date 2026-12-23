@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Gate3-Sql-Local.ps1" -Gate 4A %*
set "Gate4AExit=%ERRORLEVEL%"
if not "%Gate4AExit%"=="0" echo Gate 4A SQL proof did not pass. Review output above.
pause
exit /b %Gate4AExit%
