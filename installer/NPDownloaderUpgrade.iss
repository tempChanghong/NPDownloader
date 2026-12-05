const
  UpgradeResultValue = 'LastAttempt';
  NoUpgrade = 0;
  UpgradeApplied = 1;
  UpgradeOriginalIntact = 2;
  UpgradeUncertain = 3;
#ifdef InstallerTestId
  UpgradeResultKey = 'Software\NPDownloader-UpgradeFixtures\{#InstallerTestId}';
#else
  UpgradeResultKey = 'Software\NovarkPower\NPDownloader\SelfUpgrade';
#endif

var
  ApprovedUpgradeRecord: String;

function FlushUpgradeKey: Boolean;
var Key: THandle;
begin
  Result := False;
  if OpenRegistrationKey(RegistrationRoot, UpgradeResultKey, 0, RegistryView64 or $1, Key) <> 0 then Exit;
  try
    Result := FlushRegistryKey(Key) = 0;
  finally
    CloseRegistrationKey(Key);
  end;
end;

function VersionValid(const Value: String; var Packed: Int64): Boolean;
begin
  Result := StrToVersion(Value, Packed) and (VersionToStr(Packed) = Value);
end;

function ValidHash(const Value: String): Boolean;
var I: Integer;
begin
  Result := False;
  if Length(Value) <> 64 then Exit;
  for I := 1 to 64 do
    if Pos(Value[I], '0123456789abcdefABCDEF') = 0 then Exit;
  Result := True;
end;

function ReadUpgradeRecord(var RecordFields: TArrayOfString): Boolean;
var Value: String;
    I: Integer;
    Source, Target: Int64;
begin
  Result := False;
  if not RegQueryStringValue(RegistrationRoot, UpgradeResultKey, UpgradeResultValue, Value) or
      (Length(Value) > 512) then Exit;
  RecordFields := StringSplit(Value, ['|'], stAll);
  if (GetArrayLength(RecordFields) <> 9) or (RecordFields[0] <> '1') then Exit;
  if not VersionValid(RecordFields[1], Source) or not VersionValid(RecordFields[2], Target) or
      (ComparePackedVersion(Source, Target) >= 0) then Exit;
  for I := 3 to 8 do
    if not ValidHash(RecordFields[I]) then Exit;
  Result := True;
end;

function InstalledVersion(var Version: String): Boolean;
var Root, Location, Uninstaller: String;
    Packed: Int64;
    Exists: Boolean;
begin
  Result := False;
  Root := ExpandConstant('{#InstallPath}');
  if not SafeParents(Root) or not SafePath(Root, True, Exists) or not Exists then Exit;
  if not RegQueryStringValue(RegistrationRoot, UninstallKey, 'InstallLocation', Location) or
      not SameText(RemoveBackslashUnlessRoot(Location), Root) then Exit;
  if not RegQueryStringValue(RegistrationRoot, UninstallKey, 'UninstallString', Uninstaller) then Exit;
  Uninstaller := RemoveQuotes(Uninstaller);
  if not SameText(ExtractFileDir(Uninstaller), Root) or
      not WildcardMatch(ExtractFileName(Uninstaller), 'unins???.exe') or
      not SafePath(Uninstaller, False, Exists) or not Exists or
      not SafePath(ChangeFileExt(Uninstaller, '.dat'), False, Exists) or not Exists then Exit;
  Result := RegQueryStringValue(RegistrationRoot, UninstallKey, 'DisplayVersion', Version) and
    VersionValid(Version, Packed);
end;

function FileHashAtInstall(const Name: String): String;
var Path: String;
    Exists: Boolean;
begin
  Result := '';
  Path := ExpandConstant('{#InstallPath}') + '\' + Name;
  if not SafePath(Path, False, Exists) or not Exists then Exit;
  try
    Result := GetSHA256OfFile(Path);
  except
    Log('Upgrade could not read installed component ' + Name);
  end;
end;

function ReadInstalledPayload(var Hashes: TArrayOfString): Boolean;
var I: Integer;
begin
  SetArrayLength(Hashes, 3);
  Hashes[0] := FileHashAtInstall('NPDownloader.exe');
  Hashes[1] := FileHashAtInstall('NPDownloader.Worker.exe');
  Hashes[2] := FileHashAtInstall('NPDownloader.Core.dll');
  Result := False;
  for I := 0 to 2 do
    if not ValidHash(Hashes[I]) then Exit;
  Result := True;
end;

function MatchesPayload(const Hashes, Fields: TArrayOfString; Offset: Integer): Boolean;
begin
  Result := SameText(Hashes[0], Fields[Offset]) and SameText(Hashes[1], Fields[Offset + 1]) and
    SameText(Hashes[2], Fields[Offset + 2]);
end;

function MatchesUpgrade(const Fields: TArrayOfString): Boolean;
begin
  Result := (Fields[2] = '{#SetupVersion}') and
    SameText(Fields[6], '{#UpgradeUiHash}') and SameText(Fields[7], '{#UpgradeWorkerHash}') and
    SameText(Fields[8], '{#UpgradeCoreHash}');
end;

function UpgradeResult(const Fields: TArrayOfString): Integer;
var Version: String;
    Hashes: TArrayOfString;
begin
  Result := UpgradeUncertain;
  if not InstalledVersion(Version) or not ReadInstalledPayload(Hashes) then Exit;
  if (Version = Fields[2]) and MatchesPayload(Hashes, Fields, 6) then
    Result := UpgradeApplied
  else if (Version = Fields[1]) and MatchesPayload(Hashes, Fields, 3) then
    Result := UpgradeOriginalIntact;
end;

function ResultMessage(Outcome: Integer): String;
begin
  if Outcome = UpgradeApplied then begin
    Log('NPDownloader self-upgrade: APPLIED');
    Result := CustomMessage('UpgradeApplied');
  end else if Outcome = UpgradeOriginalIntact then begin
    Log('NPDownloader self-upgrade: ORIGINAL_INTACT');
    Result := CustomMessage('UpgradeOriginalIntact');
  end else if Outcome = NoUpgrade then begin
    Log('NPDownloader self-upgrade: NO_RECORD');
    Result := CustomMessage('UpgradeNoRecord');
  end else begin
    Log('NPDownloader self-upgrade: NEEDS_REVIEW');
    Result := CustomMessage('UpgradeUncertain');
  end;
end;

function CanResumeUpgrade(const Fields: TArrayOfString): Boolean;
var I: Integer;
    Version: String;
    Hashes: TArrayOfString;
begin
  Result := False;
  if not MatchesUpgrade(Fields) or not InstalledVersion(Version) or
      ((Version <> Fields[1]) and (Version <> Fields[2])) or not ReadInstalledPayload(Hashes) then Exit;
  for I := 0 to 2 do
    if not SameText(Hashes[I], Fields[I + 3]) and not SameText(Hashes[I], Fields[I + 6]) then Exit;
  Result := True;
end;

#include "NPDownloaderUpgradeHandoff.iss"

function ReviewOrPrepareUpgrade: Boolean;
var Fields: TArrayOfString;
    HasRecord, Readable, VerifyOnly: Boolean;
    Outcome: Integer;
    Message: String;
begin
  Result := True;
  VerifyOnly := ExpandConstant('{param:VERIFYUPGRADE|0}') = '1';
  HasRecord := RegValueExists(RegistrationRoot, UpgradeResultKey, UpgradeResultValue);
  if not HasRecord and not VerifyOnly then Exit;
  Result := False;
  Readable := HasRecord and ReadUpgradeRecord(Fields);
  Outcome := NoUpgrade;
  if HasRecord then begin
    if Readable then Outcome := UpgradeResult(Fields)
    else Outcome := UpgradeUncertain;
  end;
  if not VerifyOnly and Readable and not MatchesUpgrade(Fields) and (Outcome <> UpgradeUncertain) then begin
    Result := True;
    Exit;
  end;
  Message := ResultMessage(Outcome);
  if Readable then Message := FmtMessage(
    CustomMessage('UpgradeSummary'), [Fields[1], Fields[2], Message]);
  if not VerifyOnly and Readable and (Outcome <> UpgradeApplied) and CanResumeUpgrade(Fields) then begin
    Result := (HandoffKey <> '') or (ExpandConstant('{param:CONTINUEUPGRADE|0}') = '1');
    if not Result then
      Result := SuppressibleMsgBox(Message + #13#10#13#10 + CustomMessage('UpgradeResume'),
        mbConfirmation, MB_YESNO, IDNO) = IDYES;
    if Result then ApprovedUpgradeRecord := StringJoin('|', Fields);
  end else
    SuppressibleMsgBox(Message, mbInformation, MB_OK, IDOK);
end;

function InitializeSetup: Boolean;
begin
#ifdef DownloaderUpgrade
  Result := ReadHandoff and ReviewOrPrepareUpgrade;
  if HandoffKey = '' then Exit;
  if Result then Result := WaitForHandoff;
  if not Result then MarkHandoff('ABORTED');
#else
  Result := ReviewOrPrepareUpgrade;
#endif
end;

function UpgradeProblem: String;
var Version, FileVersion: String;
    Installed, Target: Int64;
    Fields, Hashes: TArrayOfString;
    Exists: Boolean;
    Root: String;
begin
  Result := CustomMessage('UpgradeBaseline');
  Root := ExpandConstant('{#InstallPath}');
  if not InstalledVersion(Version) or not ReadInstalledPayload(Hashes) or
      not SafePath(Root + '\NPDownloader.exe.config', False, Exists) or not Exists or
      not SafePath(Root + '\NPDownloader.Worker.exe.config', False, Exists) or not Exists then Exit;
  if RegValueExists(RegistrationRoot, UpgradeResultKey, UpgradeResultValue) then begin
    if not ReadUpgradeRecord(Fields) then Exit;
    if (ApprovedUpgradeRecord <> '') and (ApprovedUpgradeRecord = StringJoin('|', Fields)) and CanResumeUpgrade(Fields) then begin
      Result := '';
      Exit;
    end;
    if UpgradeResult(Fields) = UpgradeUncertain then Exit;
  end;
  if not GetVersionNumbersString(Root + '\NPDownloader.exe', FileVersion) or (FileVersion <> Version) then Exit;
  Result := CustomMessage('UpgradeNewerOnly');
  if not VersionValid(Version, Installed) or not VersionValid('{#SetupVersion}', Target) or
      (ComparePackedVersion(Installed, Target) >= 0) then Exit;
  Result := '';
end;

procedure BeginUpgrade;
var Version: String;
    Hashes, Fields: TArrayOfString;
begin
  if ApprovedUpgradeRecord <> '' then begin
    if not ReadUpgradeRecord(Fields) or (ApprovedUpgradeRecord <> StringJoin('|', Fields)) or
        not CanResumeUpgrade(Fields) then
      RaiseException(CustomMessage('UpgradeBaseline'));
    if not MarkHandoff('APPLYING') then RaiseException(CustomMessage('UpgradeRecordUnavailable'));
    Log('NPDownloader self-upgrade: RESUMING_ORIGINAL');
    Exit;
  end;
  if not InstalledVersion(Version) or not ReadInstalledPayload(Hashes) or
      not RegWriteStringValue(RegistrationRoot, UpgradeResultKey, UpgradeResultValue,
        '1|' + Version + '|{#SetupVersion}|' + StringJoin('|', Hashes) +
        '|{#UpgradeUiHash}|{#UpgradeWorkerHash}|{#UpgradeCoreHash}') or not FlushUpgradeKey then
    RaiseException(CustomMessage('UpgradeRecordUnavailable'));
  if (HandoffKey <> '') and (
      not ReadUpgradeRecord(Fields) or not HandoffWrite('Record', StringJoin('|', Fields)) or not MarkHandoff('APPLYING')) then
    RaiseException(CustomMessage('UpgradeRecordUnavailable'));
  Log('NPDownloader self-upgrade: RECORDED');
#ifdef UpgradeInterruptFixture
  Sleep(30000);
#endif
end;

procedure VerifyFinishedUpgrade;
var Fields: TArrayOfString;
begin
  if not ReadUpgradeRecord(Fields) or not MatchesUpgrade(Fields) or
      (UpgradeResult(Fields) <> UpgradeApplied) then
    RaiseException(ResultMessage(UpgradeUncertain));
  if not MarkHandoff('APPLIED') then RaiseException(CustomMessage('UpgradeRecordUnavailable'));
  ResultMessage(UpgradeApplied);
end;

procedure ClearUpgradeRecordAfterUninstall;
begin
  if not FileExists(ExpandConstant('{#InstallPath}\NPDownloader.exe')) then begin
    RegDeleteValue(RegistrationRoot, UpgradeResultKey, UpgradeResultValue);
    RegDeleteKeyIfEmpty(RegistrationRoot, UpgradeResultKey);
  end;
end;
