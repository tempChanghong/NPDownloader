#requires -Version 5.1
[CmdletBinding(DefaultParameterSetName='Available')]
param(
    [Parameter(Mandatory,ParameterSetName='Available')][string]$UpgradeExe,
    [Parameter(Mandatory,ParameterSetName='Available')][System.Security.Cryptography.X509Certificates.X509Certificate2]$CodeSigningCertificate,
    [Parameter(Mandatory,ParameterSetName='Withdrawn')][switch]$Withdrawn,
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$Revision,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][string]$OutputFile,
    [ValidateRange(1,31)][int]$ValidDays = 14
)

$ErrorActionPreference = 'Stop'
$publicKey = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublisherCertificate)
try {
    if (!$publicKey -or $publicKey.KeySize -lt 3072 -or $publicKey.KeySize -gt 8192 -or
        [Convert]::ToBase64String($publicKey.ExportParameters($false).Exponent) -cne 'AQAB') {
        throw 'Expected a 3072–8192 bit release RSA certificate with exponent 65537.'
    }
} finally { if ($publicKey) { $publicKey.Dispose() } }
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($PublisherCertificate)
if (!$key) { throw 'The Downloader release certificate must have its signing key.' }
$encoding = [Text.UTF8Encoding]::new($false)
$now = [DateTimeOffset]::UtcNow
$timeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'"
$culture = [Globalization.CultureInfo]::InvariantCulture
$fields = [ordered]@{
    schemaVersion = 1
    product = 'NPDownloader'
    kind = 'self-upgrade'
    platform = 'win-x64'
    channel = 'stable'
    revision = $Revision
    issuedAt = $now.ToString($timeFormat, $culture)
    expiresAt = $now.AddDays($ValidDays).ToString($timeFormat, $culture)
    state = if ($Withdrawn) { 'withdrawn' } else { 'available' }
}
try {
    if (!$Withdrawn) {
        $artifact = Get-Item -LiteralPath $UpgradeExe
        if ($artifact -isnot [IO.FileInfo] -or $artifact.Length -le 0 -or $artifact.Length -gt 32MB) {
            throw 'Expected a final NPDownloader upgrade EXE up to 32 MiB.'
        }
        $file = [IO.File]::Open($artifact.FullName, 'Open', 'Read', 'Read')
        try {
            $signature = Get-AuthenticodeSignature -LiteralPath $artifact.FullName
            $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($artifact.FullName)
            $version = $info.FileVersion.Trim()
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -cne $CodeSigningCertificate.Thumbprint -or
                $info.ProductName.Trim() -cne 'NPDownloader.SelfUpgrade.WinX64.Handoff1' -or
                $version -cnotmatch '\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){3}\z' -or
                @($version.Split('.') | Where-Object { [int]$_ -gt 65535 }).Count -or
                $artifact.Name -cne "NPDownloader-$version-win-x64-upgrade.exe") {
                throw 'Expected the named, Authenticode-signed NPDownloader handoff installer.'
            }
            $fields.version = $version
            $fields.objectKey = "releases/$version/$($artifact.Name)"
            $fields.sizeBytes = $file.Length
            $fields.sha256 = (Get-FileHash -InputStream $file -Algorithm SHA256).Hash.ToLowerInvariant()
        } finally { $file.Dispose() }
    }
    $payload = $encoding.GetBytes(($fields | ConvertTo-Json -Compress))
    $signed = $key.SignData($payload, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $envelope = [ordered]@{
        payload = [Convert]::ToBase64String($payload)
        signature = [Convert]::ToBase64String($signed)
    }
    $output = [IO.Path]::GetFullPath($OutputFile)
    $stream = [IO.File]::Open($output, 'CreateNew', 'Write', 'None')
    try {
        $bytes = $encoding.GetBytes(($envelope | ConvertTo-Json -Compress))
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
    Write-Output $output
} finally { $key.Dispose() }
