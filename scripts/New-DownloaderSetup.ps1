#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$IsccPath
)

$ErrorActionPreference = 'Stop'
$compiler = Get-Item -LiteralPath $IsccPath
if ($compiler -isnot [IO.FileInfo] -or $compiler.Name -ine 'ISCC.exe') {
    throw 'IsccPath must point to the Inno Setup ISCC.exe compiler.'
}
$repo = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory for this installer.' }
$scratch = [IO.Directory]::CreateTempSubdirectory('npdownloader-setup-').FullName
try {
    $payload = Join-Path $scratch 'payload'
    & "$PSScriptRoot/Publish-Downloader.ps1" -PublisherCertificate $PublisherCertificate -OutputDirectory $payload | Out-Host
    $names = @('NPDownloader.exe', 'NPDownloader.exe.config', 'NPDownloader.Worker.exe',
        'NPDownloader.Worker.exe.config', 'NPDownloader.Core.dll')
    $entries = @(Get-ChildItem -LiteralPath $payload -Force)
    if ($entries.Count -ne $names.Count -or @($entries | Where-Object {
            $_.Name -cnotin $names -or $_ -isnot [IO.FileInfo] -or $_.Length -eq 0 -or
                ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
        }).Count -ne 0) {
        throw 'Publish-Downloader did not produce the exact five regular files.'
    }
    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload 'NPDownloader.exe')).Version.ToString(4)
    if (@($version.Split('.') | Where-Object { [int]$_ -lt 0 -or [int]$_ -gt 65535 }).Count) {
        throw 'The downloader assembly version cannot be used as a Windows installer version.'
    }
    $files = [ordered]@{}
    foreach ($name in $names) {
        $files[$name] = (Get-FileHash -LiteralPath (Join-Path $payload $name) -Algorithm SHA256).Hash
    }

    $buildOutput = Join-Path $scratch 'output'
    $null = [IO.Directory]::CreateDirectory($buildOutput)
    $setupName = "NPDownloader-$version-win-x64-setup.exe"
    & $compiler.FullName '/Qp' "/DPayloadRoot=$payload" "/DOutputRoot=$buildOutput" "/DSetupVersion=$version" (Join-Path $repo 'installer/NPDownloader.iss')
    $setup = Join-Path $buildOutput $setupName
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setup -PathType Leaf)) {
        throw "NPDownloader installer compilation failed: $LASTEXITCODE"
    }
    foreach ($name in $names) {
        if ((Get-FileHash -LiteralPath (Join-Path $payload $name) -Algorithm SHA256).Hash -ne $files[$name]) {
            throw "Installer input changed during compilation: $name"
        }
    }

    $hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash
    if (Test-Path -LiteralPath $output) { throw "Output directory now exists: $output" }
    $null = New-Item -Path $output -ItemType Directory -ErrorAction Stop
    Copy-Item -LiteralPath $setup -Destination $output -ErrorAction Stop
    $published = Join-Path $output $setupName
    "$hash  $setupName" | Set-Content -LiteralPath ($published + '.sha256') -Encoding ascii
    [ordered]@{
        version = $version
        sha256 = $hash
        publisherCertificateThumbprint = $PublisherCertificate.Thumbprint
        payloadSha256 = $files
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath ($published + '.json') -Encoding utf8
    Write-Output "INSTALLER_RESULT: $published"
}
finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    $tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
    if ([IO.Path]::GetDirectoryName($resolved).Equals($tempParent, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved).StartsWith('npdownloader-setup-', [StringComparison]::Ordinal)) {
        [IO.Directory]::Delete($resolved, $true)
    }
}
