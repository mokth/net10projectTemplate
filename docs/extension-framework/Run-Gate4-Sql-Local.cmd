@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Gate3-Sql-Local.ps1" -Gate 4 %*
set "Gate4Exit=%ERRORLEVEL%"
echo.
if not "%Gate4Exit%"=="0" echo Gate 4 SQL proof did not pass. Review the output above.
pause
exit /b %Gate4Exit%
