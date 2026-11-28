#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Read-ConsoleInstallerRelease.ps1"
$root = (Get-Item -LiteralPath $ReleaseDirectory).FullName
$portable = Get-Content -LiteralPath (Join-Path $root 'console-release.json') -Raw | ConvertFrom-Json
if ($portable.schemaVersion -ne 1 -or $portable.platform -cne 'win-x64' -or $portable.version -isnot [string] -or
    $portable.version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z' -or
    $portable.version.Length -gt 64 -or $portable.fileName -cne "NPEduConsole-$($portable.version)-win-x64.zip") {
    throw 'Expected the original Windows x64 Console ZIP release manifest.'
}
$zip = Get-Item -LiteralPath (Join-Path $root $portable.fileName)
if ($zip -isnot [IO.FileInfo] -or $zip.Length -ne $portable.sizeBytes -or $zip.Length -gt 256MB -or
    (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash -ine $portable.sha256) {
    throw 'Console portable ZIP failed its release checksum.'
}
$setup = Join-Path $root "NPEduConsole-$($portable.version)-win-x64-setup.exe"
$metadata = Get-ConsoleInstallerMetadata $setup $zip.FullName $portable.version
$manifest = Join-Path $root 'console-installer.json'
$signature = "$manifest.sig"
if ((Test-Path -LiteralPath $manifest) -or (Test-Path -LiteralPath $signature)) {
    throw 'Installer metadata already exists. Sign into a fresh release directory.'
}
$bytes = [Text.UTF8Encoding]::new($false).GetBytes(($metadata | ConvertTo-Json -Compress))
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($PublisherCertificate)
if (!$key) { throw 'The Console release publisher RSA private key is required.' }
try {
    if ($key.KeySize -lt 2048 -or $key.KeySize -gt 8192) { throw 'Expected a 2048 to 8192 bit publisher RSA key.' }
    $signed = $key.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
}
finally { $key.Dispose() }
$created = $false
$createdSignature = $false
try {
    $out = [IO.File]::Open($signature, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $createdSignature = $true
    try { $out.Write($signed,0,$signed.Length); $out.Flush($true) } finally { $out.Dispose() }
    $out = [IO.File]::Open($manifest, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $created = $true
    try { $out.Write($bytes,0,$bytes.Length); $out.Flush($true) } finally { $out.Dispose() }
}
catch {
    if ($created) { [IO.File]::Delete($manifest) }
    if ($createdSignature) { [IO.File]::Delete($signature) }
    throw
}
Get-Item -LiteralPath $manifest,$signature
