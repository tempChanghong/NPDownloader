#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineBundle,
    [Parameter(Mandatory)][string]$TargetBundle,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][string]$BaseUri,
    [Parameter(Mandatory)][string]$OutputFile
)

$ErrorActionPreference = 'Stop'

. "$PSScriptRoot/Read-ToolsBundle.ps1"

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFile)
if (Test-Path -LiteralPath $destination) { throw 'Output file already exists.' }
$base = $null
if (![uri]::TryCreate($BaseUri, [UriKind]::Absolute, [ref]$base) -or $base.Scheme -ne 'https' -or !$base.Host -or
    $base.UserInfo -or $BaseUri -match '[?#\\\s\p{Cc}\p{Cf}]' -or
    $BaseUri -match '(?i)(?:%2f|%5c)|/(?:\.|%2e){1,2}(?:/|$)') {
    throw 'Expected an HTTPS directory URL without credentials, query, fragment or traversal.'
}
$directoryUri = [uri]::new($base.AbsoluteUri.TrimEnd('/') + '/')
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublisherCertificate)
try {
    if (!$key -or $key.KeySize -lt 3072 -or $key.KeySize -gt 8192 -or
        [Convert]::ToBase64String($key.ExportParameters($false).Exponent) -cne 'AQAB') {
        throw 'Expected a 3072–8192 bit RSA publisher key with exponent 65537.'
    }
    $baseline = Get-BundleRelease $BaselineBundle $key $directoryUri
    $target = Get-BundleRelease $TargetBundle $key $directoryUri
    if ([version]$target.version -le [version]$baseline.version) { throw 'Target version must be newer than baseline.' }
    if ($target.url -ieq $baseline.url) { throw 'Both release files map to the same URL.' }
} finally { if ($key) { $key.Dispose() } }

$json = [ordered]@{releases=@($baseline, $target)} | ConvertTo-Json -Depth 4
$parent = [IO.Path]::GetDirectoryName($destination)
$null = [IO.Directory]::CreateDirectory($parent)
$temp = Join-Path $parent ('.pilot-catalog-' + [guid]::NewGuid().ToString('N') + '.tmp')
$writer = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    try {
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
        $writer.Write($bytes, 0, $bytes.Length)
        $writer.Flush($true)
    } finally { $writer.Dispose() }
    [IO.File]::Move($temp, $destination)
} finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
Write-Output $destination
