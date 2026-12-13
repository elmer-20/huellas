$ErrorActionPreference = 'Stop'
$pythonPath = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $pythonPath)) { throw 'Ejecute primero Preparar-MySQL.ps1.' }
$ping = 'from app.config import settings; import redis; r=redis.from_url(settings.REDIS_URL,protocol=2,socket_connect_timeout=2,socket_timeout=2); assert r.ping(); print("Redis OK")'
Push-Location $PSScriptRoot
try {
    $ping | & $pythonPath - 2>$null
    if ($LASTEXITCODE -eq 0) { return }
} catch {
    # Continuar con el servidor local de Laragon.
} finally {
    Pop-Location
}
$redisPath = 'C:\laragon\bin\redis\redis-x64-5.0.14.1\redis-server.exe'
if (-not (Test-Path -LiteralPath $redisPath)) { throw 'No se encontro Redis de Laragon.' }
$runtimePath = Join-Path $PSScriptRoot '.runtime'
New-Item -ItemType Directory -Path $runtimePath -Force | Out-Null
$redisConfig = Join-Path $runtimePath 'redis.conf'
@'
bind 127.0.0.1
port 6379
protected-mode yes
save ""
appendonly no
'@ | Set-Content -LiteralPath $redisConfig -Encoding ASCII
Start-Process -FilePath $redisPath -ArgumentList ('"' + $redisConfig + '"') -WorkingDirectory $runtimePath -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runtimePath 'redis.log') -RedirectStandardError (Join-Path $runtimePath 'redis.err') | Out-Null
Start-Sleep -Seconds 2
Push-Location $PSScriptRoot
try {
    $ping | & $pythonPath -
    if ($LASTEXITCODE -ne 0) { throw 'Redis no responde. Revise .env y .runtime\redis.err.' }
} finally {
    Pop-Location
}
