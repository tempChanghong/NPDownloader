param([Parameter(Mandatory)][string]$EvidenceDirectory, [switch]$StraightUpgrade)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($EvidenceDirectory).TrimEnd('\')
$os = Get-CimInstance Win32_OperatingSystem
$vm = Get-CimInstance Win32_ComputerSystem
$user = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($os.Caption -notlike '*Windows 10*' -or $vm.Model -notmatch 'VMware|Virtual Machine|VirtualBox|QEMU' -or
    ![Security.Principal.WindowsPrincipal]::new($user).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or
    $root -notmatch '(?i)^C:\\Windows\\Temp\\NPDownloader-SelfUpgrade-[a-z0-9-]+$') {
    throw 'Use a clean, elevated Windows 10 guest and a dedicated NPDownloader-SelfUpgrade directory.'
}
$homePath = Join-Path $env:ProgramFiles 'NPDownloader'
$programState = Join-Path $env:ProgramData 'NPDownloader'
$managed = Join-Path $programState 'Managed'
$reg = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{57A6ECBB-5785-4E4C-AA24-AE1FC884FD35}_is1'
$receipt = 'HKLM:\Software\NovarkPower\NPDownloader\SelfUpgrade'
$userState = Join-Path $env:LOCALAPPDATA 'NPDownloader'
$locations = @($homePath,$programState,$reg,$receipt,$userState)
if (($locations | Where-Object { Test-Path -LiteralPath $_ }) -or
    (Get-Process NPDownloader,NPDownloader.Worker -ErrorAction SilentlyContinue)) { throw 'Existing Downloader state found.' }

function Classroom {
    @(Get-Process teach,ClassIsland.Desktop -ErrorAction SilentlyContinue | ForEach-Object {
        '{0}:{1}:{2}' -f $_.ProcessName,$_.Id,$_.StartTime.ToUniversalTime().Ticks
    })
}
$before = @(Classroom)
$checks = [Collections.Generic.List[string]]::new()
$report = [ordered]@{ status='FAILED'; build=$os.BuildNumber; session=[Diagnostics.Process]::GetCurrentProcess().SessionId
    checks=@(); signatures=[ordered]@{}; restored=$false; error=$null }
function Check($Name, [bool]$Pass) {
    if (!$Pass) { throw "FAIL: $Name" }
    $checks.Add($Name)
}
function Hash($Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash }
function Version { (Get-ItemProperty -LiteralPath $reg -Name DisplayVersion).DisplayVersion }
function Attempt { Get-ItemPropertyValue -LiteralPath $receipt -Name LastAttempt -ErrorAction SilentlyContinue }

function StartSetup($File, $Case, $Extra) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.Arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LANG=english /LOG="' +
        (Join-Path $root ($Case + '.log')) + '" ' + $Extra
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($info)
    $null = $process.Handle
    $process
}
function StopFixture($Process) {
    if (!$Process.HasExited) {
        & "$env:SystemRoot\System32\taskkill.exe" /PID $Process.Id /T /F | Out-Null
        if (!$Process.WaitForExit(5000)) { throw 'Could not stop the specific test installer.' }
    }
}
function Execute($File, $Case, [int]$Code, $Signal, $Extra) {
    $p = StartSetup $File $Case $Extra
    try {
        if (!$p.WaitForExit(60000)) { StopFixture $p; throw ("Timed out: " + $Case) }
        Check "$Case exit $Code (actual $($p.ExitCode))" ($p.ExitCode -eq $Code)
        if ($Signal) { Check "$Case log marker" ((Get-Content -Raw (Join-Path $root ($Case + '.log'))).Contains($Signal)) }
    } finally { $p.Dispose() }
}

$signer = $null
$trust = $null
$running = $null
try {
    $signing = @{ Type='CodeSigningCert'; KeyAlgorithm='RSA'; KeyLength=3072; HashAlgorithm='SHA256'
        Subject=('CN=NPDownloader guest fixture ' + [guid]::NewGuid()); CertStoreLocation='Cert:\CurrentUser\My'
        NotAfter=(Get-Date).AddHours(3) }
    $signer = New-SelfSignedCertificate @signing
    $trust = [Security.Cryptography.X509Certificates.X509Store]::new('Root','LocalMachine')
    $trust.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    $trust.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($signer.RawData))
    foreach ($name in @('baseline.exe','upgrade.exe','interrupt.exe')) {
        $file = Join-Path $root $name
        Set-AuthenticodeSignature -LiteralPath $file -Certificate $signer -HashAlgorithm SHA256 | Out-Null
        $verified = Get-AuthenticodeSignature -LiteralPath $file
        $report.signatures[$name] = @{ status=[string]$verified.Status; sha256=(Hash $file) }
        Check "Windows verified Authenticode for $name" ($verified.Status -eq 'Valid' -and $verified.SignerCertificate.Thumbprint -eq $signer.Thumbprint)
    }
    $baseline = Join-Path $root 'baseline.exe'
    $upgrade = Join-Path $root 'upgrade.exe'
    Execute $upgrade 'clean-guard' 7 'The original installation or unfinished upgrade could not be verified.'
    Check 'upgrade refuses clean machine' (!(Test-Path $homePath) -and !(Test-Path $reg))
    Execute $baseline 'baseline' 0
    Check 'old installed version 1.0.0.0' ((Version) -eq '1.0.0.0')

    if ($StraightUpgrade) {
        Execute $upgrade 'normal-upgrade' 0 'NPDownloader self-upgrade: APPLIED'
        Check 'straight upgrade registered target without an existing attempt' ((Version) -eq '1.0.0.1' -and [bool](Attempt))
    } else {
        $running = StartSetup (Join-Path $root 'interrupt.exe') 'interrupt' ''
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while (!(Attempt) -and !$running.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        Check 'receipt was written before process interruption' (!$running.HasExited -and [bool](Attempt))
        StopFixture $running
        $running.Dispose(); $running = $null
        $originalReceipt = Attempt
        Execute $upgrade 'normal-reopen' 1 'NPDownloader self-upgrade: ORIGINAL_INTACT'
        Execute $upgrade 'read-original' 1 'NPDownloader self-upgrade: ORIGINAL_INTACT' '/VERIFYUPGRADE=1'
        Check 'reopening preserved original attempt and version' ((Attempt) -ceq $originalReceipt -and (Version) -eq '1.0.0.0')

        $keep = @(
            (Join-Path $homePath 'NPDownloader.exe.config'), (Join-Path $homePath 'NPDownloader.Worker.exe.config'),
            (Join-Path $userState 'software-use-v1.txt'), (Join-Path $userState 'school-access-v1.json'),
            (Join-Path $managed 'results\original-operation.json'), (Join-Path $homePath 'bundled\kept.bin')
        )
        foreach ($file in $keep | Select-Object -Skip 2) {
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
            $contents = switch ([IO.Path]::GetFileName($file)) {
                'software-use-v1.txt' { 'Classroom' }
                'school-access-v1.json' { '{"schemaVersion":1,"backendUrl":"https://school.example.invalid","schoolName":"Fixture school"}' }
                'original-operation.json' { '{"operationId":"9b271395-d173-45ca-89a3-a56d92aedd76","status":"SUCCEEDED"}' }
                default { 'isolated payload sentinel' }
            }
            [IO.File]::WriteAllText($file, $contents)
        }
        $hashes = @{}
        foreach ($file in $keep) { $hashes[$file] = Hash $file }
        $gate = [IO.File]::Open((Join-Path $managed 'worker.lock'),'Open','ReadWrite','None')
        try { Execute $upgrade 'running-maintenance' 7 'The update lock is unavailable.' '/CONTINUEUPGRADE=1' }
        finally { $gate.Dispose() }
        $active = Join-Path $managed 'active.json'
        [IO.File]::WriteAllText($active,'{"operationId":"9b271395-d173-45ca-89a3-a56d92aedd76"}')
        try {
            $digest = Hash $active
            Execute $upgrade 'pending-maintenance' 7 'This computer has an unfinished update.' '/CONTINUEUPGRADE=1'
            Check 'maintenance journal unchanged' ((Hash $active) -eq $digest)
        } finally { [IO.File]::Delete($active) }
        Check 'maintenance guards kept original attempt and version' ((Attempt) -ceq $originalReceipt -and (Version) -eq '1.0.0.0')

        $core = Join-Path $homePath 'NPDownloader.Core.dll'
        [IO.File]::WriteAllText($core,'unknown fixture')
        $foreign = Hash $core
        Execute $upgrade 'unknown-file' 1 'NPDownloader self-upgrade: NEEDS_REVIEW' '/CONTINUEUPGRADE=1'
        Check 'unknown file preserved' ((Hash $core) -eq $foreign)
        [IO.File]::Copy((Join-Path $root 'target-core.dll'),$core,$true)
        Execute $upgrade 'read-mixed' 1 'NPDownloader self-upgrade: NEEDS_REVIEW' '/VERIFYUPGRADE=1'
        Execute $upgrade 'continue-original' 0 'NPDownloader self-upgrade: APPLIED' '/CONTINUEUPGRADE=1'
        Execute $upgrade 'read-applied' 1 'NPDownloader self-upgrade: APPLIED' '/VERIFYUPGRADE=1'
        Check 'original attempt carried through repair' ((Attempt) -ceq $originalReceipt)
        Check 'original registration location with new version' ((Version) -eq '1.0.0.1' -and
            (Get-ItemPropertyValue -LiteralPath $reg -Name InstallLocation).TrimEnd('\') -eq $homePath)
        $expected = Get-Content -Raw (Join-Path $root 'payload-hashes.json') | ConvertFrom-Json
        foreach ($p in $expected.PSObject.Properties) {
            Check "installed $($p.Name) matches package" ((Hash (Join-Path $homePath $p.Name)) -eq $p.Value)
        }
        foreach ($file in $keep) { Check "preserved $file" ((Hash $file) -eq $hashes[$file]) }
    }
    $report.status = 'PASSED'
} catch {
    $report.error = $_.ToString()
} finally {
    try {
        if ($running) { StopFixture $running; $running.Dispose() }
        if (Test-Path -LiteralPath $reg) {
            $uninstall = (Get-ItemPropertyValue -LiteralPath $reg -Name UninstallString).Trim('"')
            if ([IO.Path]::GetDirectoryName($uninstall) -ne $homePath -or [IO.Path]::GetFileName($uninstall) -notmatch '^unins\d+\.exe$') {
                throw 'Unexpected uninstaller.'
            }
            Execute $uninstall 'uninstall' 0
            Check 'original uninstall ownership retained' (!(Test-Path $reg) -and
                !(Test-Path (Join-Path $homePath 'NPDownloader.exe.config')) -and
                !(Test-Path (Join-Path $homePath 'NPDownloader.Worker.exe.config')))
        }
        $lock = Join-Path $managed 'worker.lock'
        $releaseDeadline = [DateTime]::UtcNow.AddSeconds(10)
        while (Test-Path -LiteralPath $lock) {
            try {
                $probe = [IO.File]::Open($lock,'Open','ReadWrite','None')
                $probe.Dispose()
                break
            } catch [IO.IOException] {
                if ([DateTime]::UtcNow -ge $releaseDeadline) { throw }
                Start-Sleep -Milliseconds 200
            }
        }
        foreach ($path in @($homePath,$programState,$userState)) {
            if (!(Test-Path -LiteralPath $path)) { continue }
            $resolved = (Resolve-Path -LiteralPath $path).Path
            if ($resolved -ne $path -or [IO.Path]::GetFileName($resolved) -ne 'NPDownloader' -or
                (@(Get-Item -Force -LiteralPath $resolved) + @(Get-ChildItem -LiteralPath $resolved -Recurse -Force) |
                    Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) { throw "Unsafe fixture path $path." }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
        if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt }
        Check 'C30 and ClassIsland process identities unchanged' (@(Compare-Object $before @(Classroom)).Count -eq 0)
        $report.restored = !($locations | Where-Object { Test-Path -LiteralPath $_ })
    } catch {
        $report.status = 'FAILED'
        $report.error = "$($report.error) | cleanup: $_"
    } finally {
        if ($trust) {
            if ($signer) { $trust.Remove($signer) }
            $trust.Dispose()
        }
        if ($signer) { Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $signer.Thumbprint) -DeleteKey }
        $report.checks = @($checks.ToArray())
        $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $root 'result.json') -Encoding UTF8
    }
}
if ($report.status -ne 'PASSED' -or !$report.restored) { exit 1 }
