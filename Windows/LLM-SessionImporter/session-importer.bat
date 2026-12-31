@echo off
call python "%~dp0session_importer.py" %*
set "RC=%ERRORLEVEL%"
if not "%~1"=="" exit /b %RC%
if "%RC%"=="0" ("%SystemRoot%\System32\timeout.exe" /t 5) else pause
exit /b %RC%
