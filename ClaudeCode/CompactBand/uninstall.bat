@echo off
if not exist "%~dp0tools\setup.ps1" (
  echo Please extract the ZIP file first, then try again.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\setup.ps1" -Remove
set RESULT=%ERRORLEVEL%
pause
exit /b %RESULT%
