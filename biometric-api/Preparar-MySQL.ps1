$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$pythonPath = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $pythonPath)) {
    $laragonPython = 'C:\laragon\bin\python\python-3.10\python.exe'
    if (Test-Path -LiteralPath $laragonPython) {
        $python = $laragonPython
    } else {
        $pythonCommand = Get-Command python.exe -ErrorAction Stop
        $python = $pythonCommand.Source
    }
    & $python -m venv .venv
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo crear el entorno Python.' }
}
& $pythonPath -m pip install -e .
if ($LASTEXITCODE -ne 0) { throw 'No se pudieron instalar las dependencias.' }
& $pythonPath setup_mysql.py
if ($LASTEXITCODE -ne 0) { throw 'No se pudo preparar MySQL. Revise Laragon y DATABASE_URL en .env.' }
