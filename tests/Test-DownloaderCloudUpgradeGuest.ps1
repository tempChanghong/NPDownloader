param([Parameter(Mandatory)][string]$Root, [switch]$RecoverInterrupted)
$ErrorActionPreference = 'Stop'
$Root = [IO.Path]::GetFullPath($Root)
$os = Get-CimInstance Win32_OperatingSystem
$vm = Get-CimInstance Win32_ComputerSystem
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($Root -notmatch '(?i)^C:\\Windows\\Temp\\NPDownloader-SelfUpgrade-Handoff-[a-z0-9-]+$' -or
    $os.Caption -notlike '*Windows 10*' -or $vm.Manufacturer -notmatch 'VMware' -or
    [Diagnostics.Process]::GetCurrentProcess().SessionId -ne 0 -or
    ![Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Use the elevated, non-interactive Win10 VMware test session.'
}
$appHome = Join-Path $env:ProgramFiles 'NPDownloader'
$machine = Join-Path $env:ProgramData 'NPDownloader'
$personal = Join-Path $env:LOCALAPPDATA 'NPDownloader'
$uninstall = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{57A6ECBB-5785-4E4C-AA24-AE1FC884FD35}_is1'
$upgradeState = 'HKLM:\Software\NovarkPower\NPDownloader\SelfUpgrade'
$locations = @($appHome,$machine,$personal,$uninstall,$upgradeState)
if (($locations | Where-Object { Test-Path -LiteralPath $_ }) -or (Get-Process NPDownloader,NPDownloader.Worker -ErrorAction SilentlyContinue)) {
    throw 'Existing Downloader state found.'
}
function ClassroomProcesses {
    @(Get-Process teach,ClassIsland.Desktop -ErrorAction SilentlyContinue | ForEach-Object {
        '{0}:{1}:{2}' -f $_.ProcessName,$_.Id,$_.StartTime.ToUniversalTime().Ticks
    } | Sort-Object)
}
function StartOwned([string]$Exe,[string]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe,$Arguments)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    [Diagnostics.Process]::Start($info)
}
function RunSetup([string]$Exe,[string]$Name) {
    $log = Join-Path $Root ($Name + '.log')
    $process = StartOwned $Exe ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LANG=english /LOG="' + $log + '"')
    try {
        if (!$process.WaitForExit(60000)) { $process.Kill(); throw "Timeout in $Name" }
        if ($process.ExitCode -ne 0) { throw "$Name ended with $($process.ExitCode)" }
    } finally { $process.Dispose() }
}
function RemoveFixtureLocation([string]$Location) {
    for ($retry = 0; $retry -lt 25; $retry++) {
        try {
            if (Test-Path -LiteralPath $Location) { Remove-Item -LiteralPath $Location -Recurse -Force }
            return
        } catch [IO.IOException] {
            if ($retry -eq 24) { throw }
            Start-Sleep -Milliseconds 400
        }
    }
}
$before = @(ClassroomProcesses)
$store = [Security.Cryptography.X509Certificates.X509Store]::new('Root','LocalMachine')
$userStore = [Security.Cryptography.X509Certificates.X509Store]::new('My','CurrentUser')
$signer = $tls = $server = $null
$addedSigner = $false
$setupStarted = $false
$report = [ordered]@{ result='FAILED'; build=$os.BuildNumber; ui=$null; originalProcesses=$before; restored=$false; error=$null }
try {
    $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    $userStore.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    $signer = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
        (Join-Path $Root 'fixture-signer.pfx'),'',[Security.Cryptography.X509Certificates.X509KeyStorageFlags]::UserKeySet)
    if ($signer.Subject -cne 'CN=NPDownloader Handoff Isolated Cloud Fixture' -or
        ($store.Certificates | Where-Object Thumbprint -eq $signer.Thumbprint)) { throw 'Expected a unique fixture signer.' }
    $store.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($signer.RawData))
    $addedSigner = $true
    $tlsArgs = @{ Type='SSLServerAuthentication'; DnsName='localhost'; CertStoreLocation='Cert:\CurrentUser\My'
        NotAfter=(Get-Date).AddHours(3); KeyAlgorithm='RSA'; KeyLength=2048; HashAlgorithm='SHA256' }
    $tls = New-SelfSignedCertificate @tlsArgs
    $store.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($tls.RawData))
    [IO.File]::WriteAllBytes((Join-Path $Root 'tls.pfx'),$tls.Export('Pfx',''))

    $baseline = Join-Path $Root 'baseline.exe'
    $exe = Join-Path $Root 'NPDownloader-1.0.0.2-win-x64-upgrade.exe'
    foreach ($file in @($baseline,$exe)) {
        Set-AuthenticodeSignature -LiteralPath $file -Certificate $signer -HashAlgorithm SHA256 | Out-Null
        if ((Get-AuthenticodeSignature -LiteralPath $file).Status -ne 'Valid') { throw "Fixture Authenticode failed: $file" }
    }
    Copy-Item -LiteralPath $exe -Destination (Join-Path $Root 'upgrade.exe')
    Copy-Item -LiteralPath $exe -Destination (Join-Path $Root 'invalid.exe')
    $invalid = Join-Path $Root 'invalid.exe'
    $damaged = [IO.File]::ReadAllBytes($invalid)
    $damaged[1024] = $damaged[1024] -bxor 1
    [IO.File]::WriteAllBytes($invalid,$damaged)
    $generator = Join-Path $Root 'New-DownloaderUpgradeManifest.ps1'
    & $generator -UpgradeExe $exe -CodeSigningCertificate $signer -Revision 1 -PublisherCertificate $signer -OutputFile (Join-Path $Root 'available.json') | Out-Null
    & $generator -Withdrawn -Revision 2 -PublisherCertificate $signer -OutputFile (Join-Path $Root 'withdrawn.json') | Out-Null
    & $generator -UpgradeExe $exe -CodeSigningCertificate $signer -Revision 3 -PublisherCertificate $signer -OutputFile (Join-Path $Root 'renewed.json') | Out-Null
    $server = StartOwned (Join-Path $Root 'NPDownloader.Core.Tests.exe') ('--serve-self-upgrade "' + $Root + '" "' + (Join-Path $Root 'tls.pfx') + '" 49439')
    for ($i=0; $i -lt 120 -and !(Test-Path (Join-Path $Root 'port.txt')) -and !$server.HasExited; $i++) { Start-Sleep -Milliseconds 50 }
    if ($server.HasExited -or !(Test-Path (Join-Path $Root 'port.txt'))) { throw 'Loopback HTTPS fixture did not start.' }

    $setupStarted = $true
    RunSetup $baseline 'baseline'
    $script = Join-Path $Root 'Test-DownloaderMainHandoffGuest.ps1'
    $uiArgs = '-NoProfile -NonInteractive -ExecutionPolicy AllSigned -File "' + $script + '" -Root "' + $Root + '" -Cloud'
    if ($RecoverInterrupted) { $uiArgs += ' -RecoverInterrupted' }
    $ui = StartOwned "$PSHOME\powershell.exe" $uiArgs
    try {
        if (!$ui.WaitForExit(180000)) { $ui.Kill(); throw 'Timed out waiting for the guest WPF checks.' }
        $report.ui = Get-Content -LiteralPath (Join-Path $Root 'handoff-result.json') -Raw | ConvertFrom-Json
        if ($ui.ExitCode -ne 0 -or $report.ui.result -ne 'PASSED') { throw 'Guest WPF checks failed.' }
    } finally { $ui.Dispose() }
    $report.result = 'PASSED'
} catch { $report.error = ($_ | Format-List * -Force | Out-String) }
finally {
    try {
        if ($server) {
            [IO.File]::WriteAllText((Join-Path $Root 'stop.txt'),'')
            if (!$server.WaitForExit(8000)) { $server.Kill() }
            $server.Dispose()
        }
        if ($setupStarted) {
            Get-Process NPDownloader -ErrorAction SilentlyContinue | Where-Object {
                $_.SessionId -eq 0 -and $_.Path -eq (Join-Path $appHome 'NPDownloader.exe')
            } | ForEach-Object { $_.CloseMainWindow() | Out-Null; if (!$_.WaitForExit(3000)) { $_.Kill(); $_.WaitForExit() } }
            $remover = Join-Path $appHome 'unins000.exe'
            if (Test-Path -LiteralPath $remover) { RunSetup $remover 'uninstall' }
            foreach ($location in $locations) { RemoveFixtureLocation $location }
        }
    } catch { $report.error = "$($report.error) Cleanup: $($_.Exception.Message)" }
    finally {
        if ($addedSigner) { $store.Remove($signer) }
        if ($tls) { $store.Remove($tls); $userStore.Remove($tls) }
        $report.restored = (@(ClassroomProcesses) -join '|') -ceq ($before -join '|') -and
            !($locations | Where-Object { Test-Path -LiteralPath $_ }) -and
            !($store.Certificates | Where-Object { $_.Thumbprint -in @($signer.Thumbprint,$tls.Thumbprint) })
        if ($signer) { $signer.Dispose() }
        if ($tls) { $tls.Dispose() }
        $store.Dispose()
        $userStore.Dispose()
        $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Root 'cloud-guest-result.json') -Encoding UTF8
    }
}
if ($report.result -ne 'PASSED' -or !$report.restored) { exit 1 }
