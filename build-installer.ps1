<#
.SYNOPSIS
    Builds a standalone, zero-certificate Windows .exe installer (Inno Setup)
    for ZapWin (x64 or arm64) into dist\ZapWin-Setup-<Version>-win-<Arch>.exe.
#>
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Arch = 'x64',
    [string]$Version = '1.0.0',
    [switch]$SkipCoreBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$rid = "win-$Arch"
$platform = if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }
$publishDir = Join-Path $repoRoot "dist\publish-$Arch"
$outputDir = Join-Path $repoRoot "dist"

# 1. Build zapwin-core.exe
if (-not $SkipCoreBuild) {
    Write-Host "==> 1/3 Compilando motor nativo zapwin-core.exe ($Arch, release)..." -ForegroundColor Cyan
    & (Join-Path $repoRoot "build-core.ps1") -Arch $Arch
}

# 2. Publish unpackaged self-contained WinUI 3 app
Write-Host "==> 2/3 Publicando ZapWin unpackaged autocontenido ($rid)..." -ForegroundColor Cyan
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
dotnet publish (Join-Path $repoRoot 'ZapWin\ZapWin.csproj') `
    -c Release `
    -r $rid `
    -p:Platform=$platform `
    -p:Version=$Version `
    -p:ZapWinUnpackaged=true `
    -o $publishDir `
    -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet publish falló con código $LASTEXITCODE" }

# 3. Compile Inno Setup .exe installer
Write-Host "==> 3/3 Generando instalador clásico con Inno Setup..." -ForegroundColor Cyan
$iscc = (Get-Command iscc.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1)
if (-not $iscc) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) {
    throw "No se encontró Inno Setup 6 (ISCC.exe). Instálalo con: winget install JRSoftware.InnoSetup"
}

& $iscc `
    "/DAppVersion=$Version" `
    "/DAppArch=$Arch" `
    "/DPublishDir=$publishDir" `
    "/DOutputDir=$outputDir" `
    (Join-Path $repoRoot 'installer\ZapWin.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC.exe falló con código $LASTEXITCODE" }

$exePath = Join-Path $outputDir "ZapWin-Setup-$Version-win-$Arch.exe"
Write-Host "Instalador generado correctamente: $exePath" -ForegroundColor Green
