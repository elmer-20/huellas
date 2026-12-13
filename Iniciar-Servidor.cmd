@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0biometric-api\Iniciar-API.ps1"
if errorlevel 1 pause
