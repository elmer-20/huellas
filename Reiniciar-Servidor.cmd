@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Reiniciar-Servidor.ps1"
if errorlevel 1 pause
