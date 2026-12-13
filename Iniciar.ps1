$ErrorActionPreference = 'Stop'

# El lector Futronic requiere que la aplicación se ejecute en 32 bits.
$dotnetPath = Join-Path ${env:ProgramFiles(x86)} 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnetPath)) {
    throw 'Falta .NET Desktop Runtime de 32 bits. Instale la versión 8 o posterior.'
}

$projectPath = Join-Path $PSScriptRoot 'AdmisionBiometrica\AdmisionBiometrica.csproj'
$appPath = Join-Path $PSScriptRoot 'AdmisionBiometrica\bin\Release\net8.0-windows\AdmisionBiometrica.dll'
$buildDotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $buildDotnet)) {
    throw 'Falta el SDK de .NET para compilar la aplicación.'
}

$runtimes = & $dotnetPath --list-runtimes
if ($LASTEXITCODE -ne 0 -or -not ($runtimes -match 'Microsoft.WindowsDesktop.App (8|9|[1-9][0-9])\.')) {
    throw 'Falta .NET Desktop Runtime 8 o posterior de 32 bits.'
}

Write-Host 'Compilando la aplicación...'
& $buildDotnet build $projectPath --configuration Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw 'La compilación falló. Revise los errores anteriores y vuelva a presionar Iniciar.'
}

$startInfo = New-Object System.Diagnostics.ProcessStartInfo
$startInfo.FileName = $dotnetPath
$startInfo.Arguments = '"' + $appPath + '"'
$startInfo.WorkingDirectory = Split-Path $appPath
$startInfo.UseShellExecute = $false
$localSettings = Join-Path $PSScriptRoot 'biometric-api\.env'
if (-not $env:BIOMETRIC_DESKTOP_API_KEY -and (Test-Path -LiteralPath $localSettings)) {
    foreach ($line in Get-Content -LiteralPath $localSettings) {
        if ($line -match '^\s*BIOMETRIC_DESKTOP_API_KEY\s*=\s*(\S+)\s*$') {
            $startInfo.EnvironmentVariables['BIOMETRIC_DESKTOP_API_KEY'] = $Matches[1]
            break
        }
    }
}
# Permite usar el runtime instalado sin modificar la configuración global.
$startInfo.EnvironmentVariables['DOTNET_ROLL_FORWARD'] = 'Major'
$appProcess = [System.Diagnostics.Process]::Start($startInfo)
Write-Host "Aplicación iniciada (PID $($appProcess.Id))."
