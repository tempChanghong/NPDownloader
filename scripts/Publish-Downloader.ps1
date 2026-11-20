#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory for this build.' }
$publicKey = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublisherCertificate)
if (!$publicKey -or $publicKey.KeySize -lt 3072 -or $publicKey.KeySize -gt 8192 -or
    [Convert]::ToBase64String($publicKey.ExportParameters($false).Exponent) -cne 'AQAB') { throw 'Expected a 3072–8192 bit release RSA certificate with exponent 65537.' }
$build = Join-Path $repo ('.artifacts/publish-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($build)
try {
    $keyPath = Join-Path $build 'publisher.xml'
    [IO.File]::WriteAllText($keyPath,$publicKey.ToXmlString($false),[Text.UTF8Encoding]::new($false))
    # A different file path alone does not invalidate all incremental resource outputs.
    # Rebuild the worker so the published binary always embeds this publisher.
    & dotnet build (Join-Path $repo 'src/NPDownloader.Worker/NPDownloader.Worker.csproj') -c Release -t:Rebuild --artifacts-path (Join-Path $build 'intermediate') "-p:ReleasePublicKeyFile=$keyPath" -o (Join-Path $build 'worker')
    if ($LASTEXITCODE -ne 0) { throw 'Worker build failed.' }
    & dotnet build (Join-Path $repo 'src/NPDownloader.App/NPDownloader.App.csproj') -c Release --artifacts-path (Join-Path $build 'intermediate') -o (Join-Path $build 'ui')
    if ($LASTEXITCODE -ne 0) { throw 'Downloader UI build failed.' }
    $null = [IO.Directory]::CreateDirectory($output)
    foreach ($name in @('NPDownloader.Worker.exe','NPDownloader.Worker.exe.config','NPDownloader.Core.dll')) {
        Copy-Item -LiteralPath (Join-Path $build "worker/$name") -Destination $output -ErrorAction Stop
    }
    foreach ($name in @('NPDownloader.exe','NPDownloader.exe.config')) {
        Copy-Item -LiteralPath (Join-Path $build "ui/$name") -Destination $output -ErrorAction Stop
    }
    Write-Output $output
} finally { $publicKey.Dispose() }
