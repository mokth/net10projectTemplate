@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-Gate0-Web-Local.ps1"
set "gate0WebExit=%ERRORLEVEL%"
echo.
if not "%gate0WebExit%"=="0" echo Local web fixture did not complete successfully. Check the printed log.
pause
exit /b %gate0WebExit%
