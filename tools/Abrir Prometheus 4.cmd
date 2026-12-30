@echo off
setlocal
set "TEMP=%~dp0Perfil\Temp"
set "TMP=%TEMP%"
if not exist "%TEMP%\." mkdir "%TEMP%"
if not exist "%TEMP%\." exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Launch-Portable.ps1" %*
