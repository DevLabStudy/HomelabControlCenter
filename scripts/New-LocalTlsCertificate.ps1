param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$DnsName,

    [string]$IPAddress,

    [string]$OutputDirectory = ".\certificates"
)

$ErrorActionPreference = "Stop"

$outputPath = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $outputPath -Force | Out-Null

$ca = New-SelfSignedCertificate `
    -Type Custom `
    -Subject "CN=HomeLab Control Center Local CA" `
    -CertStoreLocation "Cert:\CurrentUser\My" `
    -KeyAlgorithm RSA `
    -KeyLength 3072 `
    -HashAlgorithm SHA256 `
    -KeyUsage CertSign, CRLSign, DigitalSignature `
    -KeyExportPolicy NonExportable `
    -NotAfter (Get-Date).AddYears(10) `
    -TextExtension @("2.5.29.19={critical}{text}ca=1&pathlength=0")

$sanEntries = @("DNS=$DnsName")
if (-not [string]::IsNullOrWhiteSpace($IPAddress)) {
    $parsedAddress = $null
    if (-not [System.Net.IPAddress]::TryParse($IPAddress, [ref]$parsedAddress)) {
        throw "Nieprawidłowy adres IP: $IPAddress"
    }
    $sanEntries += "IPAddress=$IPAddress"
}

$serverCertificate = New-SelfSignedCertificate `
    -Type Custom `
    -Subject "CN=$DnsName" `
    -CertStoreLocation "Cert:\CurrentUser\My" `
    -Signer $ca `
    -KeyAlgorithm RSA `
    -KeyLength 3072 `
    -HashAlgorithm SHA256 `
    -KeyUsage DigitalSignature, KeyEncipherment `
    -KeyExportPolicy Exportable `
    -NotAfter (Get-Date).AddYears(2) `
    -TextExtension @(
        "2.5.29.17={text}$($sanEntries -join '&')",
        "2.5.29.37={text}1.3.6.1.5.5.7.3.1",
        "2.5.29.19={critical}{text}ca=0"
    )

$caPath = Join-Path $outputPath "homelab-local-ca.cer"
$serverPath = Join-Path $outputPath "homelab-server.pfx"
$pfxPassword = Read-Host "Ustaw hasło chroniące klucz prywatny certyfikatu serwera" -AsSecureString

Export-Certificate -Cert $ca -FilePath $caPath -Type CERT -Force | Out-Null
Export-PfxCertificate -Cert $serverCertificate -FilePath $serverPath -Password $pfxPassword | Out-Null

Write-Host "Certyfikat CA (publiczny): $caPath"
Write-Host "Certyfikat serwera (z kluczem prywatnym): $serverPath"
Write-Host "Klucz CA pozostaje nieeksportowalny w magazynie CurrentUser\My."
