$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$pythonPath = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
if (netstat.exe -ano -p tcp | Select-String '^\s*TCP\s+\S+:8080\s+\S+\s+LISTENING\s+\d+\s*$') {
    $apiReady = $false
    try {
        $spec = Invoke-RestMethod 'http://127.0.0.1:8080/openapi.json' -TimeoutSec 3
        if ($spec.info.title -eq 'Biometric API v2') {
            $health = Invoke-RestMethod 'http://127.0.0.1:8080/health' -TimeoutSec 3
            $apiReady = $health.status -eq 'ok'
        }
    } catch {
        # El puerto puede estar ocupado por otro servicio o por una API que aun no responde.
    }
    if ($apiReady) {
        Write-Host 'Biométrico de Huellas ya responde en http://127.0.0.1:8080/docs.'
        Write-Host 'Para cargar cambios de la API, use Reiniciar-Servidor.cmd.'
        return
    }
    throw 'El puerto 8080 esta ocupado y Biométrico de Huellas no responde correctamente. Revise el proceso que usa ese puerto.'
}
if (-not (Test-Path -LiteralPath $pythonPath)) {
    throw 'Ejecute primero Preparar-MySQL.ps1.'
}
$bundledJdk = Get-ChildItem (Join-Path $PSScriptRoot '.tools') -Directory -Filter 'jdk-17*' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($bundledJdk) {
    $env:JAVA_HOME = $bundledJdk.FullName
    $env:Path = (Join-Path $bundledJdk.FullName 'bin') + ';' + $env:Path
} else {
    $java = Get-Command java.exe -ErrorAction Stop
    $env:JAVA_HOME = Split-Path (Split-Path $java.Source)
}
& (Join-Path $PSScriptRoot 'Iniciar-MySQL.ps1')
& (Join-Path $PSScriptRoot 'Iniciar-Redis.ps1')
& $pythonPath setup_mysql.py
if ($LASTEXITCODE -ne 0) { throw 'No se pudo preparar la base de datos.' }
& $pythonPath verificar_servicios.py
if ($LASTEXITCODE -ne 0) { throw 'Fallo la comprobacion de los servicios.' }
& $pythonPath -m uvicorn app.main:app --host 127.0.0.1 --port 8080
if ($LASTEXITCODE -ne 0) { throw 'Uvicorn no pudo iniciar la API en el puerto 8080.' }
