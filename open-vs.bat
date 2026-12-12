@echo off
pwsh.exe -NoProfile -File "%~dp0open-vs.ps1" %*
exit /b %ERRORLEVEL%
