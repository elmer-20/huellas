param([string]$ApiUrl = '')

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'AdmisionBiometrica'
$publish = Join-Path $project ('bin\paquete-' + [guid]::NewGuid().ToString('N'))
$destination = Join-Path $PSScriptRoot 'biometric-api\distribucion'
$archive = Join-Path $destination 'AdmisionBiometrica-win-x86.zip'

dotnet publish (Join-Path $project 'AdmisionBiometrica.csproj') -c Release -r win-x86 --self-contained false -p:PublishReadyToRun=false -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw 'No se pudo publicar el ejecutable.' }

Copy-Item -Path (Join-Path $project 'Distribucion\*') -Destination $publish
if (-not [string]::IsNullOrWhiteSpace($ApiUrl)) {
    $parsedApiUrl = $null
    $validApiUrl = [Uri]::TryCreate($ApiUrl, [UriKind]::Absolute, [ref]$parsedApiUrl)
    if (-not $validApiUrl -or $parsedApiUrl.Scheme -ne 'https' -or
        -not [string]::IsNullOrEmpty($parsedApiUrl.UserInfo)) {
        throw 'ApiUrl debe ser una URL HTTPS absoluta sin credenciales.'
    }
    $connection = @{ api_url = $parsedApiUrl.AbsoluteUri.TrimEnd('/') } | ConvertTo-Json -Compress
    Set-Content -LiteralPath (Join-Path $publish 'conexion.json') -Value $connection -Encoding utf8
}
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$temporary = Join-Path $destination ('paquete-' + [guid]::NewGuid().ToString('N') + '.zip')
try {
    $files = Get-ChildItem -LiteralPath $publish | Where-Object Extension -ne '.pdb'
    Compress-Archive -LiteralPath $files.FullName -DestinationPath $temporary -CompressionLevel Optimal
    Move-Item -LiteralPath $temporary -Destination $archive -Force
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
Write-Output $archive
