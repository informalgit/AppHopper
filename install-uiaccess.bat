@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-uiaccess.ps1" %*
exit /b %ERRORLEVEL%
