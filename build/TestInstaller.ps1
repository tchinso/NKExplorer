$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$iss = Join-Path $root 'installer\NKExplorer.iss'
$text = Get-Content -LiteralPath $iss -Raw
function Require([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }

Require ($text -match '(?m)^PrivilegesRequired=admin\s*$') 'PrivilegesRequired must be admin.'
Require ($text -match '(?m)^PrivilegesRequiredOverridesAllowed=commandline\s*$') 'Command-line overrides must be allowed for the delegated /CURRENTUSER child.'
Require ($text -match '(?m)^UsePreviousPrivileges=no\s*$') 'UsePreviousPrivileges must be no.'
Require ($text -match '(?m)^UsePreviousAppDir=no\s*$') 'UsePreviousAppDir must be no.'
Require ($text -match '(?m)^DefaultDirName=\{code:GetDefaultDirName\}\s*$') 'DefaultDirName must use the per-mode path function.'
Require ($text -match '(?m)^Uninstallable=IsUninstallable\s*$') 'Uninstallable must be a scripted boolean for the delegating parent.'
Require ($text -match '(?m)^CreateUninstallRegKey=ShouldCreateUninstallRegKey\s*$') 'CreateUninstallRegKey must be a scripted boolean for the delegating parent.'
Require ($text -match '(?m)^AppId=\{\{B4E1B7A4-2F8C-4E7B-9E1C-3C6F0D8A5B21\}') 'The product AppId changed.'
Require ($text -match '(?m)^Name: "desktopicon"') 'The optional desktop icon task must remain.'
Require ($text -match 'ExecAsOriginalUser\(ExpandConstant\(''\{srcexe\}''\), ''/CURRENTUSER /NKUSERINSTALL=1''') 'The parent must delegate to the same Setup under the original token.'
Require ($text -match 'if IsAdmin then') 'The delegated child must reject an elevated token.'
Require ($text -match 'if IsAdminInstallMode then') 'The delegated child must reject admin install mode.'
function Get-Section([string]$name) {
    $match = [regex]::Match($text, '(?ms)^\[' + [regex]::Escape($name) + '\]\r?\n(.*?)(?=^\[|\z)')
    if (-not $match.Success) { throw "Section [$name] was not found." }
    return $match.Groups[1].Value
}
foreach ($section in 'Files', 'Registry', 'Icons', 'Run') {
    $body = Get-Section $section
    $active = @($body -split "\r?\n" | Where-Object {
        $entry = $_.Trim()
        $entry.Length -gt 0 -and -not $entry.StartsWith(';') -and -not $entry.StartsWith('#')
    })
    Require ($active.Count -gt 0) "The [$section] section has no active product entry."
    foreach ($entry in $active) {
        Require ($entry -match 'Check: ShouldInstallHere') "An active [$section] entry does not skip the delegating parent: $entry"
    }
}
Require ((Get-Section 'Tasks') -match 'Name: "desktopicon"[^\r\n]*Check: ShouldInstallHere') 'The desktop icon task must be skipped in the delegating parent.'
Require ($text -match '(?m)^Root: HKA; Subkey: "Software\\NyanKatSoft\\NKExplorer";') 'The InstallPath registry entry must use the mode-aware HKA root.'
Require ($text -notmatch '(?m)^Root: HKLM64;') 'An HKLM64 root would break non-elevated current-user installs.'
Require ($text -match 'function PrepareToInstall') 'PrepareToInstall path validation was not restored.'
Require ($text -match 'if Target <> Expected then') 'The exact expected install path check is missing.'
Require ($text -match 'IsReparsePoint\(ExpandConstant\(''\{app\}''\)\)') 'The reparse-point target check is missing.'
Require ($text -match 'IsAdminInstallMode and \(not DelegateToOriginalUser\) and HasUnsafeWriteAcl') 'The protected all-users ACL check is missing.'
Require ($text -match 'function ShouldSkipPage') 'The delegating parent must skip regular wizard pages.'
Require ($text -match 'if not IsAdmin then') 'Normal Setup must verify the elevated token.'
Require ($text -match 'if not IsAdminInstallMode then') 'Normal Setup must verify admin install mode.'
Require ($text -notmatch 'WizardForm\.Visible := False') 'Hiding the wizard alone must not replace skipping pages.'
Require ($text -match 'Result := DelegateExitCode') 'The child exit code must be preserved.'
foreach ($retired in 'admintask', 'nk-register-admin-task', 'nk-unregister-admin-tasks', 'nk-create-admin-shortcut', 'nk-run-admin-task', 'nk-scheduled-admin', '작업 스케줄러', 'Task Scheduler') {
    Require ($text.IndexOf($retired, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) "Retired task registration text remains: $retired"
}
Require ($text -match '#ifndef NoIcons') 'The NoIcons compile option must remain supported.'
Require ($text -match '#ifdef NoUninstall') 'The NoUninstall compile option must remain supported.'
Require ($text -match 'SetupIconFile=\.\.\\Assets\\NKExplorer\.ico') 'SetupIconFile must point to the generated icon.'

$ico = Join-Path $root 'Assets\NKExplorer.ico'
Require (Test-Path -LiteralPath $ico) 'Assets\NKExplorer.ico is missing.'
$bytes = [System.IO.File]::ReadAllBytes($ico)
Require ($bytes[0] -eq 0 -and $bytes[1] -eq 0 -and $bytes[2] -eq 1 -and $bytes[3] -eq 0) 'ICO header is invalid.'
$frames = [int]$bytes[4] + 256 * [int]$bytes[5]
Require ($frames -eq 10) "ICO frame count is $frames instead of 10."

$publish = Join-Path $root 'build\Publish.ps1'
$publishText = Get-Content -LiteralPath $publish -Raw
foreach ($retired in 'Task Scheduler', 'scheduled administrator task', '작업 스케줄러', 'TaskScheduler') {
    if ($retired -eq 'TaskScheduler') { continue }
    Require ($publishText.IndexOf($retired, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) "Publish script still mentions retired task registration: $retired"
}
Require ($publishText -match 'PublishSingleFile=false') 'The folder-based installed publish is missing.'
Require ($publishText -match '/DSourceDir=') 'ISCC must receive SourceDir.'
Require (Test-Path -LiteralPath (Join-Path $root 'Assets\NKExplorer.ico')) 'The generated application icon is missing.'

# Compile the real script against the newest staged installed publish without running it.
$iscc = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
if (-not (Test-Path -LiteralPath $iscc)) { $iscc = (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe') }
Require (Test-Path -LiteralPath $iscc) 'ISCC.exe was not found.'
$stage = Get-ChildItem -LiteralPath (Join-Path $root 'artifacts') -Directory -Filter 'publish-*' |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'installed\NKExplorer.exe') } |
    Sort-Object Name -Descending | Select-Object -First 1
if (-not $stage) { throw 'No staged installed publish was found for a compile check.' }
$output = Join-Path $root '.tools\buildtemp\installer-test'
New-Item -ItemType Directory -Force -Path $output | Out-Null
& $iscc "/DSourceDir=$(Join-Path $stage.FullName 'installed')" '/DAppVersion=1.1.0' "/O$output" '/FNKExplorer-Setup-Check' $iss *> (Join-Path $output 'iscc.log')
if ($LASTEXITCODE -ne 0) { throw "ISCC check compile failed: $LASTEXITCODE" }
Require (Test-Path -LiteralPath (Join-Path $output 'NKExplorer-Setup-Check.exe')) 'ISCC did not produce the check setup exe.'
'Installer static checks and ISCC compile passed (no setup was executed).'
