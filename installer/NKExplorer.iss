; NKExplorer installer script for Inno Setup 6.
; SourceDir is supplied by build/Publish.ps1 and points at a folder-based,
; self-contained publish. Setup always runs elevated, installs only to the
; admin-protected Program Files\NKExplorer folder, and optionally registers the
; per-user elevated Task Scheduler task and the desktop shortcut created by Setup.

#define MyAppName "NKExplorer"
#define MyAppPublisher "NyanKatSoft"
#define MyAppExeName "NKExplorer.exe"

#ifndef AppVersion
  #define AppVersion "1.2.0"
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
DefaultDirName={autopf}\NKExplorer
UsePreviousAppDir=no
DisableDirPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename=NKExplorer-Setup
#ifdef NoUninstall
Uninstallable=no
#else
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
#endif
AllowNoIcons=yes

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "바탕 화면에 바로 가기 만들기"; GroupDescription: "추가 바로 가기:"; Flags: unchecked
#ifndef NoIcons
Name: "admintask"; Description: "관리자 실행 작업 등록 및 바탕 화면 바로가기 만들기"; GroupDescription: "관리자 실행:"; Flags: unchecked
#endif

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Registry]
Root: HKLM64; Subkey: "Software\NyanKatSoft\NKExplorer"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletevalue
Root: HKLM64; Subkey: "Software\NyanKatSoft\NKExplorer\Tasks"; Flags: uninsdeletekeyifempty

#ifndef NoIcons
[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
#endif

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{#MyAppName} 실행"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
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

{ Refuse an existing target whose ACL grants Users, Everyone or Authenticated
  Users write access. icacls output is read from a temporary file. }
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
         (Pos('(f,', Line) > 0) or (Pos('(m,', Line) > 0) or (Pos('(w,', Line) > 0) or
         (Pos('(d,', Line) > 0) or (Pos('(gw', Line) > 0) then
        Result := True;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: string;
  Expected: string;
begin
  Result := '';
  NeedsRestart := False;
  Target := NormalizePath(ExpandConstant('{app}'));
  Expected := NormalizePath(ExpandConstant('{autopf}\NKExplorer'));
  if Target <> Expected then
  begin
    Result := 'NKExplorer는 ' + ExpandConstant('{autopf}\NKExplorer') +
      ' 에만 설치할 수 있습니다. 다른 설치 폴더는 지원하지 않습니다.';
    Exit;
  end;
  if IsReparsePoint(ExpandConstant('{app}')) or HasUnsafeWriteAcl(ExpandConstant('{app}')) then
  begin
    Result := '설치 폴더에 재분석 지점이나 일반 사용자 쓰기 권한이 있어 안전하게 설치할 수 없습니다.';
    Exit;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
#ifndef NoIcons
    if WizardIsTaskSelected('admintask') then
    begin
      if (not Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--nk-register-admin-task',
          ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
      begin
        if ResultCode = 7 then
          MsgBox('NKExplorer 관리자 작업을 등록하지 않았습니다.' + #13#10 +
            '다른 관리자 계정으로 설치했거나 대화형 세션이 아니어서 현재 로그인 사용자의 작업을 만들 수 없습니다. 일반 설치는 완료되었습니다.',
            mbError, MB_OK)
        else if ResultCode = 5 then
          MsgBox('같은 이름의 다른 예약 작업이 있어 NKExplorer 관리자 작업을 등록하지 않았습니다. 일반 설치는 완료되었습니다.',
            mbError, MB_OK)
        else
          MsgBox('NKExplorer 관리자 작업을 등록하지 못했습니다(코드 ' + IntToStr(ResultCode) + '). 일반 설치는 완료되었습니다.',
            mbError, MB_OK);
      end
      else
      begin
        if (not ExecAsOriginalUser(ExpandConstant('{app}\{#MyAppExeName}'), '--nk-create-admin-shortcut',
            ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
          MsgBox('관리자 실행 작업은 등록되었지만 바탕 화면 바로가기를 만들지 못했습니다.' + #13#10 +
            'NKExplorer 설정의 관리자 바로가기 만들기에서 다시 만들 수 있습니다.', mbError, MB_OK);
      end;
    end;
#endif
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    { Remove only this product's verified task and the current user's verified
      shortcut. User settings and recent history are never touched. }
    Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--nk-unregister-admin-tasks',
      ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);
    if ResultCode <> 0 then
      Log('NKExplorer administrator task cleanup returned code ' + IntToStr(ResultCode));
  end;
end;
