@echo off
setlocal EnableExtensions EnableDelayedExpansion

rem Place this script in the repository root, next to .agents.
set "ROOT=%~dp0"
set "SOURCE=%ROOT%.agents\skills"
set "TARGET=%ROOT%.cursor\skills"

if not exist "%SOURCE%\" (
  echo ERROR: Source folder not found:
  echo   "%SOURCE%"
  echo Expected: .agents\skills\SKILL_NAME\SKILL.md
  exit /b 1
)

if not exist "%TARGET%\" (
  mkdir "%TARGET%" || (
    echo ERROR: Could not create "%TARGET%"
    exit /b 1
  )
)

set /a CREATED=0, EXISTING=0, INVALID=0, FAILED=0
for /d %%D in ("%SOURCE%\*") do (
  if exist "%%~fD\SKILL.md" (
    if exist "%TARGET%\%%~nxD\" (
      echo SKIP existing: %%~nxD
      set /a EXISTING+=1
    ) else (
      rem A broken link or file with the same name must never be overwritten.
      if exist "%TARGET%\%%~nxD" (
        echo SKIP conflicting path: %%~nxD
        set /a EXISTING+=1
      ) else (
        mklink /J "%TARGET%\%%~nxD" "%%~fD" >nul 2>&1
        if errorlevel 1 (
          echo FAILED: %%~nxD
          set /a FAILED+=1
        ) else (
          echo LINKED: %%~nxD
          set /a CREATED+=1
        )
      )
    )
  ) else (
    echo SKIP no SKILL.md: %%~nxD
    set /a INVALID+=1
  )
)

echo.
echo Created: !CREATED!  Existing: !EXISTING!  Not skills: !INVALID!  Failed: !FAILED!
echo Master: .agents\skills
echo Cursor: .cursor\skills
if !FAILED! GTR 0 exit /b 1
exit /b 0
