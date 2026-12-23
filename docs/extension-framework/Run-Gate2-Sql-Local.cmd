@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Gate2-Sql-Local.ps1" %*
set "Gate2Exit=%ERRORLEVEL%"
echo.
if not "%Gate2Exit%"=="0" echo Gate 2 SQL proof did not pass. Review the output above.
pause
exit /b %Gate2Exit%
