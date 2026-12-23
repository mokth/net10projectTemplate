@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Gate3-Sql-Local.ps1" %*
set "Gate3Exit=%ERRORLEVEL%"
echo.
if not "%Gate3Exit%"=="0" echo Gate 3 SQL proof did not pass. Review the output above.
pause
exit /b %Gate3Exit%
