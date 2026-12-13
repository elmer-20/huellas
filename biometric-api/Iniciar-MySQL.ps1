$ErrorActionPreference = 'Stop'
$pythonPath = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
Push-Location $PSScriptRoot
try {
    $probe = @'
import socket
from sqlalchemy.engine import make_url
from app.config import settings
url = make_url(settings.DATABASE_URL)
try:
    with socket.create_connection((url.host or 'localhost', url.port or 3306), timeout=2):
        pass
except OSError:
    raise SystemExit(1 if url.host in ('localhost', '127.0.0.1') and (url.port or 3306) == 3306 else 2)
'@
    $probe | & $pythonPath -
    if ($LASTEXITCODE -eq 0) { return }
    if ($LASTEXITCODE -ne 1) { throw 'MySQL no responde en DATABASE_URL. Inicie el servidor configurado.' }
    $mysqlRoot = 'C:\laragon\bin\mysql\mysql-8.0.30-winx64'
    $server = Join-Path $mysqlRoot 'bin\mysqld.exe'
    if (-not (Test-Path -LiteralPath $server)) { throw 'Inicie MySQL desde Laragon.' }
    if (-not (Get-Process mysqld -ErrorAction SilentlyContinue)) {
        Start-Process -FilePath $server -ArgumentList ('--defaults-file="' + $mysqlRoot + '\my.ini"') -WorkingDirectory $mysqlRoot -WindowStyle Hidden | Out-Null
    }
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        Start-Sleep -Seconds 1
        $probe | & $pythonPath -
        if ($LASTEXITCODE -eq 0) { Write-Host 'MySQL OK'; return }
    }
    throw 'MySQL no pudo arrancar. Inicielo desde Laragon y vuelva a ejecutar Iniciar-Servidor.cmd.'
} finally {
    Pop-Location
}
