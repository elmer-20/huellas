@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0biometric-api\Preparar-Huellas.ps1"
if errorlevel 1 goto fin
echo.
echo Preparacion terminada. Iniciando el servidor. Mantenga esta ventana abierta.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0biometric-api\Iniciar-API.ps1"
:fin
pause
