#requires -Version 7.2
[CmdletBinding()]
param([string]$KvRoot = (Join-Path $PSScriptRoot '../../NPClassworksKV'))

$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../scripts/New-PilotCatalog.ps1'
$kvModule = (Get-Item -LiteralPath (Join-Path $KvRoot 'domain/npep/softwareUpdate.js')).FullName
$sandbox = [IO.Path]::Join([IO.Path]::GetTempPath(), 'np-pilot-catalog-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($sandbox)
$rsa = [Security.Cryptography.RSA]::Create(3072)
$hashName = [Security.Cryptography.HashAlgorithmName]::SHA256
$padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
$request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=NP pilot catalog fixture', $rsa, $hashName, $padding)
$cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddHours(1))
$public = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cert.RawData)
$base = 'https://school.example.invalid/releases'
$destination = Join-Path $sandbox 'catalog.json'
$failedPath = Join-Path $sandbox 'failed.json'

function New-TestBundle([string]$Name, [string]$Version, [string]$Product = 'NPEduTools',
        [string]$Rid = 'win-x64', [string]$SetupName = 'setup.exe', [Security.Cryptography.RSA]$Signer = $rsa,
        [switch]$BadSignature, [switch]$BadSetup) {
    # Tiny inert data exercises the same wire format. No installer is executed.
    $setup = [Text.Encoding]::UTF8.GetBytes("non-executable fixture $Version")
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($setup)).ToLowerInvariant()
    $metadata = [Text.Encoding]::UTF8.GetBytes((@('NPDownloader-release-v1', $Product, $Rid, $Version, $hash, ('a' * 64), '') -join [char]10))
    $signature = $Signer.SignData($metadata, $hashName, $padding)
    if ($BadSignature) { $signature[0] = $signature[0] -bxor 1 }
    if ($BadSetup) { $setup[0] = $setup[0] -bxor 1 }
    $path = Join-Path $sandbox $Name
    $file = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
    try {
        $zip = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($pair in @(@('release.manifest',$metadata), @('release.sig',$signature), @($SetupName,$setup))) {
                $entry = $zip.CreateEntry($pair[0]).Open()
                try { $entry.Write($pair[1],0,$pair[1].Length) } finally { $entry.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $file.Dispose() }
    return $path
}

function Assert-Rejected([scriptblock]$Action, [string]$Case) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    if (!$rejected) { throw "Unexpected acceptance: $Case" }
    if ([IO.File]::Exists($failedPath) -or [IO.Directory]::GetFiles($sandbox, '.pilot-catalog-*.tmp').Length) {
        throw "Failed request left a partial catalog: $Case"
    }
}

try {
    $baseline = New-TestBundle '基线 #1.zip' '1.1.10.5'
    $target = New-TestBundle 'target package.zip' '1.1.11.0'
    $options = @{PublisherCertificate=$public; BaseUri=$base; OutputFile=$failedPath}
    $result = & $scriptPath -BaselineBundle $baseline -TargetBundle $target -PublisherCertificate $public -BaseUri $base -OutputFile $destination
    if ($result -cne $destination) { throw 'Unexpected catalog output path.' }
    $releases = (Get-Content -Raw -Encoding utf8 -LiteralPath $destination | ConvertFrom-Json).releases
    if ($releases.Count -ne 2) { throw 'Expected two releases.' }
    $files = @($baseline,$target)
    for ($i = 0; $i -lt $files.Count; $i++) {
        $info = Get-Item -LiteralPath $files[$i]
        $row = $releases[$i]
        if ($row.sha256 -cne (Get-FileHash -LiteralPath $info.FullName).Hash.ToLowerInvariant() -or
            $row.sizeBytes -ne $info.Length -or $row.url -cne ($base + '/' + [uri]::EscapeDataString($info.Name))) {
            throw 'Catalog digest, size or filename is incorrect.'
        }
    }
    $kvCheck = @'
import {pathToFileURL} from 'node:url';
import assert from 'node:assert/strict';
const {readUpdateCatalog} = await import(pathToFileURL(process.argv[1]).href);
const result = await readUpdateCatalog(process.argv[2]);
assert.equal(result.status, 'AVAILABLE');
assert.deepEqual(result.releases.map(row => row.version), ['1.1.11.0','1.1.10.5']);
'@
    & node --input-type=module -e $kvCheck $kvModule $destination
    if ($LASTEXITCODE -ne 0) { throw 'KV rejected the pilot release catalog.' }

    Assert-Rejected { & $scriptPath -BaselineBundle $target -TargetBundle $baseline @options } 'downgrade'
    Assert-Rejected { & $scriptPath -BaselineBundle $baseline -TargetBundle $baseline @options } 'same version'
    Assert-Rejected { & $scriptPath -BaselineBundle $baseline -TargetBundle (Join-Path $sandbox 'missing.zip') @options } 'missing bundle'
    $foreign = [Security.Cryptography.RSA]::Create(3072)
    try { $foreignBundle = New-TestBundle 'foreign.zip' '2.0.0.0' -Signer $foreign } finally { $foreign.Dispose() }
    Assert-Rejected { & $scriptPath -BaselineBundle $baseline -TargetBundle $foreignBundle @options } 'different publisher'
    $badPackages = @(
        (New-TestBundle 'sig.zip' '2.0.0.0' -BadSignature)
        (New-TestBundle 'setup.zip' '2.0.0.0' -BadSetup)
        (New-TestBundle 'product.zip' '2.0.0.0' -Product NPDownloader)
        (New-TestBundle 'lookalike.zip' '2.0.0.0' -Product ('NPEdu' + [char]0xAD + 'Tools'))
        (New-TestBundle 'rid.zip' '2.0.0.0' -Rid win-x86)
        (New-TestBundle 'version.zip' '02.0.0.0')
        (New-TestBundle 'overflow.zip' '2.0.0.65536')
        (New-TestBundle 'traversal.zip' '2.0.0.0' -SetupName '../setup.exe')
        (New-TestBundle 'duplicate.zip' '2.0.0.0' -SetupName 'release.sig')
    )
    foreach ($path in $badPackages) { Assert-Rejected { & $scriptPath -BaselineBundle $baseline -TargetBundle $path @options } $path }
    foreach ($invalid in @('http://school.invalid/packages','https://school.invalid/a/../b','https://school.invalid/%2e%2e/b',
        'https://user:pass@school.invalid/files','https://school.invalid/files?ticket=1','https://school.invalid/files#other')) {
        Assert-Rejected { & $scriptPath $baseline $target $public $invalid $failedPath } 'invalid catalog base'
    }
    $before = (Get-FileHash -LiteralPath $destination).Hash
    Assert-Rejected { & $scriptPath $baseline $target $public $base $destination } 'overwrite'
    if ((Get-FileHash -LiteralPath $destination).Hash -ne $before) { throw 'Existing catalog changed.' }
    Write-Output 'PASS: signed two-version catalog accepted by local KV; signatures, package contents, version ordering, paths and atomic output checked.'
} finally {
    $public.Dispose(); $cert.Dispose(); $rsa.Dispose()
    $absolute = [IO.Path]::GetFullPath($sandbox)
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ([IO.Path]::GetDirectoryName($absolute) -eq $tempRoot -and
        [IO.Path]::GetFileName($absolute) -match '\Anp-pilot-catalog-[a-f0-9]{32}\z') {
        # Only flat, non-executed fixture files are created here.
        foreach ($item in [IO.Directory]::GetFiles($absolute)) { [IO.File]::Delete($item) }
        [IO.Directory]::Delete($absolute)
    }
}
