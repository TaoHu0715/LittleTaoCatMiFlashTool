@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0sign-file.ps1" -Pfx "%~dp0..\signing\cert.pfx" %*
exit /b %errorlevel%
