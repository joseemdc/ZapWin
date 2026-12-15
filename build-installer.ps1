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

# 2a. WinUI 3 unpackaged dotnet publish -o workaround: copy compiled .xbf files from bin into publishDir
$binOutDir = Join-Path $repoRoot "ZapWin\bin\$platform\Release\net10.0-windows10.0.26100.0\$rid"
$xbfCount = 0
if (Test-Path $binOutDir) {
    Get-ChildItem -Path $binOutDir -Filter "*.xbf" -Recurse | Where-Object { $_.FullName -notmatch "\\AppX\\|\\publish\\" } | ForEach-Object {
        $rel = $_.FullName.Substring($binOutDir.Length + 1)
        $dest = Join-Path $publishDir $rel
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
        Copy-Item -Force $_.FullName $dest
        $xbfCount++
    }
}
Write-Host "==> 2a/3 Copied $xbfCount compiled XAML (.xbf) files into publish folder" -ForegroundColor Cyan

# Sanity-check required WinUI 3 unpackaged assets (PRI + XBF + icons + fonts + core)
foreach ($req in @(
    'ZapWin.exe',
    'ZapWin.pri',
    'App.xbf',
    'MainWindow.xbf',
    'CallWindow.xbf',
    'MainPage.xbf',
    'Controls\ChatWallpaperView.xbf',
    'Assets\Square44x44Logo.targetsize-48_altform-unplated.png',
    'Assets\Fonts\WhatsAppEmoji.ttf',
    'zapwin-core.exe'
)) {
    if (-not (Test-Path (Join-Path $publishDir $req))) {
        throw "Falta archivo crítico en la publicación unpackaged: $req"
    }
}

# 2b. Bundle Visual C++ runtime DLLs app-locally so ZapWin launches on clean Windows PCs without VC++ Redist
$vcDlls = @('vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll', 'msvcp140_2.dll', 'concrt140.dll')
$vcSearchDirs = @()
$vsRoots = @(
    "${env:ProgramFiles}\Microsoft Visual Studio\2022",
    "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022",
    "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019"
)
foreach ($vsRoot in $vsRoots) {
    if (Test-Path $vsRoot) {
        $found = Get-ChildItem -Path $vsRoot -Directory -Recurse -Filter "Microsoft.VC*.CRT" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "\\$Arch\\Microsoft\.VC" } |
            Sort-Object FullName -Descending |
            Select-Object -ExpandProperty FullName
        if ($found) { $vcSearchDirs += $found }
    }
}
$hostArch = $env:PROCESSOR_ARCHITECTURE.ToLowerInvariant()
if (($Arch -eq 'x64' -and $hostArch -eq 'amd64') -or ($Arch -eq 'arm64' -and $hostArch -eq 'arm64')) {
    $vcSearchDirs += "$env:WINDIR\System32"
}
$bundledCount = 0
foreach ($dll in $vcDlls) {
    foreach ($dir in $vcSearchDirs) {
        $src = Join-Path $dir $dll
        if (Test-Path $src) {
            Copy-Item -Force $src (Join-Path $publishDir $dll)
            $bundledCount++
            break
        }
    }
}
Write-Host "==> 2b/3 Bundled $bundledCount VC++ runtime DLLs for $Arch" -ForegroundColor Cyan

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
