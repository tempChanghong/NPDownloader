var
  HandoffKey: String;
  HandoffPhase: String;
  HandoffLaunch: String;

function NativeOpenProcess(Access: Cardinal; Inherit: Boolean; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function NativeProcessTimes(Handle: THandle; var Created, Exited, Kernel, User: Int64): Boolean;
  external 'GetProcessTimes@kernel32.dll stdcall';
function NativeCurrentProcess: THandle;
  external 'GetCurrentProcess@kernel32.dll stdcall';
function NativeCurrentPid: Cardinal;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function NativeWait(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';

function HandoffWrite(const Name, Value: String): Boolean;
var Key: THandle;
    ActiveLaunch: String;
begin
  Result := True;
  if HandoffKey = '' then Exit;
  Result := False;
  if not RegQueryStringValue(RegistrationRoot, HandoffKey, 'Launch', ActiveLaunch) or
      (ActiveLaunch <> HandoffLaunch) or not RegWriteStringValue(RegistrationRoot, HandoffKey, Name, Value) then Exit;
  if OpenRegistrationKey(RegistrationRoot, HandoffKey, 0, RegistryView64 or $1, Key) <> 0 then Exit;
  try
    Result := FlushRegistryKey(Key) = 0;
  finally
    CloseRegistrationKey(Key);
  end;
end;

function MarkHandoff(const Phase: String): Boolean;
begin
  Result := HandoffWrite('Phase', Phase);
  if Result and (HandoffKey <> '') then begin
    HandoffPhase := Phase;
    Log('NPDownloader handoff: ' + Phase);
  end;
end;

function ReadHandoff: Boolean;
var Id, Launch, KeyName, Phase, Version, Target, Original, Digest, ResumeRecord, Last, SetupPath: String;
    I: Integer;
    Exists: Boolean;
begin
  Result := False;
  Id := ExpandConstant('{param:HANDOFF|}');
  if Id = '' then begin
    Result := True;
    Exit;
  end;
  if Length(Id) <> 32 then Exit;
  for I := 1 to 32 do
    if Pos(Id[I], '0123456789abcdef') = 0 then Exit;
  KeyName := UpgradeResultKey + '\Attempts\' + Id;
  HandoffLaunch := ExpandConstant('{param:LAUNCH|}');
  if (Length(HandoffLaunch) <> 32) or not RegQueryStringValue(RegistrationRoot, KeyName, 'Launch', Launch) or
      (Launch <> HandoffLaunch) or not RegQueryStringValue(RegistrationRoot, KeyName, 'Phase', Phase) or (Phase <> 'STARTING') or
      not RegQueryStringValue(RegistrationRoot, KeyName, 'Digest', Digest) or not ValidHash(Digest) or
      not RegQueryStringValue(RegistrationRoot, KeyName, 'Original', Original) or
      not RegQueryStringValue(RegistrationRoot, KeyName, 'Target', Target) or (Target <> '{#SetupVersion}') or
      not InstalledVersion(Version) then Exit;
  SetupPath := ExpandConstant('{#StatePath}') + '\SelfUpgrade\' + Id + '\upgrade.exe';
  if not SameText(ExpandConstant('{srcexe}'), SetupPath) or not SafeParents(ExtractFileDir(SetupPath)) or
      not SafePath(SetupPath, False, Exists) or not Exists or
      not SameText(GetSHA256OfFile(SetupPath), Digest) then Exit;
  if RegQueryStringValue(RegistrationRoot, KeyName, 'Record', ResumeRecord) then
    Result := ((Version = Original) or (Version = Target)) and
      RegQueryStringValue(RegistrationRoot, UpgradeResultKey, UpgradeResultValue, Last) and (Last = ResumeRecord)
  else
    Result := Version = Original;
  if Result then HandoffKey := KeyName;
end;

function HandoffProcess(const Prefix: String; AllowExited: Boolean; var Handle: THandle): Boolean;
var Pid, Stamp: String;
    Number: Integer;
    Created, Exited, Kernel, User: Int64;
begin
  Result := False;
  Handle := 0;
  if not RegQueryStringValue(RegistrationRoot, HandoffKey, Prefix + 'Pid', Pid) or
      not RegQueryStringValue(RegistrationRoot, HandoffKey, Prefix + 'Stamp', Stamp) then Exit;
  Number := StrToIntDef(Pid, 0);
  if (Number <= 0) or (StrToInt64Def(Stamp, 0) <= 0) then Exit;
  Handle := NativeOpenProcess($101000, False, Number);
  if Handle = 0 then begin
    Result := AllowExited and (DLLGetLastError = 87);
    Exit;
  end;
  Result := NativeProcessTimes(Handle, Created, Exited, Kernel, User) and (IntToStr(Created) = Stamp);
  if not Result then begin
    ReleaseHandle(Handle);
    Handle := 0;
    { A recycled helper PID is unrelated. A recycled App PID must never be accepted. }
    Result := AllowExited;
  end;
end;

function WaitForHandoff: Boolean;
var App, Worker: THandle;
    Created, Exited, Kernel, User: Int64;
begin
  Result := False;
  App := 0;
  Worker := 0;
  try
    if not HandoffProcess('App', False, App) or not HandoffProcess('Worker', True, Worker) then Exit;
    if (NativeWait(App, 0) <> 258) or
        not NativeProcessTimes(NativeCurrentProcess, Created, Exited, Kernel, User) or
        not HandoffWrite('SetupPid', IntToStr(NativeCurrentPid)) or not HandoffWrite('SetupStamp', IntToStr(Created)) or
        not MarkHandoff('READY') then Exit;
    if NativeWait(App, 25000) <> 0 then Exit;
    if (Worker <> 0) and (NativeWait(Worker, 5000) <> 0) then Exit;
    Result := True;
  finally
    if App <> 0 then ReleaseHandle(App);
    if Worker <> 0 then ReleaseHandle(Worker);
  end;
end;
