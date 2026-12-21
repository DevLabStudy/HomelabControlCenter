[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter()]
    [ValidateNotNullOrEmpty()]
    [string]$DnsName = 'localhost',

    [Parameter()]
    [string[]]$AdditionalDnsNames = @(),

    [Parameter()]
    [string]$CertificatePath = '',

    [Parameter()]
    [string]$PrivateKeyPath = '',

    [Parameter()]
    [string]$CaUrl = '',

    [Parameter()]
    [string]$CaPath = '',

    [Parameter()]
    [string]$Provisioner = '',

    [Parameter()]
    [ValidateRange(1, 87600)]
    [int]$ValidityHours = 8760,

    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if ([string]::IsNullOrWhiteSpace($localAppData)) {
    throw 'Cannot determine the LocalAppData directory.'
}

$appDirectory = Join-Path $localAppData 'HomelabControlCenter'
$settingsPath = Join-Path $appDirectory 'settings.json'

if ([string]::IsNullOrWhiteSpace($CaUrl) -or [string]::IsNullOrWhiteSpace($CaPath)) {
    if (-not (Test-Path -LiteralPath $settingsPath -PathType Leaf)) {
        throw ('Settings file "{0}" was not found. Save the CA URL and path in the app or pass -CaUrl and -CaPath.' -f $settingsPath)
    }

    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace($CaUrl)) {
        $CaUrl = [string]$settings.caUrl
    }
    if ([string]::IsNullOrWhiteSpace($CaPath)) {
        $CaPath = [string]$settings.caPath
    }
}

$parsedCaUrl = $null
if (-not [Uri]::TryCreate($CaUrl, [UriKind]::Absolute, [ref]$parsedCaUrl) -or
    ($parsedCaUrl.Scheme -ne [Uri]::UriSchemeHttp -and $parsedCaUrl.Scheme -ne [Uri]::UriSchemeHttps)) {
    throw 'The CA URL must be a valid HTTP or HTTPS URL.'
}

$CaPath = [Environment]::ExpandEnvironmentVariables($CaPath.Trim())
if (-not (Test-Path -LiteralPath $CaPath -PathType Leaf)) {
    throw 'The CA root certificate specified by CaPath does not exist.'
}

if ([string]::IsNullOrWhiteSpace($CertificatePath)) {
    $CertificatePath = Join-Path $appDirectory 'certs\localhost.crt'
}
if ([string]::IsNullOrWhiteSpace($PrivateKeyPath)) {
    $PrivateKeyPath = Join-Path $appDirectory 'certs\localhost.key'
}

$CertificatePath = [IO.Path]::GetFullPath($CertificatePath)
$PrivateKeyPath = [IO.Path]::GetFullPath($PrivateKeyPath)
$outputDirectory = Split-Path -Parent $CertificatePath
$keyDirectory = Split-Path -Parent $PrivateKeyPath

if ([string]::Equals($CertificatePath, $PrivateKeyPath, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The certificate and private key paths must be different.'
}

if (-not $Force) {
    if (Test-Path -LiteralPath $CertificatePath) {
        throw ('Certificate "{0}" already exists. Use -Force to replace it.' -f $CertificatePath)
    }
    if (Test-Path -LiteralPath $PrivateKeyPath) {
        throw ('Private key "{0}" already exists. Use -Force to replace it.' -f $PrivateKeyPath)
    }
}

$step = Get-Command step -CommandType Application -ErrorAction SilentlyContinue
if ($null -eq $step) {
    throw 'The step command was not found. Install Smallstep CLI and add it to PATH.'
}

New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
if ($keyDirectory -ne $outputDirectory) {
    New-Item -ItemType Directory -Path $keyDirectory -Force | Out-Null
}

$resolvedCaPath = (Resolve-Path -LiteralPath $CaPath).Path
$arguments = @(
    'ca', 'certificate',
    $DnsName,
    $CertificatePath,
    $PrivateKeyPath,
    '--ca-url', $CaUrl,
    '--root', $resolvedCaPath,
    '--not-after', "$ValidityHours`h"
)

foreach ($name in ($AdditionalDnsNames | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })) {
    $arguments += @('--san', $name.Trim())
}
if (-not [string]::IsNullOrWhiteSpace($Provisioner)) {
    $arguments += @('--provisioner', $Provisioner.Trim())
}
if ($Force) {
    $arguments += '--force'
}

if ($PSCmdlet.ShouldProcess($CertificatePath, 'Create a local TLS certificate through the configured CA')) {
    & $step.Source @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "The step command exited with code $LASTEXITCODE."
    }
    Write-Output "Certyfikat: $CertificatePath"
    Write-Output "Klucz prywatny: $PrivateKeyPath"
}
