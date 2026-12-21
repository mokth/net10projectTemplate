@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Gate0-Local.ps1" %*
set "gate0Exit=%ERRORLEVEL%"
echo.
if not "%gate0Exit%"=="0" echo Gate 0 local runner did not complete successfully. Check the printed result or build log.
pause
exit /b %gate0Exit%
