#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$CodeSigningCertificate,
    [Parameter(Mandatory)][string]$IsccPath,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [uri]$TimestampServer,
    [System.Security.Cryptography.X509Certificates.X509Certificate2[]]$NextSelfUpgradeSignerCertificates
)

$ErrorActionPreference = 'Stop'
$parts = @($Version.Major, $Version.Minor, $Version.Build, $Version.Revision)
if (@($parts | Where-Object { $_ -lt 0 -or $_ -gt 65535 }).Count) {
    throw 'Specify a valid four-part Windows release version.'
}
$release = $Version.ToString(4)
if (!$CodeSigningCertificate.HasPrivateKey) { throw 'The Windows code-signing certificate must have its private key.' }
if ($TimestampServer -and (!$TimestampServer.IsAbsoluteUri -or $TimestampServer.Scheme -notin @('https','http'))) {
    throw 'Specify an Authenticode timestamp server URL.'
}
$compiler = Get-Item -LiteralPath $IsccPath
if ($compiler -isnot [IO.FileInfo] -or $compiler.Name -ine 'ISCC.exe') {
    throw 'IsccPath must point to the Inno Setup ISCC.exe compiler.'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new upgrade output directory.' }
$repo = Split-Path $PSScriptRoot -Parent
$scratch = [IO.Directory]::CreateTempSubdirectory('npdownloader-upgrade-').FullName
try {
    $payload = Join-Path $scratch 'payload'
    $signers = @($CodeSigningCertificate) + @($NextSelfUpgradeSignerCertificates | Where-Object { $_ })
    & "$PSScriptRoot/Publish-Downloader.ps1" -PublisherCertificate $PublisherCertificate -OutputDirectory $payload -Version $release -SelfUpgradeSignerCertificates $signers |
        Out-Host
    $files = [ordered]@{}
    foreach ($entry in @('NPDownloader.exe','NPDownloader.Worker.exe','NPDownloader.Core.dll')) {
        $component = Get-Item -LiteralPath (Join-Path $payload $entry)
        $binaryVersion = [Reflection.AssemblyName]::GetAssemblyName($component.FullName).Version.ToString(4)
        if ($binaryVersion -cne $release) { throw "Unexpected component version for $entry." }
        $files[$entry] = (Get-FileHash -LiteralPath $component.FullName -Algorithm SHA256).Hash
    }
    $defines = @('/DDownloaderUpgrade=1', "/DPayloadRoot=$payload", "/DOutputRoot=$scratch", "/DSetupVersion=$release",
        "/DUpgradeUiHash=$($files['NPDownloader.exe'])", "/DUpgradeWorkerHash=$($files['NPDownloader.Worker.exe'])",
        "/DUpgradeCoreHash=$($files['NPDownloader.Core.dll'])")
    & $compiler.FullName '/Qp' @defines (Join-Path $repo 'installer/NPDownloader.iss')
    $fileName = "NPDownloader-$release-win-x64-upgrade.exe"
    $setup = Join-Path $scratch $fileName
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $setup -PathType Leaf)) { throw 'Upgrade installer compilation failed.' }
    foreach ($entry in $files.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $payload $entry) -Algorithm SHA256).Hash -cne $files[$entry]) {
            throw "Installer input changed during compilation: $entry."
        }
    }
    $signing = @{ FilePath=$setup; Certificate=$CodeSigningCertificate; HashAlgorithm='SHA256' }
    if ($TimestampServer) { $signing.TimestampServer = $TimestampServer.AbsoluteUri }
    Set-AuthenticodeSignature @signing | Out-Null
    $signature = Get-AuthenticodeSignature -LiteralPath $setup
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -cne $CodeSigningCertificate.Thumbprint -or
        ($TimestampServer -and !$signature.TimeStamperCertificate)) {
        throw "Upgrade Authenticode verification failed: $($signature.Status). No file was published."
    }
    $hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash
    $null = New-Item -Path $output -ItemType Directory -ErrorAction Stop
    $published = Join-Path $output $fileName
    Copy-Item -LiteralPath $setup -Destination $published -ErrorAction Stop
    "$hash  $fileName" | Set-Content -LiteralPath "$published.sha256" -Encoding ascii
    [ordered]@{ version=$release; sha256=$hash; authenticodeThumbprint=$signature.SignerCertificate.Thumbprint;
        packagePublisherThumbprint=$PublisherCertificate.Thumbprint; payloadSha256=$files } |
        ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$published.json" -Encoding utf8NoBOM
    Write-Output "UPGRADE_RESULT: $published"
}
finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    $tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
    if ([IO.Path]::GetDirectoryName($resolved).Equals($tempParent, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved).StartsWith('npdownloader-upgrade-', [StringComparison]::Ordinal)) {
        [IO.Directory]::Delete($resolved, $true)
    }
}
