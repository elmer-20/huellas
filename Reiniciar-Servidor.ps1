$ErrorActionPreference = 'Stop'
# Ejecutar desde Windows inicia Python con la conexión de red de la sesión del usuario.
function Get-ApiListenerIds {
    $connections = @(Get-NetTCPConnection -LocalPort 8080 -State Listen -ErrorAction SilentlyContinue)
    if ($connections.Count -gt 0) {
        return $connections.OwningProcess | Select-Object -Unique
    }
    netstat.exe -ano -p tcp | ForEach-Object {
        if ($_ -match '^\s*TCP\s+\S+:8080\s+\S+\s+LISTENING\s+(\d+)\s*$') {
            [int]$Matches[1]
        }
    } | Select-Object -Unique
}

$serverIds = @(Get-ApiListenerIds)
if ($serverIds.Count -gt 0) {
    $spec = Invoke-RestMethod 'http://127.0.0.1:8080/openapi.json' -TimeoutSec 5
    if ($spec.info.title -ne 'Biometric API v2') {
        throw 'El puerto 8080 pertenece a otro servidor. No se ha detenido.'
    }
    $workspacePython = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'biometric-api\.venv\Scripts\python.exe'))
    foreach ($serverId in $serverIds) {
        $serverProcess = Get-CimInstance Win32_Process -Filter "ProcessId=$serverId"
        $parentProcess = Get-CimInstance Win32_Process -Filter "ProcessId=$($serverProcess.ParentProcessId)"
        if ($serverProcess.ExecutablePath -ne $workspacePython -and $parentProcess.ExecutablePath -ne $workspacePython) {
            throw 'El servidor no pertenece al entorno Python de este proyecto. Cierre su ventana y abra Iniciar-Servidor.cmd.'
        }
        try {
            Stop-Process -Id $serverId -ErrorAction Stop
        } catch {
            throw 'Windows no permite cerrar la API en el puerto 8080. Cierre su consola con Ctrl+C y abra Iniciar-Servidor.cmd.'
        }
    }
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        if (-not @(Get-ApiListenerIds).Count) { break }
        Start-Sleep -Milliseconds 250
    }
}
& (Join-Path $PSScriptRoot 'biometric-api\Iniciar-API.ps1')
