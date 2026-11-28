#requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Choose a new output directory.' }
$null = [IO.Directory]::CreateDirectory($destination)
$testProject = Join-Path $PSScriptRoot 'NPDownloader.Core.Tests/NPDownloader.Core.Tests.csproj'
& dotnet build $testProject -c Release --artifacts-path (Join-Path $destination 'build') --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Console download test failed to build.' }
$executable = Join-Path $destination 'build/bin/NPDownloader.Core.Tests/release/NPDownloader.Core.Tests.exe'

$rsa = [Security.Cryptography.RSA]::Create(2048)
try {
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=127.0.0.1', $rsa,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $names.AddIpAddress([Net.IPAddress]::Loopback)
    $request.CertificateExtensions.Add($names.Build())
    $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(1))
    try {
        [IO.File]::WriteAllText((Join-Path $destination 'server.pem'), $certificate.ExportCertificatePem())
        [IO.File]::WriteAllText((Join-Path $destination 'server.key'), $rsa.ExportPkcs8PrivateKeyPem())
        & node (Join-Path $PSScriptRoot 'console-download-https.mjs') $release $destination $executable
        if ($LASTEXITCODE -ne 0) { throw 'Console download HTTPS checks failed.' }
    } finally {
        $certificate.Dispose()
        [IO.File]::Delete((Join-Path $destination 'server.key'))
    }
} finally { $rsa.Dispose() }
