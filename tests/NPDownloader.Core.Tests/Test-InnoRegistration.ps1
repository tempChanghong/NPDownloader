param([Parameter(Mandatory)][string]$Compiler)
$ErrorActionPreference = 'Stop'
$id = 'NPDownloader-Core-Test-' + [Guid]::NewGuid().ToString('N')
$work = Join-Path ([IO.Path]::GetTempPath()) $id
$installed = Join-Path $work 'app'
$reg = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($id)_is1"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    # Same relevant [Setup] values as NPEduTools.iss. This fixture writes only its unique HKCU AppId.
    $script = @"
[Setup]
AppId=$id
AppName=NPEduTools
AppVersion=v1.1.10
AppPublisher=Novark Power
DefaultDirName=$installed
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible and not arm64
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=$work
OutputBaseFilename=fixture
[Files]
Source: "fixture.txt"; DestDir: "{app}"
"@
    [IO.File]::WriteAllText((Join-Path $work 'fixture.iss'), $script)
    [IO.File]::WriteAllText((Join-Path $work 'fixture.txt'), 'Inert registry fixture')
    & $Compiler /Q (Join-Path $work 'fixture.iss') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Fixture compilation failed' }
    $test = Start-Process -FilePath (Join-Path $work 'fixture.exe') -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -PassThru -WindowStyle Hidden
    if (-not $test.WaitForExit(45000) -or $test.ExitCode -ne 0) { throw 'Fixture installation did not finish' }
    $row = Get-ItemProperty -LiteralPath $reg
    if ($row.Publisher -ne 'Novark Power' -or $row.InstallLocation.TrimEnd('\') -ne $installed -or
        $row.'Inno Setup: App Path'.TrimEnd('\') -ne $installed) { throw 'Inno registration did not match the Core detector' }
    Write-Output ('PASS: Inno probe DisplayName="{0}", Publisher="{1}", exact AppId/path; private HKCU registry and inert files.' -f $row.DisplayName,$row.Publisher)
} finally {
    $uninstall = Join-Path $installed 'unins000.exe'
    if ((Test-Path -LiteralPath $reg) -and (Test-Path -LiteralPath $uninstall)) {
        $remove = Start-Process -FilePath $uninstall -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -PassThru -WindowStyle Hidden
        if (-not $remove.WaitForExit(45000)) { throw 'Private uninstaller still running' }
        for ($i=0; $i -lt 100 -and (Test-Path -LiteralPath $reg); $i++) { Start-Sleep -Milliseconds 100 }
        if (Test-Path -LiteralPath $reg) { throw 'Private Inno registration remained' }
    }
    $full = [IO.Path]::GetFullPath($work)
    if ([IO.Path]::GetDirectoryName($full) -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and
        [IO.Path]::GetFileName($full) -eq $id -and -not (Test-Path -LiteralPath $reg)) {
        Remove-Item -Recurse -Force -LiteralPath $full
    }
}
