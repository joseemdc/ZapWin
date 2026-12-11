param(
    [ValidateSet('', 'x64', 'arm64')]
    [string]$Arch = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Arch)) {
    $osArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    $Arch = if ($osArch -eq 'arm64') { 'arm64' } else { 'x64' }
}

$hostIsArm64 = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().Equals('Arm64', [StringComparison]::OrdinalIgnoreCase)
$isCrossCompile = ($Arch -eq 'arm64' -and -not $hostIsArm64) -or ($Arch -eq 'x64' -and $hostIsArm64)
$rustTarget = if ($Arch -eq 'arm64') { 'aarch64-pc-windows-msvc' } else { 'x86_64-pc-windows-msvc' }

function Find-WorkingVcVars {
    param([string]$TargetArch, [bool]$HostArm64)

    $batNames = if ($TargetArch -eq 'arm64') {
        if ($HostArm64) { @('vcvarsarm64.bat', 'vcvars64.bat', 'vcvarsall.bat') }
        else { @('vcvarsamd64_arm64.bat', 'vcvarsall.bat') }
    } else {
        @('vcvars64.bat', 'vcvarsall.bat')
    }

    $roots = New-Object System.Collections.Generic.List[string]
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $req = if ($TargetArch -eq 'arm64') { 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' } else { 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64' }
        $installPaths = & $vswhere -all -products * -requires $req -property installationPath 2>$null
        foreach ($r in $installPaths) {
            if (-not [string]::IsNullOrWhiteSpace($r) -and -not $roots.Contains($r)) { $roots.Add($r) }
        }
        $allPaths = & $vswhere -all -products * -property installationPath 2>$null
        foreach ($r in $allPaths) {
            if (-not [string]::IsNullOrWhiteSpace($r) -and -not $roots.Contains($r)) { $roots.Add($r) }
        }
    }

    $fallbacks = @(
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Enterprise",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Professional",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\BuildTools",
        "${env:ProgramFiles}\Microsoft Visual Studio\18\Community"
    )
    foreach ($f in $fallbacks) {
        if ((Test-Path $f) -and (-not $roots.Contains($f))) { $roots.Add($f) }
    }

    foreach ($root in $roots) {
        $vcDir = Join-Path $root "VC"
        $hasHeader = Get-ChildItem -Path (Join-Path $vcDir "Tools\MSVC") -Filter "vcruntime.h" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $hasHeader) { continue }
        foreach ($bn in $batNames) {
            $bat = Join-Path $vcDir "Auxiliary\Build\$bn"
            if (Test-Path $bat) {
                $arg = if ($bn -eq 'vcvarsall.bat') {
                    if ($TargetArch -eq 'arm64') { if ($HostArm64) { 'arm64' } else { 'amd64_arm64' } } else { 'x64' }
                } else { '' }
                return @{ Path = $bat; Arg = $arg }
            }
        }
    }

    return $null
}

$vc = Find-WorkingVcVars -TargetArch $Arch -HostArm64 $hostIsArm64
$coreDir = Join-Path $PSScriptRoot "zapwin-core"
$cargoCmd = if ($isCrossCompile) { "cargo build --release --target $rustTarget" } else { "cargo build --release" }

if ($vc) {
    $initCmd = if ($vc.Arg) { "`"$($vc.Path)`" $($vc.Arg)" } else { "`"$($vc.Path)`"" }
    Write-Host "Building zapwin-core ($Arch) with MSVC: $($vc.Path) $($vc.Arg)"
    cmd /c "$initCmd >nul && cd /d `"$coreDir`" && $cargoCmd"
} else {
    Write-Host "No vcvars batch file found; building zapwin-core ($Arch) with current PATH..."
    Push-Location $coreDir
    try {
        if ($isCrossCompile) {
            cargo build --release --target $rustTarget
        } else {
            cargo build --release
        }
    } finally {
        Pop-Location
    }
}

if ($LASTEXITCODE -ne 0) {
    throw "zapwin-core build failed with exit code $LASTEXITCODE"
}

$exe = if ($isCrossCompile) {
    Join-Path $coreDir "target\$rustTarget\release\zapwin-core.exe"
} else {
    Join-Path $coreDir "target\release\zapwin-core.exe"
}
$dest = Join-Path $PSScriptRoot "ZapWin\zapwin-core.exe"
Copy-Item $exe $dest -Force
Write-Host "Copied $exe -> $dest"
