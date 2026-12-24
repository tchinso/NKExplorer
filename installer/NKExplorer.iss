; NKExplorer installer script for Inno Setup 6.
; Setup requests administrator rights at launch (PrivilegesRequired=admin), then
; asks whether to install for all users (Program Files) or only the current user
; (%LOCALAPPDATA%\Programs). The current-user choice re-launches this same Setup
; under the original, non-elevated token with a private marker and installs only
; through that child process; the elevated parent changes nothing on disk.

#define MyAppName "NKExplorer"
#define MyAppPublisher "NyanKatSoft"
#define MyAppExeName "NKExplorer.exe"

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

#ifndef SourceDir
  #error SourceDir must point at the folder-based installed publish.
#endif

[Setup]
AppId={{B4E1B7A4-2F8C-4E7B-9E1C-3C6F0D8A5B21}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppVerName={#MyAppName} {#AppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#AppVersion}
DefaultDirName={code:GetDefaultDirName}
UsePreviousAppDir=no
DisableDirPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
UsePreviousPrivileges=no
#ifdef NoUninstall
Uninstallable=no
#else
Uninstallable=IsUninstallable
CreateUninstallRegKey=ShouldCreateUninstallRegKey
#endif
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename=NKExplorer-Setup
SetupIconFile=..\Assets\NKExplorer.ico
#ifndef NoUninstall
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
#endif
AllowNoIcons=yes

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "바탕 화면에 바로 가기 만들기"; GroupDescription: "추가 바로 가기:"; Flags: unchecked; Check: ShouldInstallHere

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion; Check: ShouldInstallHere

[Registry]
Root: HKA; Subkey: "Software\NyanKatSoft\NKExplorer"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue; Check: ShouldInstallHere

#ifndef NoIcons
[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Check: ShouldInstallHere
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; Check: ShouldInstallHere
#endif

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{#MyAppName} 실행"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: ShouldInstallHere

[Code]
var
  DelegateToOriginalUser: Boolean;
  DelegatedChild: Boolean;
  DelegateExecuted: Boolean;
  DelegateExitCode: Integer;
  ChildValidationFailed: Boolean;

function ShouldInstallHere: Boolean;
begin
  Result := not DelegateToOriginalUser;
end;

function IsUninstallable: Boolean;
begin
  Result := not DelegateToOriginalUser;
end;

function ShouldCreateUninstallRegKey: Boolean;
begin
  Result := not DelegateToOriginalUser;
end;

function GetFileAttributesW(lpFileName: string): Cardinal;
external 'GetFileAttributesW@kernel32.dll stdcall';

function IsReparsePoint(Path: string): Boolean;
var
  Attributes: Cardinal;
begin
  Attributes := GetFileAttributesW(Path);
  Result := (Attributes <> $FFFFFFFF) and ((Attributes and $400) <> 0);
end;

function TrimTrailingSlash(Path: string): string;
begin
  Result := Path;
  while (Length(Result) > 3) and (Result[Length(Result)] = '\') do
    Delete(Result, Length(Result), 1);
end;

function NormalizePath(Path: string): string;
begin
  Result := Lowercase(TrimTrailingSlash(Path));
end;

{ Refuse an existing all-users target whose ACL grants Users, Everyone or
  Authenticated Users write access. icacls output is read from a temporary file. }
function HasUnsafeWriteAcl(Path: string): Boolean;
var
  TempFile: string;
  ResultCode: Integer;
  Lines: TArrayOfString;
  Line: string;
  I: Integer;
begin
  Result := False;
  if not DirExists(Path) then Exit;
  TempFile := ExpandConstant('{tmp}\nkexplorer-icacls.txt');
  if FileExists(TempFile) then DeleteFile(TempFile);
  if not Exec(ExpandConstant('{sys}\cmd.exe'), '/c icacls "' + Path + '" > "' + TempFile + '" 2>&1',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := True;
    Exit;
  end;
  if not LoadStringsFromFile(TempFile, Lines) then
  begin
    Result := True;
    Exit;
  end;
  DeleteFile(TempFile);
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Lowercase(Lines[I]);
    if (Pos('users:', Line) > 0) or (Pos('everyone:', Line) > 0) or (Pos('authenticated users:', Line) > 0) then
    begin
      if (Pos('(f)', Line) > 0) or (Pos('(m)', Line) > 0) or (Pos('(w)', Line) > 0) or
         (Pos('(f,', Line) > 0) or (Pos('(m,', Line) > 0) or (Pos('(w,', Line) > 0) then
        Result := True;
    end;
  end;
end;

function ExpectedInstallPath: string;
begin
  if DelegateToOriginalUser then
    Result := ExpandConstant('{tmp}\NKExplorer-delegate')
  else
    Result := ExpandConstant('{autopf}\NKExplorer');
end;

function GetDefaultDirName(Param: String): String;
begin
  Result := ExpectedInstallPath;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: string;
  Expected: string;
begin
  Result := '';
  NeedsRestart := False;
  Target := NormalizePath(ExpandConstant('{app}'));
  Expected := NormalizePath(ExpectedInstallPath);
  if Target <> Expected then
  begin
    Result := 'NKExplorer는 지정된 설치 경로에만 설치할 수 있습니다: ' + ExpectedInstallPath;
    Exit;
  end;
  if IsReparsePoint(ExpandConstant('{app}')) then
  begin
    Result := '설치 대상이 재분석 지점(심볼릭 링크/정션)이어서 안전하게 설치할 수 없습니다.';
    Exit;
  end;
  if IsAdminInstallMode and (not DelegateToOriginalUser) and HasUnsafeWriteAcl(ExpandConstant('{app}')) then
  begin
    Result := '전체 사용자 설치 폴더에 일반 사용자 쓰기 권한이 있어 안전하게 설치할 수 없습니다.';
    Exit;
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := DelegateToOriginalUser;
end;

function IsInternalUserInstall: Boolean;
begin
  Result := CompareText(ExpandConstant('{param:NKUSERINSTALL|}'), '1') = 0;
end;

function InitializeSetup: Boolean;
var
  Choice: Integer;
  Labels: TArrayOfString;
begin
  Result := False;
  DelegateToOriginalUser := False;
  DelegateExecuted := False;
  DelegateExitCode := 0;
  ChildValidationFailed := False;
  DelegatedChild := IsInternalUserInstall;

  if DelegatedChild then
  begin
    { The delegated child is always started by the elevated parent with the
      original, non-elevated token. Direct /CURRENTUSER invocations without the
      private marker never reach this branch and are rejected below. }
    if IsAdmin then
    begin
      ChildValidationFailed := True;
      MsgBox('현재 사용자 설치는 관리자 권한 없이 원래 사용자 계정으로 실행해야 합니다.' + #13#10 +
        'Setup을 일반 권한으로 다시 실행한 뒤 선택해 주세요.', mbError, MB_OK);
      Exit;
    end;
    if IsAdminInstallMode then
    begin
      ChildValidationFailed := True;
      MsgBox('현재 사용자 설치가 관리자 설치 모드로 시작되었습니다. Setup을 일반 권한으로 다시 실행해 주세요.', mbError, MB_OK);
      Exit;
    end;
    Result := True;
    Exit;
  end;

  if not IsAdmin then
  begin
    MsgBox('NKExplorer Setup은 관리자 권한이 필요합니다.' + #13#10 +
      'Setup을 다시 실행하여 Windows 권한 요청을 승인해 주세요.', mbError, MB_OK);
    Exit;
  end;
  if not IsAdminInstallMode then
  begin
    MsgBox('NKExplorer Setup이 관리자 설치 모드로 시작되지 않았습니다.' + #13#10 +
      'Setup을 다시 실행하여 Windows 권한 요청을 승인해 주세요.', mbError, MB_OK);
    Exit;
  end;

  if WizardSilent then
  begin
    { Unattended installs keep the previous all-users behaviour. }
    Result := True;
    Exit;
  end;

  SetArrayLength(Labels, 3);
  Labels[0] := '모든 사용자를 대상으로 설치';
  Labels[1] := '현재 사용자만 설치';
  Labels[2] := '취소';
  Choice := TaskDialogMsgBox('NKExplorer 설치 범위', '설치 범위를 선택해 주세요.',
    mbInformation, MB_YESNOCANCEL, Labels, IDYES);
  if Choice = IDYES then
  begin
    Result := True;
    Exit;
  end;
  if Choice = IDNO then
  begin
    DelegateToOriginalUser := True;
    Result := True;
    Exit;
  end;
  Result := False;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and DelegateToOriginalUser and (not DelegateExecuted) then
  begin
    DelegateExecuted := True;
    if not ExecAsOriginalUser(ExpandConstant('{srcexe}'), '/CURRENTUSER /NKUSERINSTALL=1', '',
        SW_SHOWNORMAL, ewWaitUntilTerminated, DelegateExitCode) then
    begin
      DelegateExitCode := -1;
      MsgBox('현재 사용자 설치를 시작할 수 없습니다.' + #13#10 +
        'Setup을 일반 권한으로 다시 실행한 뒤 현재 사용자만 설치를 선택해 주세요.', mbError, MB_OK);
    end
    else if DelegateExitCode <> 0 then
    begin
      if DelegateExitCode = 5 then
        MsgBox('현재 사용자 설치는 Setup을 일반 권한으로 다시 실행한 뒤 선택해야 합니다.' + #13#10 +
          '관리자 권한으로 직접 실행한 Setup에서는 현재 사용자 프로필에 설치하지 않았습니다.', mbError, MB_OK)
      else
        MsgBox('현재 사용자 설치가 완료되지 않았습니다. 종료 코드: ' + IntToStr(DelegateExitCode), mbError, MB_OK);
    end;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if ChildValidationFailed then
    Result := 5
  else if DelegateToOriginalUser and ((not DelegateExecuted) or (DelegateExitCode <> 0)) then
    Result := DelegateExitCode
  else
    Result := 0;
end;
