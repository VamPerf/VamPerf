@echo off
if not exist "%~dp0tools\setup.ps1" (
  echo Please unpack the whole zip file first. Then start this file again from the unpacked folder.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\setup.ps1" -Action Uninstall %*
set result=%errorlevel%
echo.
pause
exit /b %result%
