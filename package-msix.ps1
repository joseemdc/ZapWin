param(
    [ValidateSet('x64', 'arm64')]
    [string]$Arch = 'x64',
    [switch]$SelfContained,
    [switch]$NoSign,
    [string]$CertPath = ".\devcert.pfx"
)

$ErrorActionPreference = 'Stop'

# 1. Build zapwin-core.exe for the target architecture and bundle it next to ZapWin
Write-Host "==> 1/3 Compilando motor nativo zapwin-core.exe ($Arch, release)..."
& (Join-Path $PSScriptRoot "build-core.ps1") -Arch $Arch

Push-Location (Join-Path $PSScriptRoot "ZapWin")
try {
    # 2. Generate dev certificate if signing and none exists yet
    if (-not $NoSign -and -not (Test-Path $CertPath)) {
        Write-Host "==> 2/3 Generando certificado de desarrollo alineado con Package.appxmanifest..."
        winapp cert generate --manifest .\Package.appxmanifest --output $CertPath
        Write-Host "    Nota: para instalar el .msix en este equipo, confía en el certificado como admin con:"
        Write-Host "    winapp cert install `"$(Resolve-Path $CertPath)`""
    } else {
        Write-Host "==> 2/3 Certificado listo."
    }

    # 3. Package MSIX using official WinApp CLI workflow
    Write-Host "==> 3/3 Empaquetando ZapWin.csproj como MSIX ($Arch)..."
    $prevSelfContained = $env:ZapWinSelfContained
    if ($SelfContained) {
        $env:ZapWinSelfContained = 'true'
    }
    try {
        $pkgArgs = @('package', '.\ZapWin.csproj', '--arch', $Arch)
        if ($NoSign) {
            $pkgArgs += '--no-sign'
        } else {
            $pkgArgs += @('--cert', $CertPath)
        }
        if ($SelfContained) {
            $pkgArgs += @('--self-contained', '-p', 'SelfContained=true')
        }

        & winapp @pkgArgs
        if ($LASTEXITCODE -ne 0) {
            throw "winapp package falló con código $LASTEXITCODE"
        }
    } finally {
        $env:ZapWinSelfContained = $prevSelfContained
    }

    Write-Host "Paquete MSIX ($Arch) generado correctamente."
} finally {
    Pop-Location
}
