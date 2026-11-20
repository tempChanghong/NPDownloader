#requires -Version 7.2
param([Parameter(Mandatory)][string]$IsccPath,
    [string]$OutputDirectory,
    [string]$BaseUri = 'https://updates.example.invalid/np-pilot/')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if ($OutputDirectory) {
    $outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    if (Test-Path -LiteralPath $outputPath) { throw 'Choose a new output directory for this fixture run.' }
}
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
    $marker = 'NPDownloader-inert-test-' + [guid]::NewGuid().ToString('N')
    $pascalRoot = $sandbox.Replace("'", "''")
    [IO.File]::WriteAllText((Join-Path $sandbox 'fixture.marker'),$marker,$encoding)
    [IO.File]::WriteAllText((Join-Path $sandbox 'publisher.xml'),$rsa.ToXmlString($false),$encoding)
    foreach ($version in @('1.1.10.0','1.1.10.1','1.1.10.2')) {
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
[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var Destination: String; MarkerContent: AnsiString;
begin
  Result := 'NPDownloader isolated test fixture. Use the test script to run a new rehearsal.';
  if not WizardSilent then Exit;
  Destination := RemoveBackslashUnlessRoot(ExpandFileName(WizardDirValue));
  if (CompareText(Destination, '$pascalRoot\success-install') <> 0) and
     (CompareText(Destination, '$pascalRoot\rollback-install') <> 0) and
     (CompareText(Destination, '$pascalRoot\interrupted-install') <> 0) then Exit;
  if not LoadStringFromFile('$pascalRoot\fixture.marker', MarkerContent) then Exit;
  if String(MarkerContent) <> '$marker' then Exit;
  if ExpandConstant('{param:NPTESTDECLINE|0}') = '1' then begin
    Result := 'Fixture deliberately declined baseline migration.'; Exit;
  end;
  Result := '';
end;
"@
        [IO.File]::WriteAllText($iss,$source,$encoding)
        & $IsccPath /Qp $iss | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Compiling the isolated installer failed.' }
        $setup = Join-Path $build 'fixture.exe'
        if ($version -eq '1.1.10.0') { continue } # Installed historical input, excluded from the pilot release directory.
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
    $evidence = Join-Path $sandbox 'evidence'
    $null = [IO.Directory]::CreateDirectory($evidence)
    $exported = foreach ($version in @('1.1.10.1','1.1.10.2')) {
        $src = Join-Path $sandbox "bundles/NPEduTools-$version-win-x64.npupdate.zip"
        $dst = Join-Path $evidence "NPEduTools-fixture-$version-win-x64.npupdate.zip"
        [IO.File]::Copy($src, $dst)
        $dst
    }
    $cerPath = Join-Path $evidence 'publisher.cer'
    [IO.File]::WriteAllBytes($cerPath, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $public = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cerPath)
    try {
        if ($public.HasPrivateKey) { throw 'Expected a public certificate.' }
        $null = & "$repo/scripts/New-PilotCatalog.ps1" -BaselineBundle $exported[0] -TargetBundle $exported[1] -PublisherCertificate $public -BaseUri $BaseUri -OutputFile (Join-Path $evidence 'updates.json')
    } finally { $public.Dispose() }
    $report = Get-Content -LiteralPath (Join-Path $sandbox 'check-results.json') -Raw | ConvertFrom-Json -AsHashtable
    $report.completedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    $report.catalog = (Get-Content -LiteralPath (Join-Path $evidence 'updates.json') -Raw | ConvertFrom-Json -AsHashtable).releases
    [IO.File]::WriteAllText((Join-Path $evidence 'results.json'), ($report | ConvertTo-Json -Depth 10), $encoding)
    $note = @'
# NPDownloader 隔离迁移演练

本目录只供开发验签和复核。两个 ZIP 内的教室程序均为惰性夹具，正式教室不可安装，公开的 publisher.cer 也不可配置为正式发布信任根。此次演练没有连接学校服务。目录中的 URL 未部署。

本次使用真实 Inno Setup 将夹具安装到当前用户的随机临时目录。安装器关闭了卸载注册，不创建产品任务、快捷方式或正式产品注册信息。只有本轮明确列出的三个测试目录及对应的临时标记能通过安装检查。完成后脚本清理临时标记。重演请使用仓库中的 tests/Test-SignedInnoUpdate.ps1，另选新的输出目录。

初始模拟教室运行版本标记为 1.1.10.0。先以安装器引导到基础候选 1.1.10.1，再由 NPDownloader 事务推进到目标 1.1.10.2。初始惰性安装器不随目录导出。

| 验证情形 | 实测结果 |
| --- | --- |
| 基础迁移被安装器拒绝 | 旧版仍为 1.1.10.0，可读取旧版文件与班级资料；之后正常安装基础候选。 |
| 升级完成 | 已安装标记及完整签名清单与 1.1.10.2 一致。 |
| 目标安装后出现文件损坏 | 事务核验发现不一致，使用先前核准的基础包恢复到 1.1.10.1。 |
| 目标安装已写入、完成回执丢失 | 重新打开同一事务并恢复到 1.1.10.1。此处以受控异常模拟中断。 |

三条用例逐阶段核对模拟配对、班级设置、录课样本与用户文件；未生成模拟维护同意。重复同一操作及恢复请求均未再次执行安装器。结果和文件 SHA-256 记录在 results.json。该演练未运行真实课堂 Host，不能据此判断教室硬件、线上配对或生产升级已获验收。

可在 NPDownloader 仓库的 PowerShell 7 中离线复核。将下面第一行替换为本目录的实际位置。脚本用公开证书验证两个签名包，并将其 SHA-256、大小和版本与留存目录逐项比对。

~~~~powershell
$folder = 'D:\本次演练输出目录'
$published = Get-Content -LiteralPath (Join-Path $folder 'updates.json') -Raw | ConvertFrom-Json
$uri = [uri]::new([uri]$published.releases[0].url, '.').AbsoluteUri
$public = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $folder 'publisher.cer'))
$checked = Join-Path ([IO.Path]::GetTempPath()) ('fixture-check-' + [guid]::NewGuid().ToString('N') + '.json')
try {
    $null = & ./scripts/New-PilotCatalog.ps1 -BaselineBundle (Join-Path $folder 'NPEduTools-fixture-1.1.10.1-win-x64.npupdate.zip') -TargetBundle (Join-Path $folder 'NPEduTools-fixture-1.1.10.2-win-x64.npupdate.zip') -PublisherCertificate $public -BaseUri $uri -OutputFile $checked
    $observed = Get-Content -LiteralPath $checked -Raw | ConvertFrom-Json
    if ((ConvertTo-Json $published -Depth 4 -Compress) -cne (ConvertTo-Json $observed -Depth 4 -Compress)) { throw 'Catalog mismatch' }
    'PASS'
} finally {
    $public.Dispose()
    if ([IO.File]::Exists($checked)) { [IO.File]::Delete($checked) }
}
~~~~
'@
    [IO.File]::WriteAllText((Join-Path $evidence '验收说明.md'), $note, $encoding)
    if ($OutputDirectory) {
        $null = New-Item -ItemType Directory -Path $outputPath -ErrorAction Stop
        foreach ($file in [IO.Directory]::EnumerateFiles($evidence)) {
            [IO.File]::Copy($file, (Join-Path $outputPath ([IO.Path]::GetFileName($file))))
        }
        Write-Host "Fixture evidence: $outputPath"
    }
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
