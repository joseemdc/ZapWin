<#
.SYNOPSIS
    Launches ZapWin in realistic --mockup showcase mode (no real account or local DB touched)
    for taking clean GitHub README screenshots.
.EXAMPLE
    .\Scripts\launch-mockup.ps1
    .\Scripts\launch-mockup.ps1 -OnSandbox
#>
param(
    [switch]$OnSandbox
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectDir = Join-Path $repoRoot 'ZapWin'

if ($OnSandbox) {
    Write-Host 'Launching ZapWin --mockup inside Windows Sandbox...' -ForegroundColor Cyan
    winapp run $projectDir -c Release --devtools off --on sandbox --detach -- --mockup
    return
}

# Prefer installed AppExecutionAlias if registered, otherwise run built Release binary via winapp run
$aliasPath = (Get-Command zapwin.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1)
if (-not $aliasPath) {
    $candidate = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\zapwin.exe'
    if (Test-Path $candidate) {
        $aliasPath = $candidate
    }
}

if ($aliasPath) {
    Start-Process -FilePath $aliasPath -ArgumentList '--mockup'
    Write-Host 'ZapWin lanzado en modo mockup (zapwin.exe --mockup).' -ForegroundColor Green
} else {
    winapp run $projectDir -c Release --devtools off --detach -- --mockup
}
