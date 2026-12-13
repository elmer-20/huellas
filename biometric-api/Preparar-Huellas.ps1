$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$pythonPath = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $pythonPath)) { throw 'Ejecute primero Preparar-MySQL.ps1.' }
$java = Get-Command java.exe -ErrorAction Stop
$env:JAVA_HOME = Split-Path (Split-Path $java.Source)
$toolsPath = Join-Path $PSScriptRoot '.tools'
New-Item -ItemType Directory -Path $toolsPath -Force | Out-Null
$mavenVersion = '3.9.9'
$mavenPath = Join-Path $toolsPath "apache-maven-$mavenVersion\bin\mvn.cmd"
if (-not (Test-Path -LiteralPath $mavenPath)) {
    $archivePath = Join-Path $toolsPath "apache-maven-$mavenVersion-bin.zip"
    $downloadUrl = "https://archive.apache.org/dist/maven/maven-3/$mavenVersion/binaries/apache-maven-$mavenVersion-bin.zip"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Write-Host 'Descargando Maven portable para obtener SourceAFIS y sus dependencias...'
    Invoke-WebRequest -UseBasicParsing -Uri $downloadUrl -OutFile $archivePath
    $checksumResponse = Invoke-WebRequest -UseBasicParsing -Uri "$downloadUrl.sha512"
    $checksumMatch = [regex]::Match([string]$checksumResponse.Content, '(?i)\b[0-9a-f]{128}\b')
    $actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA512).Hash
    if (-not $checksumMatch.Success -or $actualHash -ne $checksumMatch.Value) {
        throw 'La descarga de Maven no paso la verificacion SHA512.'
    }
    Expand-Archive -LiteralPath $archivePath -DestinationPath $toolsPath -Force
}
$jarPath = Join-Path $PSScriptRoot 'sourceafis\jars'
$repositoryPath = Join-Path $toolsPath 'maven-repository'
& $mavenPath --batch-mode "-Dmaven.repo.local=$repositoryPath" -f (Join-Path $PSScriptRoot 'sourceafis\pom.xml') org.apache.maven.plugins:maven-dependency-plugin:3.8.1:copy-dependencies '-DincludeScope=runtime' "-DoutputDirectory=$jarPath"
if ($LASTEXITCODE -ne 0) { throw 'No se pudieron descargar los JAR de SourceAFIS.' }
'from pathlib import Path; from dotenv import set_key; p=Path(".env"); assert p.is_file(), "Falta .env"; set_key(str(p), "JARS_DIR", str(Path("sourceafis/jars").resolve()).replace(chr(92), "/"))' | & $pythonPath -
if ($LASTEXITCODE -ne 0) { throw 'No se pudo actualizar JARS_DIR en .env.' }
& (Join-Path $PSScriptRoot 'Iniciar-Redis.ps1')
& $pythonPath (Join-Path $PSScriptRoot 'verificar_servicios.py')
if ($LASTEXITCODE -ne 0) { throw 'Fallo la verificacion de servicios. Revise los mensajes anteriores.' }
Write-Host 'MySQL, Redis y SourceAFIS verificados.' -ForegroundColor Green
