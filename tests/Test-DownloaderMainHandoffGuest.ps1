param([Parameter(Mandatory)][string]$Root, [switch]$Cloud)
$ErrorActionPreference='Stop'
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
if ($Root -notmatch '(?i)^C:\\Windows\\Temp\\NPDownloader-SelfUpgrade-Handoff-[a-z0-9-]+$' -or
    (Get-CimInstance Win32_ComputerSystem).Manufacturer -notmatch 'VMware' -or
    (Get-CimInstance Win32_OperatingSystem).Caption -notlike '*Windows 10*' -or
    [Diagnostics.Process]::GetCurrentProcess().SessionId -ne 0) {
    throw 'This UI and installer scenario must use the dedicated Win10 guest test session.'
}
$testSigner = Get-AuthenticodeSignature -LiteralPath (Join-Path $Root 'upgrade.exe')
if ($testSigner.Status -ne 'Valid' -or $testSigner.SignerCertificate.Subject -notlike 'CN=NPDownloader Handoff Isolated*') {
    throw 'Expected a valid, guest-only test certificate.'
}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class GuestUi {
 [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, string s);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
 [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h,int x,int y,int w,int hgt,bool repaint);
}
"@
$appPath='C:\Program Files\NPDownloader\NPDownloader.exe'
$worker='C:\Program Files\NPDownloader\NPDownloader.Worker.exe'
$pending=Join-Path $env:LOCALAPPDATA 'NPDownloader\SelfUpgrade\pending.txt'
$machine='HKLM:\Software\NovarkPower\NPDownloader\SelfUpgrade\Attempts'
$reg='HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{57A6ECBB-5785-4E4C-AA24-AE1FC884FD35}_is1'
$lock='C:\ProgramData\NPDownloader\Managed\worker.lock'
$checks=[Collections.Generic.List[string]]::new()
$report=[ordered]@{ checks=@(); setupId=$null; observed=@(); result='FAILED'; error=$null }
function Check($name,[bool]$ok) {
  if(!$ok){throw "FAIL: $name"}
  $checks.Add($name)
}
function WaitFor([scriptblock]$condition,[int]$seconds=15) {
  $end=[DateTime]::UtcNow.AddSeconds($seconds)
  do {
    $result=& $condition
    if($result){return $result}
    Start-Sleep -Milliseconds 80
  }while([DateTime]::UtcNow -lt $end)
  throw "Timed out: $condition"
}
function Find($el,$id){
  $el.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new(
    [Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
}
function InvokeButton($button){
  $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Launch {
  $p=Start-Process $appPath -PassThru
  [void](WaitFor {$p.Refresh(); !$p.HasExited -and $p.MainWindowHandle -ne 0 })
  $view=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
  $viewTab=Find $view SchoolMaintenanceTab
  $viewTab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
  [void](WaitFor {Find $view SelfUpgradePrimaryActionButton})
  [pscustomobject]@{ process=$p; root=$view }
}
function State($window) {
  $detail=Find $window.root SelfUpgradeDetailText
  if($detail){return $detail.Current.Name}
  ''
}
function Pick($window,$name) {
  InvokeButton (Find $window.root SelfUpgradePrimaryActionButton)
  $pidApp=$window.process.Id
  $rootUi=[Windows.Automation.AutomationElement]::RootElement
  $dialog=WaitFor {
    $rootUi.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) |
      Where-Object {$_.Current.ProcessId -eq $pidApp -and $_.Current.ClassName -eq '#32770' -and $_.Current.Name -like '*NPDownloader*'} |
      Select-Object -First 1
  }
  $elements=$dialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
  $edit=$elements | Where-Object {$_.Current.AutomationId -eq '1148' -and $_.Current.ClassName -eq 'Edit'} | Select-Object -First 1
  $open=$elements | Where-Object {$_.Current.AutomationId -eq '1' -and $_.Current.ClassName -eq 'Button'} | Select-Object -First 1
  if(!$edit -or !$open){throw 'The native file picker controls were unavailable.'}
  [void][GuestUi]::SendMessage([IntPtr]$edit.Current.NativeWindowHandle,12,[IntPtr]::Zero,(Join-Path $Root $name))
  if(![GuestUi]::PostMessage([IntPtr]$dialog.Current.NativeWindowHandle,273,[IntPtr]1,[IntPtr]$open.Current.NativeWindowHandle)){
    throw 'Could not confirm picker'
  }
  Start-Sleep -Milliseconds 350
}
function CloudMode($state) {
  [IO.File]::WriteAllText((Join-Path $Root 'mode.txt'), $state)
}
function CloudClick($window) {
  InvokeButton (Find $window.root SelfUpgradeCloudActionButton)
}
function CloudPreview($window) {
  CloudClick $window
  [void](WaitFor {(Find $window.root SelfUpgradeCloudActionButton).Current.Name -eq '下载更新'})
  CloudClick $window
  WaitFor {$text=State $window;if($text -like '*云端更新已下载*签名已验证*'){$text}}
}

$app=$null
$gate=$null
try {
  if ((Get-CimInstance Win32_ComputerSystem).Manufacturer -notmatch 'VMware' -or
      (Get-ItemPropertyValue $reg DisplayVersion) -ne '1.0.0.1' -or (Test-Path $pending)) {throw 'Expected only the isolated test baseline'}
  foreach($p in @(Get-Process NPDownloader -ErrorAction SilentlyContinue)) {
    if($p.SessionId -ne 0 -or $p.MainModule.FileName -ne $appPath){throw 'Unexpected app process'}
    $p.Kill();$p.WaitForExit()
  }
  $app=Launch
  [void][GuestUi]::MoveWindow($app.process.MainWindowHandle,0,0,700,500,$true)
  Pick $app 'invalid.exe'
  $bad=WaitFor {$text=State $app;if($text -like '*无法验证*'){ $text }}
  Check 'invalid signature is rejected by the installed WPF app' (!(Test-Path $pending))
  $report.observed+=@($bad)
  Pick $app 'baseline.exe'
  $wrong=WaitFor {$text=State $app;if($text -like '*支持主窗接力*'){ $text }}
  Check 'same signer wrong product is rejected by installed WPF app' (!(Test-Path $pending))
  $report.observed+=@($wrong)
  if ($Cloud) {
    CloudMode 'available'
    $report.observed+=@(CloudPreview $app)
    CloudMode 'withdrawn'
    InvokeButton (Find $app.root SelfUpgradePrimaryActionButton)
    $withdrawal=WaitFor {$text=State $app;if($text -like '*已撤下或变化*'){$text}}
    $report.observed+=@($withdrawal)
    Check 'signed withdrawal after download removes the preview without creating an attempt' (
      !(Test-Path $pending) -and !(Test-Path $machine) -and
      (Find $app.root SelfUpgradePrimaryActionButton).Current.Name -eq '选择本地升级 EXE' -and
      @(Get-ChildItem (Split-Path $pending) -Filter 'candidate-*.exe').Count -eq 0)
    CloudMode 'offline'
    CloudClick $app
    $offline=WaitFor {$text=State $app;if($text -like '*暂无法连接*'){$text}} 18
    $report.observed+=@($offline)
    Check 'offline cloud check leaves the local native picker enabled' (
      (Find $app.root SelfUpgradePrimaryActionButton).Current.IsEnabled -and !(Test-Path $pending))
  }
  Pick $app 'upgrade.exe'
  $valid=WaitFor {$text=State $app;if($text -like '*签名已验证*'){ $text }}
  $report.observed+=@($valid)
  Check 'valid selected EXE preview is confirmed' ((Find $app.root SelfUpgradePrimaryActionButton).Current.Name -eq '更新并退出')

  $prep=Start-Process $worker -ArgumentList '--prepare-downloader-upgrade' -PassThru
  $null=$prep.Handle
  Check 'real worker prepared maintenance root' ($prep.WaitForExit(10000) -and $prep.ExitCode -eq 0)
  $button=Find $app.root SelfUpgradePrimaryActionButton
  $gate=[IO.File]::Open($lock,'OpenOrCreate','ReadWrite','None')
  InvokeButton $button
  try { InvokeButton $button }
  catch [Windows.Automation.ElementNotEnabledException], [Windows.Automation.ElementNotAvailableException] { }
  [void](WaitFor {Test-Path -LiteralPath $pending})
  $id=([IO.File]::ReadAllText($pending) -split '\|')[0]
  $report.setupId=$id
  $row=Join-Path $machine $id
  [void](WaitFor {(Get-ItemPropertyValue -LiteralPath $row -Name Phase -ErrorAction SilentlyContinue) -eq 'BLOCKED'} 22)
  Check 'double invocation created one exact machine attempt' (@(Get-ChildItem -LiteralPath $machine).Count -eq 1)
  Check 'maintenance became busy after preview and blocked installer preflight' ((Get-ItemPropertyValue $reg DisplayVersion) -eq '1.0.0.1')
  $gate.Dispose();$gate=$null
  Check 'app closed only after installer accepted handoff' ($app.process.WaitForExit(8000))

  $app=Launch
  $blocked=WaitFor {$text=State $app;if($text -like "*$id*" -and $text -like '*拦住*'){$text}}
  $report.observed+=@($blocked)
  Check 'main window reads original blocked receipt' ($blocked -like "*$id*")
  if ($Cloud) {
    CloudMode 'renewed'
    $report.observed+=@(CloudPreview $app)
    Check 'cloud selection reuses the same digest as the existing local attempt' (
      ([IO.File]::ReadAllText($pending) -split '\|')[0] -eq $id)
  } else {
    Pick $app 'upgrade.exe'
    [void](WaitFor {(State $app) -like '*签名已验证*'})
  }
  InvokeButton (Find $app.root SelfUpgradePrimaryActionButton)
  [void](WaitFor {(Get-ItemPropertyValue -LiteralPath $row -Name Phase -ErrorAction SilentlyContinue) -eq 'APPLYING'} 22)
  $rowData=Get-ItemProperty -LiteralPath $row
  $setup=Get-Process -Id ([int]$rowData.SetupPid)
  $observedStamp=$setup.StartTime.ToUniversalTime().ToFileTimeUtc().ToString()
  Check 'exact isolated setup process is interrupted after persisted attempt' (
    $setup.SessionId -eq 0 -and $observedStamp -eq $rowData.SetupStamp -and $setup.ProcessName -like 'upgrade*')
  $setup.Kill();$setup.WaitForExit()
  Check 'interrupted run exited old shell' ($app.process.WaitForExit(8000))
  if ($Cloud) {
    CloudMode 'offline'
    $requestsBefore = @(Get-Content (Join-Path $Root 'requests.txt')).Count
  }
  $app=Launch
  $reopen=WaitFor {$text=State $app;if($text -like '*原版本完好*' -and $text -like "*$id*"){$text}}
  $report.observed+=@($reopen)
  Check 'interrupted reopen reads same operation number without replay' (@(Get-ChildItem -LiteralPath $machine).Count -eq 1 -and (Get-ItemPropertyValue $reg DisplayVersion) -eq '1.0.0.1')
  if ($Cloud) {
    Check 'offline reopen reads receipt without contacting the release server' (
      @(Get-Content (Join-Path $Root 'requests.txt')).Count -eq $requestsBefore)
  }

  Pick $app 'upgrade.exe'
  [void](WaitFor {(State $app) -like '*签名已验证*'})
  InvokeButton (Find $app.root SelfUpgradePrimaryActionButton)
  [void](WaitFor {(Get-ItemPropertyValue -LiteralPath $row -Name Phase -ErrorAction SilentlyContinue) -eq 'APPLIED'} 25)
  Check 'original user-approved resume applied target version' ((Get-ItemPropertyValue $reg DisplayVersion) -eq '1.0.0.2')
  Check 'resume preserved operation number' (([IO.File]::ReadAllText($pending) -split '\|')[0] -eq $id)
  $app=Launch
  $success=WaitFor {$text=State $app;if($text -like '*已核对升级完成*' -and $text -like "*$id*"){$text}}
  $report.observed+=@($success)
  Check 'new main window verified installed files against the same receipt' ($success -like "*$id*")
  $report.result='PASSED'
}
catch { $report.error=($_|Format-List * -Force|Out-String); if($app){try{$report.observed+=@(State $app)}catch{}} }
finally {
  if($gate){$gate.Dispose()}
  $report.checks=@($checks.ToArray())
  $report|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $Root 'handoff-result.json') -Encoding UTF8
}
if($report.result -ne 'PASSED'){exit 1}
