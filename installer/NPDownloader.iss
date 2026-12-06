#if VER < EncodeVer(7, 1, 0)
  #error Inno Setup 7.1.0 or newer is required
#endif
#ifndef PayloadRoot
  #error PayloadRoot is required
#endif
#ifndef OutputRoot
  #error OutputRoot is required
#endif
#ifndef SetupVersion
  #error SetupVersion is required
#endif
#ifdef InstallerTestId
  #ifndef FixtureRoot
    #error FixtureRoot is required in test mode
  #endif
  #define ProductId "NPDS-F-" + InstallerTestId
  #define InstallPath FixtureRoot + "\installed"
  #define StatePath FixtureRoot + "\Managed"
#else
  #ifdef FixtureRoot
    #error FixtureRoot may only be used in test mode
  #endif
  #define ProductId "{{57A6ECBB-5785-4E4C-AA24-AE1FC884FD35}"
  #define InstallPath "{commonpf64}\NPDownloader"
  #define StatePath "{commonappdata}\NPDownloader\Managed"
#endif

[Setup]
AppId={#ProductId}
AppName=NPDownloader
AppVersion={#SetupVersion}
AppPublisher=Novark Power
VersionInfoVersion={#SetupVersion}
#ifdef DownloaderUpgrade
VersionInfoDescription=NPDownloader 原位升级
VersionInfoProductName=NPDownloader.SelfUpgrade.WinX64.Handoff1
ShowLanguageDialog=no
#else
VersionInfoDescription=NPDownloader 安装与升级
ShowLanguageDialog=yes
#endif
DefaultDirName={#InstallPath}
DefaultGroupName=NPDownloader
UsePreviousAppDir=no
UsePreviousGroup=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableStartupPrompt=yes
LanguageDetectionMethod=uilanguage
AllowRootDirectory=no
AllowNetworkDrive=no
AllowUNCPath=no
ArchitecturesAllowed=x64compatible and not arm64
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
#ifdef InstallerTestId
PrivilegesRequired=lowest
SetupMutex=NPDownloader-InstallerFixture-{#InstallerTestId}
#else
PrivilegesRequired=admin
SetupMutex=Global\NPDownloader-InstalledSetup
#endif
CloseApplications=no
RestartApplications=no
UninstallDisplayName=NPDownloader
UninstallDisplayIcon={app}\NPDownloader.exe
SetupIconFile=..\src\NPDownloader.App\Assets\npdownloader.ico
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
OutputDir={#OutputRoot}
#ifdef DownloaderUpgrade
OutputBaseFilename=NPDownloader-{#SetupVersion}-win-x64-upgrade
#else
#ifdef OfflineCombo
OutputBaseFilename=NPDownloader-{#SetupVersion}-win-x64-offline-setup
#else
OutputBaseFilename=NPDownloader-{#SetupVersion}-win-x64-setup
#endif
#endif

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
#ifdef DownloaderUpgrade
#include "NPDownloaderUpgradeMessages.iss"
#endif
chinesesimplified.FixedDirectory=NPDownloader 只能使用固定安装目录：%1
english.FixedDirectory=NPDownloader must use its fixed installation folder: %1
chinesesimplified.UnsafeDirectory=无法确认安装目录安全，本次不继续。
english.UnsafeDirectory=Setup could not verify the installation folder is safe.
chinesesimplified.ProcessRunning=NPDownloader 或更新程序仍在运行。请退出下载器并等待更新结束后重试。
english.ProcessRunning=NPDownloader or its update worker is still running. Close NPDownloader and let any update finish before trying again.
chinesesimplified.ProcessUnknown=无法核实下载器运行状态，本次不继续。
english.ProcessUnknown=Setup could not verify whether NPDownloader is running.
chinesesimplified.StateUnknown=无法核实本机升级记录，本次不继续。
english.StateUnknown=Setup could not verify the local update record.
chinesesimplified.WorkerLockBusy=无法取得升级事务锁。请等待现有升级结束后重试。
english.WorkerLockBusy=The update lock is unavailable. Wait for any existing update to finish before trying again.
chinesesimplified.ActiveUpdate=本机还有未完成的升级。请先使用现有 NPDownloader 完成恢复，再重试。
english.ActiveUpdate=This computer has an unfinished update. Use the existing NPDownloader to complete recovery before trying again.
#ifndef DownloaderUpgrade
#include "NPDownloaderUpgradeMessages.iss"
#endif
chinesesimplified.RegistrationUnavailable=无法取得 Windows 卸载登记所需权限。本次安装尚未复制文件，请联系管理员核对安装权限。
english.RegistrationUnavailable=Windows did not grant access to create the uninstall entry. Setup has not copied any files. Ask your administrator to check the installation permissions.
chinesesimplified.ExistingFolder=安装位置已存在同名目录。本次将保留其中的文件，请先核对原来的部署方式。
english.ExistingFolder=A folder already exists at the installation path. Setup will preserve its files. Check how it was originally deployed.
chinesesimplified.OfflineBundleCommitFailed=无法核实或切换内置离线组件，安装已停止。现有离线组件保持不变。请核对安装包后重试。
english.OfflineBundleCommitFailed=Setup could not verify or switch the bundled offline components. Setup has stopped and the existing offline components are unchanged. Check the installer and try again.

[Files]
#ifndef InstallerTestId
Source: "{#PayloadRoot}\NPDownloader.Core.dll"; DestDir: "{tmp}"; Flags: dontcopy
Source: "{#PayloadRoot}\NPDownloader.Worker.exe"; DestDir: "{tmp}"; Flags: dontcopy
#endif
Source: "{#PayloadRoot}\NPDownloader.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadRoot}\NPDownloader.Worker.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadRoot}\NPDownloader.exe"; DestDir: "{app}"; Flags: ignoreversion
#ifndef DownloaderUpgrade
Source: "{#PayloadRoot}\NPDownloader.Worker.exe.config"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#PayloadRoot}\NPDownloader.exe.config"; DestDir: "{app}"; Flags: onlyifdoesntexist
#endif

#ifdef OfflineCombo
Source: "{#PayloadRoot}\bundled\NPEduTools.npupdate.zip"; DestDir: "{app}\bundled.next"; Flags: ignoreversion nocompression
Source: "{#PayloadRoot}\bundled\NPEduConsole.zip"; DestDir: "{app}\bundled.next"; Flags: ignoreversion nocompression
Source: "{#PayloadRoot}\bundled\tools-release.json"; DestDir: "{app}\bundled.next"; Flags: ignoreversion
Source: "{#PayloadRoot}\bundled\console-release.json"; DestDir: "{app}\bundled.next"; Flags: ignoreversion
#ifdef ConsoleInstaller
Source: "{#PayloadRoot}\bundled\NPEduConsole-setup.exe"; DestDir: "{app}\bundled.next"; Flags: ignoreversion nocompression
Source: "{#PayloadRoot}\bundled\console-installer.json"; DestDir: "{app}\bundled.next"; Flags: ignoreversion
Source: "{#PayloadRoot}\bundled\console-installer.json.sig"; DestDir: "{app}\bundled.next"; Flags: ignoreversion
#endif
#endif

[InstallDelete]
#ifdef OfflineCombo
Type: filesandordirs; Name: "{app}\bundled.next"
#endif

[UninstallDelete]
#ifdef OfflineCombo
Type: filesandordirs; Name: "{app}\bundled.next"
Type: filesandordirs; Name: "{app}\bundled.prev"
#endif

[Icons]
#ifdef InstallerTestId
Name: "{#FixtureRoot}\StartMenu\NPDownloader"; Filename: "{app}\NPDownloader.exe"; WorkingDir: "{app}"
#else
Name: "{group}\NPDownloader"; Filename: "{app}\NPDownloader.exe"; WorkingDir: "{app}"
#endif

[Code]
const
  MissingFile = 2;
  MissingPath = 3;
  ReparseAttribute = $400;
  ReadAccess = $80000000;
  OpenExisting = 3;
  OpenAlways = 4;
  WriteAccess = $40000000;
  NormalAttribute = $80;
  CreateSubKeyAccess = $4;
  RegistryView64 = $100;
  UninstallParent = 'Software\Microsoft\Windows\CurrentVersion\Uninstall';
#ifdef InstallerTestId
  RegistrationRoot = HKEY_CURRENT_USER;
  UninstallKey = UninstallParent + '\{#ProductId}_is1';
#else
  RegistrationRoot = HKEY_LOCAL_MACHINE;
  UninstallKey = UninstallParent + '\{57A6ECBB-5785-4E4C-AA24-AE1FC884FD35}_is1';
#endif

var
  WorkerLock: THandle;
  UpdatingInstalledCopy: Boolean;

function NativeAttributes(const Name: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function OpenWorkerLock(const Name: String; Access, Shared: Cardinal; Security: NativeUInt;
  Mode, Flags: Cardinal; Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function ReleaseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function OpenRegistrationKey(Key: THandle; const SubKey: String; Options, Access: Cardinal; var Opened: THandle): Longint;
  external 'RegOpenKeyExW@advapi32.dll stdcall';
function CloseRegistrationKey(Key: THandle): Longint;
  external 'RegCloseKey@advapi32.dll stdcall';
function FlushRegistryKey(Key: THandle): Longint;
  external 'RegFlushKey@advapi32.dll stdcall';

function SafePath(Path: String; WantDirectory: Boolean; var Exists: Boolean): Boolean;
var Attributes: Cardinal;
    Error: Integer;
begin
  Result := False;
  Exists := False;
  Attributes := NativeAttributes('\\?\' + Path);
  if Attributes = $FFFFFFFF then begin
    Error := DLLGetLastError;
    if (Error <> MissingFile) and (Error <> MissingPath) then Exit;
  end else begin
    if ((Attributes and ReparseAttribute) <> 0) or
        (((Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) <> WantDirectory) then Exit;
    Exists := True;
  end;
  Result := True;
end;

function SafeParents(Path: String): Boolean;
var Parent: String;
    Exists: Boolean;
begin
  Result := False;
  while Path <> '' do begin
    if not SafePath(Path, True, Exists) then Exit;
    Parent := ExtractFileDir(Path);
    if (Parent = Path) or (Length(Path) <= 3) then Break;
    Path := Parent;
  end;
  Result := True;
end;

function ProcessProblem: String;
var Locator, Service, Processes: Variant;
    Query: String;
begin
  Result := '';
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('', 'root\CIMV2');
#ifdef InstallerTestId
    Query := 'SELECT ProcessId FROM Win32_Process WHERE Name = ''NPDownloader.UiFixture-{#InstallerTestId}.exe'' ' +
      'OR Name = ''NPDownloader.WorkerFixture-{#InstallerTestId}.exe''';
#else
    Query := 'SELECT ProcessId FROM Win32_Process WHERE Name = ''NPDownloader.exe'' OR Name = ''NPDownloader.Worker.exe''';
#endif
    Processes := Service.ExecQuery(Query);
    if Processes.Count <> 0 then
      Result := CustomMessage('ProcessRunning');
  except
    Log('NPDownloader process inspection failed: ' + GetExceptionMessage);
    Result := CustomMessage('ProcessUnknown');
  end;
end;

function PrepareUpgradeStateRoot(const Root: String): Boolean;
var Code: Integer;
begin
#ifdef InstallerTestId
  Result := DirExists(Root) or ForceDirectories(Root);
#else
  ExtractTemporaryFile('NPDownloader.Core.dll');
  ExtractTemporaryFile('NPDownloader.Worker.exe');
  Result := Exec(ExpandConstant('{tmp}\NPDownloader.Worker.exe'), '--prepare-downloader-upgrade',
    ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
#endif
end;

#include "NPDownloaderUpgrade.iss"

function StateProblem(Installing: Boolean): String;
var Root, Journal, LockPath: String;
    Exists: Boolean;
begin
  Result := CustomMessage('StateUnknown');
  Root := ExpandConstant('{#StatePath}');
  if not SafeParents(Root) then Exit;
  if Installing and UpdatingInstalledCopy and (WorkerLock = 0) and not PrepareUpgradeStateRoot(Root) then Exit;
  LockPath := Root + '\worker.lock';
  if not SafePath(LockPath, False, Exists) then Exit;
  if Installing and UpdatingInstalledCopy and (WorkerLock = 0) then begin
    WorkerLock := OpenWorkerLock('\\?\' + LockPath, ReadAccess or WriteAccess, 0, 0, OpenAlways, NormalAttribute, 0);
  end else
  if Exists and (WorkerLock = 0) then
    WorkerLock := OpenWorkerLock('\\?\' + LockPath, ReadAccess, 0, 0, OpenExisting, NormalAttribute, 0);
  if WorkerLock = THandle(-1) then begin
    WorkerLock := 0;
    Result := CustomMessage('WorkerLockBusy');
    Exit;
  end;
  Journal := Root + '\active.json';
  if not SafePath(Journal, False, Exists) then Exit;
  if Exists then begin
    Result := CustomMessage('ActiveUpdate');
    Exit;
  end;
  Result := '';
end;

function CanCreateRegistration: Boolean;
var KeyPath: String;
    Opened: THandle;
    Status: Longint;
begin
  Result := False;
  KeyPath := UninstallParent;
  { A fresh user profile may not have the Uninstall key yet. Check its nearest existing parent. }
  while KeyPath <> '' do begin
    Status := OpenRegistrationKey(RegistrationRoot, KeyPath, 0, CreateSubKeyAccess or RegistryView64, Opened);
    if Status = 0 then begin
      CloseRegistrationKey(Opened);
      Result := True;
      Exit;
    end;
    if (Status <> MissingFile) and (Status <> MissingPath) then begin
      Log('NPDownloader cannot open registration parent ' + KeyPath + ' for subkey creation (Win32 ' +
        IntToStr(Status) + ').');
      Exit;
    end;
    KeyPath := ExtractFileDir(KeyPath);
  end;
end;

function Preflight(Installing: Boolean): String;
var Actual, Expected: String;
    Exists: Boolean;
begin
  Actual := RemoveBackslashUnlessRoot(PathNormalizeSlashes(ExpandConstant('{app}')));
  Expected := ExpandConstant('{#InstallPath}');
  Result := FmtMessage(CustomMessage('FixedDirectory'), [Expected]);
  if CompareText(Actual, Expected) <> 0 then Exit;
  Result := CustomMessage('UnsafeDirectory');
  if not SafeParents(Expected) or not SafePath(Expected, True, Exists) then Exit;
  if Installing then begin
    UpdatingInstalledCopy := RegKeyExists(RegistrationRoot, UninstallKey);
#ifdef DownloaderUpgrade
    UpdatingInstalledCopy := True;
#endif
    if UpdatingInstalledCopy then begin
      Result := UpgradeProblem;
      if Result <> '' then Exit;
    end;
  end;
  Result := ProcessProblem;
  if Result <> '' then Exit;
  Result := StateProblem(Installing);
  if Result <> '' then Exit;
#ifndef DownloaderUpgrade
  if Installing and not UpdatingInstalledCopy then begin
    if Exists then
      Result := CustomMessage('ExistingFolder')
    else if not CanCreateRegistration then
      Result := CustomMessage('RegistrationUnavailable');
  end;
#endif
end;

#ifdef OfflineCombo
procedure CommitOfflineBundle;
var Code: Integer;
begin
  Code := -1;
  if not Exec(ExpandConstant('{app}\NPDownloader.Worker.exe'),
      '--commit-offline-bundle "' + ExpandConstant('{app}\bundled.next') + '" "' +
      ExpandConstant('{app}\bundled') + '"',
      ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then begin
    Log('NPDownloader offline bundle commit failed: ' + IntToStr(Code));
    RaiseException(CustomMessage('OfflineBundleCommitFailed'));
  end;
  Log('NPDownloader offline bundle committed.');
end;
#endif

procedure ReleaseWorkerLock;
begin
  if WorkerLock <> 0 then begin
    ReleaseHandle(WorkerLock);
    WorkerLock := 0;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := Preflight(True);
  if Result <> '' then begin
#ifdef DownloaderUpgrade
    MarkHandoff('BLOCKED');
#endif
    ReleaseWorkerLock;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var Problem: String;
begin
  if CurStep = ssInstall then begin
    Problem := Preflight(True);
    if Problem <> '' then begin
#ifdef DownloaderUpgrade
      MarkHandoff('BLOCKED');
#endif
      RaiseException(Problem);
    end;
    if UpdatingInstalledCopy then BeginUpgrade;
  end;
  if CurStep = ssPostInstall then begin
#ifdef OfflineCombo
    CommitOfflineBundle;
#endif
    if UpdatingInstalledCopy then VerifyFinishedUpgrade;
  end;
end;

function InitializeUninstall: Boolean;
var Problem: String;
begin
  Problem := Preflight(False);
  Result := Problem = '';
  if not Result then begin
    ReleaseWorkerLock;
    SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Problem: String;
begin
  if CurUninstallStep = usUninstall then begin
    Problem := Preflight(False);
    if Problem <> '' then RaiseException(Problem);
  end;
  if CurUninstallStep = usPostUninstall then ClearUpgradeRecordAfterUninstall;
end;

procedure DeinitializeSetup;
begin
#ifdef DownloaderUpgrade
  if HandoffPhase = 'READY' then MarkHandoff('ABORTED');
#endif
  ReleaseWorkerLock;
end;

procedure DeinitializeUninstall;
begin
  ReleaseWorkerLock;
end;
