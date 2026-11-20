#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$PackageManifest,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$SigningCertificate,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$installerFile = Get-Item -LiteralPath $Installer
$manifestFile = Get-Item -LiteralPath $PackageManifest
$meta = Get-Content -Raw -LiteralPath ($installerFile.FullName + '.json') | ConvertFrom-Json
$manifest = Get-Content -Raw -LiteralPath $manifestFile.FullName | ConvertFrom-Json
$version = [version]$meta.installerVersion
if ($version.Revision -lt 0 -or $version.ToString(4) -cne $meta.installerVersion -or
    ($version.ToString().Split('.') | Where-Object { [int]$_ -gt 65535 }) -or
    $manifest.rid -cne 'win-x64' -or $manifest.selfContained -ne $true -or $manifest.version -cne $meta.version -or
    $manifest.packageId -cne ('NPEduTools-' + $meta.version)) { throw 'Invalid NPEduTools installer metadata.' }
$installerHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $installerFile.FullName).Hash.ToLowerInvariant()
$manifestHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $manifestFile.FullName).Hash.ToLowerInvariant()
if ($installerHash -ne $meta.sha256 -or $manifestHash -ne $meta.packageManifestSha256) { throw 'Package build hashes do not match.' }
$hostMember = 'app/Host/NPEduTools.Host.dll'
$hostEntry = @($manifest.files | Where-Object { $_.path.Replace('\','/') -ieq $hostMember })
$hostFile = Join-Path $manifestFile.DirectoryName $hostMember
if ($hostEntry.Count -ne 1 -or !(Test-Path -LiteralPath $hostFile -PathType Leaf) -or
    (Get-FileHash -Algorithm SHA256 -LiteralPath $hostFile).Hash -ine $hostEntry[0].sha256 -or
    (Get-Item -LiteralPath $hostFile).Length -ne $hostEntry[0].length) { throw 'Published Host assembly does not match its package manifest.' }
$identity = [Reflection.AssemblyName]::GetAssemblyName($hostFile)
if ($identity.Name -cne 'NPEduTools.Host' -or $identity.Version -ne $version) {
    throw 'The packaged Host assembly version must match the four-part installer version.'
}
$displayVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($hostFile).ProductVersion
if ($displayVersion -match '^v?(\d+\.\d+\.\d+(?:\.\d+)?)(?=$|\s|\+)') {
    $observed = [version]$Matches[1]
    $expected = if ($observed.Revision -lt 0) { $version.ToString(3) } else { $version.ToString(4) }
    if ($observed.ToString() -ne $expected) { throw 'The Host status label refers to a different release.' }
}
$key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($SigningCertificate)
if (!$key -or $key.KeySize -lt 3072 -or $key.KeySize -gt 8192 -or
    [Convert]::ToBase64String($key.ExportParameters($false).Exponent) -cne 'AQAB') { throw 'A 3072–8192 bit RSA release signing key with exponent 65537 is required.' }
$null = [IO.Directory]::CreateDirectory($OutputDirectory)
$destination = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ("NPEduTools-$version-win-x64.npupdate.zip")
$temporary = $destination + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    $lines = @('NPDownloader-release-v1','NPEduTools','win-x64',$version.ToString(4),$installerHash,$manifestHash)
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($lines -join "`n") + "`n")
    $signature = $key.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $stream = [IO.File]::Open($temporary,[IO.FileMode]::CreateNew)
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
        try {
            foreach ($entry in @(@('release.manifest',$bytes),@('release.sig',$signature))) {
                $dst = $archive.CreateEntry($entry[0],[IO.Compression.CompressionLevel]::NoCompression).Open()
                try { $dst.Write($entry[1],0,$entry[1].Length) } finally { $dst.Dispose() }
            }
            $dst = $archive.CreateEntry('setup.exe',[IO.Compression.CompressionLevel]::NoCompression).Open()
            try {
                $inputFile = $installerFile.OpenRead()
                try { $inputFile.CopyTo($dst) } finally { $inputFile.Dispose() }
            } finally { $dst.Dispose() }
        } finally { $archive.Dispose() }
        $stream.Flush($true)
    } finally { $stream.Dispose() }
    [IO.File]::Move($temporary,$destination)
    [pscustomobject]@{ path=$destination; version=$version.ToString(4); sha256=(Get-FileHash -LiteralPath $destination).Hash.ToLowerInvariant(); sizeBytes=(Get-Item -LiteralPath $destination).Length }
} finally {
    $key.Dispose()
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
