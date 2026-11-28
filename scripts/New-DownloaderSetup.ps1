#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$IsccPath,
    [string]$SoftwareCatalogUri,
    [string]$ConsoleReleaseManifestUri,
    [string]$ToolsBundle,
    [string]$ConsoleManifest
)

$ErrorActionPreference = 'Stop'
$compiler = Get-Item -LiteralPath $IsccPath
if ($compiler -isnot [IO.FileInfo] -or $compiler.Name -ine 'ISCC.exe') {
    throw 'IsccPath must point to the Inno Setup ISCC.exe compiler.'
}
$repo = Split-Path $PSScriptRoot -Parent
$combo = !!$ToolsBundle -or !!$ConsoleManifest
if ($combo -and (!$ToolsBundle -or !$ConsoleManifest)) {
    throw 'Supply both ToolsBundle and ConsoleManifest to build the offline combination.'
}
. "$PSScriptRoot/Read-ToolsBundle.ps1"

$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory for this installer.' }
$scratch = [IO.Directory]::CreateTempSubdirectory('npdownloader-setup-').FullName
try {
    $payload = Join-Path $scratch 'payload'
    & "$PSScriptRoot/Publish-Downloader.ps1" -PublisherCertificate $PublisherCertificate -OutputDirectory $payload `
        -SoftwareCatalogUri $SoftwareCatalogUri -ConsoleReleaseManifestUri $ConsoleReleaseManifestUri | Out-Host
    $names = @('NPDownloader.exe', 'NPDownloader.exe.config', 'NPDownloader.Worker.exe',
        'NPDownloader.Worker.exe.config', 'NPDownloader.Core.dll')
    $entries = @(Get-ChildItem -LiteralPath $payload -Force)
    if ($entries.Count -ne $names.Count -or @($entries | Where-Object {
            $_.Name -cnotin $names -or $_ -isnot [IO.FileInfo] -or $_.Length -eq 0 -or
                ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
        }).Count -ne 0) {
        throw 'Publish-Downloader did not produce the exact five regular files.'
    }
    if ($combo) {
        $bundleRoot = Join-Path $payload 'bundled'
        $null = [IO.Directory]::CreateDirectory($bundleRoot)
        $stagedTools = Join-Path $bundleRoot 'NPEduTools.npupdate.zip'
        Copy-Item -LiteralPath $ToolsBundle -Destination $stagedTools
        $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublisherCertificate)
        try { $tools = Get-BundleRelease $stagedTools $key }
        finally { $key.Dispose() }
        [ordered]@{ schemaVersion=1; version=$tools.version; sizeBytes=$tools.sizeBytes; sha256=$tools.sha256 } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $bundleRoot 'tools-release.json') -Encoding utf8NoBOM
        $manifestItem = Get-Item -LiteralPath $ConsoleManifest
        if ($manifestItem -isnot [IO.FileInfo] -or $manifestItem.Name -cne 'console-release.json' -or
            $manifestItem.Length -lt 1 -or $manifestItem.Length -gt 16384) { throw 'Expected a bounded console-release.json.' }
        $console = Get-Content -LiteralPath $manifestItem.FullName -Raw | ConvertFrom-Json -AsHashtable
        if ($console.schemaVersion -isnot [long] -or $console.schemaVersion -ne 1 -or
            $console.platform -cne 'win-x64' -or $console.version -isnot [string] -or
            $console.version -cnotmatch '\A[0-9][A-Za-z0-9.+-]{0,63}\z' -or
            $console.fileName -cne "NPEduConsole-$($console.version)-win-x64.zip" -or
            $console.sizeBytes -isnot [long] -or $console.sizeBytes -lt 1 -or $console.sizeBytes -gt 256MB -or
            $console.sha256 -isnot [string] -or $console.sha256 -cnotmatch '\A[0-9A-Fa-f]{64}\z') {
            throw 'Invalid Windows x64 Console release manifest.'
        }
        $stagedConsole = Join-Path $bundleRoot 'NPEduConsole.zip'
        Copy-Item -LiteralPath (Join-Path $manifestItem.DirectoryName $console.fileName) -Destination $stagedConsole
        if ((Get-Item -LiteralPath $stagedConsole).Length -ne $console.sizeBytes -or
            (Get-FileHash -LiteralPath $stagedConsole -Algorithm SHA256).Hash -ine $console.sha256) {
            throw 'Console ZIP does not match its trusted release manifest.'
        }
        [ordered]@{schemaVersion=1; platform='win-x64'; version=$console.version; fileName=$console.fileName;
            sizeBytes=$console.sizeBytes; sha256=$console.sha256.ToLowerInvariant()} |
            ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $bundleRoot 'console-release.json') -Encoding utf8NoBOM
        $names += @('bundled/NPEduTools.npupdate.zip', 'bundled/tools-release.json',
            'bundled/NPEduConsole.zip', 'bundled/console-release.json')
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
    $variant = if ($combo) { '-offline' } else { '' }
    $setupName = "NPDownloader-$version-win-x64$variant-setup.exe"
    $defines = @("/DPayloadRoot=$payload", "/DOutputRoot=$buildOutput", "/DSetupVersion=$version")
    if ($combo) { $defines += '/DOfflineCombo=1' }
    & $compiler.FullName '/Qp' @defines (Join-Path $repo 'installer/NPDownloader.iss')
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
        offlineCombo = $combo
        bundledToolsVersion = if ($combo) { $tools.version }
        bundledConsoleVersion = if ($combo) { $console.version }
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
