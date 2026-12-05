#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [switch]$AllowUnsignedPreview
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $ReleaseDirectory).ProviderPath
$release = Get-Content -LiteralPath (Join-Path $root 'banjian-release.json') -Raw | ConvertFrom-Json
if ($release.schemaVersion -ne 1 -or $release.product -cne 'Banjian' -or $release.platform -cne 'win-x64' -or
    $release.sourceDirty -ne $false -or
    $release.version -isnot [string] -or $release.version.Length -gt 64 -or
    $release.version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z' -or
    $release.appExeSha256 -cnotmatch '\A[a-fA-F0-9]{64}\z' -or $release.appDllSha256 -cnotmatch '\A[a-fA-F0-9]{64}\z') {
    throw 'Expected release metadata from a clean Banjian Windows x64 build.'
}

$name = "Banjian-$($release.version)-win-x64-setup.exe"
$artifact = @($release.artifacts | Where-Object fileName -CEQ $name)
$setup = Get-Item -LiteralPath (Join-Path $root $name)
if ($artifact.Count -ne 1 -or $setup -isnot [IO.FileInfo] -or
    ($setup.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $setup.Length -lt 1 -or $setup.Length -gt 256MB -or
    $setup.Length -ne $artifact[0].sizeBytes) {
    throw 'Banjian setup identity or size does not match the release metadata.'
}
$package = $null
try {
    $package = [IO.File]::Open($setup.FullName, 'Open', 'Read', 'Read')
    $digest = (Get-FileHash -InputStream $package -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($digest -ine $artifact[0].sha256) { throw 'Banjian setup SHA-256 does not match the release metadata.' }
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($setup.FullName)
    $fileVersion = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
    if ($info.ProductName.TrimEnd() -cne 'Banjian' -or $info.CompanyName.TrimEnd() -cne 'Novark Power' -or
        $info.ProductVersion.TrimEnd() -cne $release.version -or
        $fileVersion.ToString(4) -cne $release.windowsVersion -or $fileVersion.ToString(3) -cne $release.version.Split('-')[0]) {
        throw 'Banjian setup product or Windows file version does not match the release metadata.'
    }
    $authenticode = Get-AuthenticodeSignature -LiteralPath $setup.FullName
    $unsignedPreview = $AllowUnsignedPreview -and $release.version.Contains('-') -and
        $release.signing -ceq 'unsigned-candidate' -and $authenticode.Status -eq 'NotSigned'
    $windowsSigned = $release.signing -ceq 'authenticode' -and $authenticode.Status -eq 'Valid' -and
        $authenticode.TimeStamperCertificate
    if (!$unsignedPreview -and !$windowsSigned) {
        throw 'Banjian setup requires a valid Authenticode signature and trusted timestamp.'
    }

    $manifest = Join-Path $root 'banjian-installer.json'
    $signature = "$manifest.sig"
    if ((Test-Path -LiteralPath $manifest) -or (Test-Path -LiteralPath $signature)) {
        throw 'Use a release directory without an existing Banjian installer manifest or signature.'
    }
    $metadata = [ordered]@{
        schemaVersion = 1
        product = 'Banjian'
        kind = 'inno-setup'
        platform = 'win-x64'
        version = $release.version
        fileVersion = $fileVersion.ToString(4)
        fileName = $name
        sizeBytes = $setup.Length
        sha256 = $digest
        appSha256 = $release.appExeSha256.ToLowerInvariant()
        appDllSha256 = $release.appDllSha256.ToLowerInvariant()
    }
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($metadata | ConvertTo-Json -Compress))
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($PublisherCertificate)
    if (!$key) { throw 'The NPDownloader release publisher RSA private key is required.' }
    try {
        if ($key.KeySize -lt 3072 -or $key.KeySize -gt 8192 -or
            [Convert]::ToBase64String($key.ExportParameters($false).Exponent) -cne 'AQAB') {
            throw 'Expected a 3072–8192 bit release RSA certificate with exponent 65537.'
        }
        $signed = $key.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    } finally { $key.Dispose() }

    $created = [Collections.Generic.List[string]]::new()
    try {
        foreach ($entry in @(@{Path = $signature; Bytes = $signed}, @{Path = $manifest; Bytes = $bytes})) {
            $file = [IO.File]::Open($entry.Path, 'CreateNew', 'Write', 'None')
            $created.Add($entry.Path)
            try { $file.Write($entry.Bytes, 0, $entry.Bytes.Length); $file.Flush($true) }
            finally { $file.Dispose() }
        }
    } catch {
        foreach ($path in $created) { [IO.File]::Delete($path) }
        throw
    }
    Get-Item -LiteralPath $manifest,$signature
} finally {
    if ($package) { $package.Dispose() }
}
