[CmdletBinding()]
param(
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$project = Join-Path $root "HomelabControlCenter\HomelabControlCenter.csproj"
$publishDirectory = Join-Path $root "HomelabControlCenter\bin\Release\net10.0-windows\win-x64\publish"
$installerScript = Join-Path $root "installer\HomelabControlCenter.iss"
$setupPath = Join-Path $root "artifacts\installer\HomelabControlCenter-v1.1.1-win-x64-Setup.exe"

if (-not $SkipPublish) {
    Write-Host "Publishing Homelab Control Center (Release, win-x64)..." -ForegroundColor Cyan
    & dotnet publish $project `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=false
    if ($LASTEXITCODE -ne 0) {
        throw "Application publish failed (exit code $LASTEXITCODE)."
    }
}

if (-not (Test-Path (Join-Path $publishDirectory "HomelabControlCenter.exe"))) {
    throw "Published application was not found in '$publishDirectory'."
}

$iscc = $null
$command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($command) {
    $iscc = $command.Source
}

if (-not $iscc) {
    $candidates = @(
        "C:\Program Files\Inno Setup 7\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 7\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        (Join-Path ${env:LOCALAPPDATA} "Programs\Inno Setup 6\ISCC.exe")
    )
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $iscc) {
    throw "ISCC.exe was not found. Add Inno Setup to PATH or install it in a standard location."
}

New-Item -ItemType Directory -Force -Path (Split-Path $setupPath -Parent) | Out-Null
Write-Host "Compiling installer with '$iscc'..." -ForegroundColor Cyan
& $iscc "/DSourceDir=$publishDirectory" $installerScript
if ($LASTEXITCODE -ne 0) {
    throw "Installer compilation failed (exit code $LASTEXITCODE)."
}

if (-not (Test-Path $setupPath)) {
    throw "Inno Setup finished without creating '$setupPath'."
}

$setup = Get-Item $setupPath
$sizeMb = [Math]::Round($setup.Length / 1MB, 2)
Write-Host ""
Write-Host "Instalator: $($setup.FullName)" -ForegroundColor Green
Write-Host "Size: $sizeMb MB ($($setup.Length) bytes)" -ForegroundColor Green
