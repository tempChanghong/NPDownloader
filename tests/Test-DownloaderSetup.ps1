#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$IsccPath,
    [switch]$RunInIsolatedWindows
)

$ErrorActionPreference = 'Stop'
if ($RunInIsolatedWindows) {
    $computer = Get-CimInstance Win32_ComputerSystem
    $environment = "$($computer.Manufacturer) $($computer.Model)"
    if ($environment -notmatch '(?i)VMware|Virtual Machine|VirtualBox|Parallels|QEMU|KVM|HVM domU|Xen') {
        throw 'Installation tests require a dedicated Windows guest. This host can compile the fixture without launching it.'
    }
}
$repo = Split-Path $PSScriptRoot -Parent
$id = [guid]::NewGuid().ToString('N')
$fixture = [IO.Directory]::CreateTempSubdirectory('npdownloader-setup-test-').FullName
$payload = Join-Path $fixture 'payload'
$output = Join-Path $fixture 'output'
$installed = Join-Path $fixture 'installed'
$managed = Join-Path $fixture 'Managed'
$outside = Join-Path $fixture 'outside'
$registry = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NPDS-F-$($id)_is1"
$shortcut = Join-Path $fixture 'StartMenu/NPDownloader.lnk'
$names = @('NPDownloader.exe', 'NPDownloader.exe.config', 'NPDownloader.Worker.exe',
    'NPDownloader.Worker.exe.config', 'NPDownloader.Core.dll')
$checks = [Collections.Generic.List[string]]::new()
$scope = if ($RunInIsolatedWindows) { 'isolated Windows guest; unique HKCU entry and temporary directory' }
    else { 'compile only; fixture executables are not launched' }
$result = [ordered]@{status='RUNNING'; scope=$scope; checks=@(); exitMismatch=$null; error=$null}
$running = $null

function Check([string]$Name, [bool]$Condition) {
    if (-not $Condition) { throw "FAIL: $Name" }
    $checks.Add($Name)
    Write-Host "PASS: $Name"
}

function Execute([string]$File, [string]$Case, [int]$Expected, [string]$Directory = '', [string]$Message = '',
    [string]$Language = 'chinesesimplified') {
    $log = Join-Path $fixture "$Case.log"
    $params = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-',('/LOG="{0}"' -f $log))
    if ($Directory) { $params += @(('/DIR="{0}"' -f $Directory), "/LANG=$Language") }
    $process = Start-Process -FilePath $File -ArgumentList $params -WindowStyle Hidden -PassThru
    try {
        if (-not $process.WaitForExit(60000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "Fixture timed out: $Case. Log: $log"
        }
        $process.Refresh()
        $actual = $process.ExitCode
        if ($actual -ne $Expected) {
            $result.exitMismatch = [ordered]@{case=$Case; expected=$Expected; actual=$actual; log=$log}
            throw "Unexpected exit for ${Case}. Expected $Expected, got $actual. Inno log: $log"
        }
        Check "$Case exit code $Expected" $true
        if ($Message) { Check "$Case rejected for the expected reason" ([IO.File]::ReadAllText($log).Contains($Message)) }
    }
    finally { $process.Dispose() }
}

function CheckPayload {
    foreach ($name in $names) {
        $actual = (Get-FileHash -LiteralPath (Join-Path $installed $name) -Algorithm SHA256).Hash
        Check "fixture bytes preserved: $name" ($actual -eq $hashes[$name])
    }
}

function Compile-Setup([string]$Version) {
    $source = Join-Path $fixture 'VersionFixture.cs'
    [IO.File]::WriteAllText($source, @"
[assembly: System.Reflection.AssemblyFileVersion("$Version")]
internal static class VersionFixture { private static void Main() {} }
"@)
    $ui = Join-Path $payload 'NPDownloader.exe'
    & (Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe') /nologo /target:winexe "/out:$ui" $source
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the versioned inert executable.' }
    $compilerArgs = @('/Qp', "/DPayloadRoot=$payload", "/DOutputRoot=$output", "/DSetupVersion=$Version",
        "/DInstallerTestId=$id", "/DFixtureRoot=$fixture",
        "/DUpgradeUiHash=$((Get-FileHash -LiteralPath $ui).Hash)",
        "/DUpgradeWorkerHash=$((Get-FileHash -LiteralPath (Join-Path $payload 'NPDownloader.Worker.exe')).Hash)",
        "/DUpgradeCoreHash=$((Get-FileHash -LiteralPath (Join-Path $payload 'NPDownloader.Core.dll')).Hash)",
        (Join-Path $repo 'installer/NPDownloader.iss'))
    & $IsccPath @compilerArgs | Out-Host
    Check "inert installer $Version compiled" ($LASTEXITCODE -eq 0)
    $setupPath = Join-Path $output "NPDownloader-$Version-win-x64-setup.exe"
    Check "compiled installer $Version exists" ([IO.File]::Exists($setupPath))
    $setupPath
}

try {
    foreach ($folder in @($payload,$output,$outside)) { $null = [IO.Directory]::CreateDirectory($folder) }
    foreach ($name in $names) {
        $file = Join-Path $payload $name
        [IO.File]::WriteAllText($file, "INERT FIXTURE $id - $name")
    }
    $sentinel = Join-Path $outside 'preserve.txt'
    [IO.File]::WriteAllText($sentinel, 'outside sentinel')
    $setup = Compile-Setup '1.2.3.4'
    $hashes = @{}
    foreach ($name in $names) { $hashes[$name] = (Get-FileHash -LiteralPath (Join-Path $payload $name)).Hash }
    $binaries = @('NPDownloader.exe', 'NPDownloader.Worker.exe', 'NPDownloader.Core.dll')
    foreach ($name in $binaries | Where-Object { $_ -ne 'NPDownloader.exe' }) {
        [IO.File]::AppendAllText((Join-Path $payload $name), ' version two')
    }
    $newSetup = Compile-Setup '1.2.4.0'
    if (!$RunInIsolatedWindows) {
        $result.status = 'COMPILED'
        return
    }

    $wrong = Join-Path $fixture 'wrong-target'
    Execute $setup 'wrong-directory' 7 $wrong 'NPDownloader 只能使用固定安装目录'
    Execute $setup 'wrong-directory-english' 7 $wrong 'NPDownloader must use its fixed installation folder' 'english'
    Check 'wrong /DIR wrote no installation or registration' (-not (Test-Path -LiteralPath $wrong) -and -not (Test-Path -LiteralPath $registry))

    $null = [IO.Directory]::CreateDirectory($managed)
    $journal = Join-Path $managed 'active.json'
    [IO.File]::WriteAllText($journal, 'incomplete transaction fixture')
    Execute $setup 'active-transaction' 7 $installed '本机还有未完成的升级'
    Check 'incomplete transaction left untouched' ([IO.File]::ReadAllText($journal) -eq 'incomplete transaction fixture' -and
        -not (Test-Path -LiteralPath $installed))
    [IO.File]::Delete($journal)
    $lockPath = Join-Path $managed 'worker.lock'
    $lock = [IO.File]::Open($lockPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        Execute $setup 'busy-transaction-lock' 7 $installed '无法取得升级事务锁'
        Check 'exclusive worker lock blocked file installation' (-not (Test-Path -LiteralPath $installed))
    }
    finally { $lock.Dispose() }
    [IO.File]::Delete($lockPath)
    [IO.Directory]::Delete($managed)

    $source = Join-Path $fixture 'WaitFixture.cs'
    [IO.File]::WriteAllText($source, 'internal static class WaitFixture { private static void Main() { System.Threading.Thread.Sleep(120000); } }')
    foreach ($component in @('Ui','Worker')) {
        $executable = Join-Path $fixture "NPDownloader.$($component)Fixture-$id.exe"
        & (Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe') /nologo /target:winexe "/out:$executable" $source
        if ($LASTEXITCODE -ne 0) { throw 'Could not compile the inert process fixture.' }
        $running = Start-Process -FilePath $executable -WindowStyle Hidden -PassThru
        try {
            Execute $setup "busy-$component" 7 $installed '仍在运行'
            Check "$component process was left running and no files were installed" (-not $running.HasExited -and -not (Test-Path -LiteralPath $installed))
        }
        finally {
            if (-not $running.HasExited) { $running.Kill(); $running.WaitForExit() }
            $running.Dispose(); $running = $null
        }
    }

    $junction = New-Item -Path $installed -ItemType Junction -Target $outside
    try {
        Execute $setup 'joined-destination' 7 $installed '无法确认安装目录安全'
        Check 'outside of junction received no installation files' (@(Get-ChildItem -LiteralPath $outside -Force).Count -eq 1 -and
            [IO.File]::ReadAllText($sentinel) -eq 'outside sentinel')
    }
    finally {
        if ($junction.Attributes -band [IO.FileAttributes]::ReparsePoint) { [IO.Directory]::Delete($installed) }
    }

    $null = [IO.Directory]::CreateDirectory($installed)
    $existing = Join-Path $installed 'NPDownloader.Worker.exe'
    [IO.File]::WriteAllText($existing, 'do not replace the existing worker')
    Execute $setup 'existing-unregistered' 7 $installed '请先核对原来的部署方式'
    Check 'existing worker and folder content were preserved' ([IO.File]::ReadAllText($existing) -eq 'do not replace the existing worker' -and
        @(Get-ChildItem -LiteralPath $installed -Force).Count -eq 1 -and -not (Test-Path -LiteralPath $registry))
    [IO.File]::Delete($existing)
    [IO.Directory]::Delete($installed)

    Execute $setup 'clean-install' 0 $installed
    CheckPayload
    $installedNames = @(Get-ChildItem -LiteralPath $installed -Force | Where-Object Name -notlike 'unins*')
    Check 'only the five payload entries were installed' ($installedNames.Count -eq $names.Count -and
        @($installedNames | Where-Object Name -cnotin $names).Count -eq 0)
    Check 'no managed state was created by Setup' (-not (Test-Path -LiteralPath $managed))
    $registration = Get-ItemProperty -LiteralPath $registry
    Check 'fixture owns a standalone HKCU uninstall entry' ($registration.DisplayName -eq 'NPDownloader' -and
        $registration.InstallLocation.TrimEnd('\') -eq $installed)
    Check 'start-menu link resolves to the installed downloader' ((Test-Path -LiteralPath $shortcut) -and
        (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath -eq (Join-Path $installed 'NPDownloader.exe'))

    Execute $setup 'repeat-setup' 7 $installed '请使用高于目前已安装版本'
    CheckPayload
    $configuration = Join-Path $installed 'NPDownloader.exe.config'
    [IO.File]::WriteAllText($configuration, 'preserve existing configuration')
    $untracked = Join-Path $installed 'user-file.txt'
    [IO.File]::WriteAllText($untracked, 'preserve untracked user file')
    Set-ItemProperty -LiteralPath $registry -Name InstallLocation -Value $outside
    Execute $newSetup 'mismatched-registration' 7 $installed '无法核对原安装'
    Set-ItemProperty -LiteralPath $registry -Name InstallLocation -Value "$installed\"
    Execute $newSetup 'upgrade-in-place' 0 $installed
    foreach ($name in $binaries) {
        Check "updated binary $name" ((Get-FileHash -LiteralPath (Join-Path $installed $name)).Hash -eq
            (Get-FileHash -LiteralPath (Join-Path $payload $name)).Hash)
    }
    Check 'upgrade updated registration and reused its uninstaller' ((Get-ItemProperty -LiteralPath $registry).DisplayVersion -eq '1.2.4.0' -and
        @(Get-ChildItem -LiteralPath $installed -Filter 'unins*.exe').Count -eq 1)
    Check 'upgrade preserved existing configuration and untracked files' ([IO.File]::ReadAllText($configuration) -eq 'preserve existing configuration' -and
        [IO.File]::ReadAllText($untracked) -eq 'preserve untracked user file')
    Execute $setup 'downgrade' 7 $installed '请使用高于目前已安装版本'
    $uninstaller = Join-Path $installed 'unins000.exe'
    $null = [IO.Directory]::CreateDirectory($managed)
    [IO.File]::WriteAllText($journal, 'uninstall must preserve this transaction')
    Execute $uninstaller 'blocked-uninstall' 1
    Check 'pending recovery preserved both journal and uninstall registration' ((Test-Path -LiteralPath $registry) -and (Test-Path -LiteralPath $journal))
    [IO.File]::Delete($journal)
    [IO.File]::WriteAllText((Join-Path $managed 'test-state.txt'), 'preserve private state')
    [IO.File]::WriteAllText($lockPath, 'completed worker lock file')
    Execute $uninstaller 'uninstall' 0
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ((Test-Path -LiteralPath $registry) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
    Check 'uninstall removed its own registration, payload, and link' (-not (Test-Path -LiteralPath $registry) -and
        -not (Test-Path -LiteralPath (Join-Path $installed 'NPDownloader.Worker.exe')) -and -not (Test-Path -LiteralPath $shortcut))
    Check 'uninstall left private state and outside data intact' ([IO.File]::ReadAllText((Join-Path $managed 'test-state.txt')) -eq 'preserve private state' -and
        [IO.File]::ReadAllText($sentinel) -eq 'outside sentinel' -and [IO.File]::ReadAllText($untracked) -eq 'preserve untracked user file')
    $lockContents = $null
    while ($null -eq $lockContents -and [DateTime]::UtcNow -lt $deadline) {
        try { $lockContents = [IO.File]::ReadAllText($lockPath) }
        catch [IO.IOException] { Start-Sleep -Milliseconds 100 }
    }
    Check 'idle transaction lock file was preserved and released' ($lockContents -eq 'completed worker lock file')
    $result.status = 'PASSED'
}
catch {
    $result.status = 'FAILED'
    $result.error = $_.Exception.Message
    throw
}
finally {
    if ($running -and -not $running.HasExited) { $running.Kill(); $running.WaitForExit() }
    $result.checks = @($checks.ToArray())
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $fixture 'result.json') -Encoding utf8
    Write-Output "DOWNLOADER_SETUP_TEST_RESULT: $(Join-Path $fixture 'result.json')"
}
