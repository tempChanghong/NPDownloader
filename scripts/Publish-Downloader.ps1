#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$PublisherCertificate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$SoftwareCatalogUri,
    [string]$ConsoleReleaseManifestUri,
    [string]$BanjianInstallerManifestUri,
    [ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+\z')][string]$Version,
    [System.Security.Cryptography.X509Certificates.X509Certificate2[]]$SelfUpgradeSignerCertificates
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory for this build.' }
$catalog = $null
if ($SoftwareCatalogUri -and (![uri]::TryCreate($SoftwareCatalogUri, [UriKind]::Absolute, [ref]$catalog) -or
    $catalog.Scheme -ne 'https' -or $catalog.UserInfo -or $catalog.Query -or $catalog.Fragment)) {
    throw 'SoftwareCatalogUri must be a fixed HTTPS URL without credentials, query or fragment.'
}
$consoleManifest = $null
if ($ConsoleReleaseManifestUri -and (![uri]::TryCreate($ConsoleReleaseManifestUri, [UriKind]::Absolute, [ref]$consoleManifest) -or
    $consoleManifest.Scheme -ne 'https' -or $consoleManifest.UserInfo -or $consoleManifest.Query -or $consoleManifest.Fragment -or
    $ConsoleReleaseManifestUri.Length -gt 2048 -or [IO.Path]::GetFileName($consoleManifest.AbsolutePath) -cne 'console-release.json')) {
    throw 'ConsoleReleaseManifestUri must point to a fixed HTTPS console-release.json without credentials, query or fragment.'
}
$banjianManifest = $null
if ($BanjianInstallerManifestUri -and (![uri]::TryCreate($BanjianInstallerManifestUri, [UriKind]::Absolute, [ref]$banjianManifest) -or
    $banjianManifest.Scheme -ne 'https' -or $banjianManifest.UserInfo -or $banjianManifest.Query -or $banjianManifest.Fragment -or
    $BanjianInstallerManifestUri.Length -gt 2048 -or [IO.Path]::GetFileName($banjianManifest.AbsolutePath) -cne 'banjian-installer.json')) {
    throw 'BanjianInstallerManifestUri must point to a fixed HTTPS banjian-installer.json without credentials, query or fragment.'
}
$publicKey = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublisherCertificate)
if (!$publicKey -or $publicKey.KeySize -lt 3072 -or $publicKey.KeySize -gt 8192 -or
    [Convert]::ToBase64String($publicKey.ExportParameters($false).Exponent) -cne 'AQAB') { throw 'Expected a 3072–8192 bit release RSA certificate with exponent 65537.' }
$build = Join-Path $repo ('.artifacts/publish-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($build)
try {
    $keyPath = Join-Path $build 'publisher.xml'
    [IO.File]::WriteAllText($keyPath,$publicKey.ToXmlString($false),[Text.UTF8Encoding]::new($false))
    [string[]]$versionArguments = @(if ($Version) { "-p:Version=$Version" })
    if ($SelfUpgradeSignerCertificates) {
        $signers = Join-Path $build 'self-upgrade-signers.txt'
        $SelfUpgradeSignerCertificates | ForEach-Object { $_.GetCertHashString('SHA256') } |
            Sort-Object -Unique | Set-Content -LiteralPath $signers -Encoding ascii
        $versionArguments += "-p:SelfUpgradeSignersFile=$signers"
    }
    # A different file path alone does not invalidate all incremental resource outputs.
    # Rebuild the worker so the published binary always embeds this publisher.
    & dotnet build (Join-Path $repo 'src/NPDownloader.Worker/NPDownloader.Worker.csproj') -c Release -t:Rebuild --artifacts-path (Join-Path $build 'intermediate') "-p:ReleasePublicKeyFile=$keyPath" @versionArguments -o (Join-Path $build 'worker')
    if ($LASTEXITCODE -ne 0) { throw 'Worker build failed.' }
    & dotnet build (Join-Path $repo 'src/NPDownloader.App/NPDownloader.App.csproj') -c Release -t:Rebuild --artifacts-path (Join-Path $build 'intermediate') "-p:ReleasePublicKeyFile=$keyPath" @versionArguments -o (Join-Path $build 'ui')
    if ($LASTEXITCODE -ne 0) { throw 'Downloader UI build failed.' }
    $null = [IO.Directory]::CreateDirectory($output)
    foreach ($name in @('NPDownloader.Worker.exe','NPDownloader.Worker.exe.config','NPDownloader.Core.dll')) {
        Copy-Item -LiteralPath (Join-Path $build "worker/$name") -Destination $output -ErrorAction Stop
    }
    foreach ($name in @('NPDownloader.exe','NPDownloader.exe.config')) {
        Copy-Item -LiteralPath (Join-Path $build "ui/$name") -Destination $output -ErrorAction Stop
    }
    $overrides = @{}
    if ($PSBoundParameters.ContainsKey('SoftwareCatalogUri')) { $overrides.LocalSoftwareCatalogUri = $catalog }
    if ($PSBoundParameters.ContainsKey('ConsoleReleaseManifestUri')) { $overrides.ConsoleReleaseManifestUri = $consoleManifest }
    if ($PSBoundParameters.ContainsKey('BanjianInstallerManifestUri')) { $overrides.BanjianInstallerManifestUri = $banjianManifest }
    if ($overrides.Count) {
        $configPath = Join-Path $output 'NPDownloader.exe.config'
        $config = [xml](Get-Content -LiteralPath $configPath -Raw)
        foreach ($entry in $overrides.GetEnumerator()) {
            $setting = $config.SelectSingleNode("/configuration/appSettings/add[@key='$($entry.Key)']")
            if (!$setting) { throw "Application configuration missing $($entry.Key)." }
            $value = if ($entry.Value) { $entry.Value.AbsoluteUri }
                elseif ($entry.Key -eq 'BanjianInstallerManifestUri') { '' }
                else { 'disabled' }
            $setting.SetAttribute('value', $value)
        }
        $config.Save($configPath)
    }
    Write-Output $output
} finally { $publicKey.Dispose() }
