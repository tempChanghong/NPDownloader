#requires -Version 7.2
param([Parameter(Mandatory)][string]$IsccPath)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
& dotnet build "$PSScriptRoot/NPDownloader.Worker.Checks/NPDownloader.Worker.Checks.csproj" -c Release --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
$sandbox = [IO.Directory]::CreateTempSubdirectory('np-downloader-check-').FullName
$encoding = [Text.UTF8Encoding]::new($false)
$result = 1
$rsa = [Security.Cryptography.RSA]::Create(3072)
$request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=NPDownloader isolated fixture',$rsa,
    [Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
$cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddHours(1))
try {
    [IO.File]::WriteAllText((Join-Path $sandbox 'fixture.marker'),'Isolated, non-executable classroom payload',$encoding)
    [IO.File]::WriteAllText((Join-Path $sandbox 'publisher.xml'),$rsa.ToXmlString($false),$encoding)
    foreach ($version in @('1.0.0.0','1.0.1.0')) {
        $build = Join-Path $sandbox $version
        $payload = Join-Path $build 'payload'
        $null=[IO.Directory]::CreateDirectory((Join-Path $payload 'app/Host'))
        $hostAssembly = Join-Path $payload 'app/Host/NPEduTools.Host.dll'
        $fixtureSource = Join-Path $build 'Fixture.cs'
        $sourceText = '[assembly:System.Reflection.AssemblyVersion("{0}")] public sealed class Fixture {{}}' -f $version
        [IO.File]::WriteAllText($fixtureSource,$sourceText,$encoding)
        & (Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe') /nologo /target:library "/out:$hostAssembly" $fixtureSource
        if ($LASTEXITCODE -ne 0) { throw 'Compiling version-only fixture assembly failed.' }
        $files = foreach ($name in @('version.txt','app/NPEduTools.App.exe','app/Host/NPEduTools.Host.exe','app/Host/NPEduTools.Host.dll')) {
            $file = Join-Path $payload $name
            if ($file -ne $hostAssembly) {
                [IO.File]::WriteAllText($file,$(if ($name -eq 'version.txt') { $version } else { "Non-executable classroom fixture $name $version" }),$encoding)
            }
            @{path=$name;length=(Get-Item -LiteralPath $file).Length;sha256=(Get-FileHash -LiteralPath $file).Hash}
        }
        $manifest = Join-Path $payload 'package-manifest.json'
        $info = @{packageId="NPEduTools-v$version";version="v$version";rid='win-x64';selfContained=$true;files=@($files)}
        [IO.File]::WriteAllText($manifest,($info | ConvertTo-Json -Depth 5),$encoding)
        $iss = Join-Path $build 'fixture.iss'
        $source = @"
[Setup]
AppName=NPDownloader isolated test payload
AppVersion=$version
DefaultDirName=$sandbox\unused-default
PrivilegesRequired=lowest
CreateAppDir=yes
Uninstallable=no
CreateUninstallRegKey=no
UsePreviousAppDir=no
CloseApplications=no
DisableProgramGroupPage=yes
OutputDir=$build
OutputBaseFilename=fixture
[Files]
Source: "$payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
"@
        [IO.File]::WriteAllText($iss,$source,$encoding)
        & $IsccPath /Qp $iss | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Compiling the isolated installer failed.' }
        $setup = Join-Path $build 'fixture.exe'
        $meta = @{version="v$version";installerVersion=$version;sha256=(Get-FileHash -LiteralPath $setup).Hash;packageManifestSha256=(Get-FileHash -LiteralPath $manifest).Hash}
        [IO.File]::WriteAllText(($setup+'.json'),($meta | ConvertTo-Json),$encoding)
        $null = & "$repo/scripts/New-ReleaseBundle.ps1" -Installer $setup -PackageManifest $manifest -SigningCertificate $cert -OutputDirectory (Join-Path $sandbox 'bundles')
        $meta.installerVersion = '1.0.9.0'
        [IO.File]::WriteAllText(($setup+'.json'),($meta | ConvertTo-Json),$encoding)
        try {
            $null = & "$repo/scripts/New-ReleaseBundle.ps1" -Installer $setup -PackageManifest $manifest -SigningCertificate $cert -OutputDirectory (Join-Path $sandbox 'bundles')
            throw 'Signed a mislabelled Host.'
        } catch { if ($_.Exception.Message -notlike 'The packaged Host assembly version*') { throw } }
    }
    Write-Host 'PASS release signing rejects a catalogue version that differs from the packaged Host assembly.'
    & "$PSScriptRoot/NPDownloader.Worker.Checks/bin/Release/net48/NPDownloader.Worker.Checks.exe" $sandbox
    if ($LASTEXITCODE -ne 0) { throw 'Signed update check failed.' }
    $result = 0
} finally {
    $cert.Dispose(); $rsa.Dispose()
    # This directory was allocated by this invocation for simulated, per-user installs only.
    $absolute = [IO.Path]::GetFullPath($sandbox)
    if ($result -eq 0 -and [IO.Path]::GetDirectoryName($absolute) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($absolute).StartsWith('np-downloader-check-') -and
        [IO.File]::Exists((Join-Path $absolute 'fixture.marker'))) {
        Remove-Item -LiteralPath $absolute -Recurse -Force
    } else { Write-Host "Test artifacts: $absolute" }
}
