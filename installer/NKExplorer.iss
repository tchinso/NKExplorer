; NKExplorer installer script for Inno Setup 6.
; The standalone executable is supplied by build/Publish.ps1, which passes the
; same verified single-file publish that also becomes dist\NKExplorer-Standalone.exe.

#define MyAppName "NKExplorer"
#define MyAppPublisher "NyanKatSoft"
#define MyAppExeName "NKExplorer.exe"

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

#ifndef SourceExe
  #error SourceExe must point at the published single-file executable.
#endif

[Setup]
AppId={{B4E1B7A4-2F8C-4E7B-9E1C-3C6F0D8A5B21}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppVerName={#MyAppName} {#AppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\NKExplorer
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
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

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "{#MyAppExeName}"; Flags: ignoreversion

#ifndef NoIcons
[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
#endif

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{#MyAppName} 실행"; Flags: nowait postinstall skipifsilent

; User settings live in the roaming profile and are never created, changed or
; removed by setup or by the uninstaller, so upgrades keep every preference.
