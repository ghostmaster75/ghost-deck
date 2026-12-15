; ----------------------------------------------------------------------------
; GhostDeck Agent - Inno Setup installer script
; Build:  ISCC.exe GhostDeck.iss
; Source: installer\publish  (dotnet publish self-contained win-x64)
; ----------------------------------------------------------------------------

#define MyAppName      "GhostDeck"
#define MyAppVersion   "1.0.1"
#define MyAppPublisher "GhostDeck"
#define MyAppExeName   "GhostDeck.Agent.exe"
#define DashboardUrl   "http://localhost:5189/"

[Setup]
; NOTE: AppId must stay stable across releases so upgrades/uninstall match.
AppId=GhostDeckAgent
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\GhostDeck
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
OutputDir=output
OutputBaseFilename=GhostDeck-Setup-{#MyAppVersion}
SetupIconFile=..\assets\ghost-deck.ico
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\ghost-deck.ico
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Agent Setup

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
; Self-contained publish output (exe + helper + runtime DLLs + Ui\index.html).
; data\ is excluded so the installer never overwrites the user's config/layout;
; gd-setup.ps1 owns {app}\data (migrate on fresh install, seed defaults if empty).
Source: "publish\*"; DestDir: "{app}"; Excludes: "data\*"; Flags: ignoreversion recursesubdirs createallsubdirs
; App icon (also used by the uninstaller entry).
Source: "..\assets\ghost-deck.ico"; DestDir: "{app}"; Flags: ignoreversion
; Post-install: data migration, sensor service, URL reservation, firewall.
Source: "gd-setup.ps1"; DestDir: "{app}"; Flags: ignoreversion

[Dirs]
; Plugins live under Program Files: adding a DLL requires administrator rights.
Name: "{app}\plugins"

[Registry]
; The agent starts at logon as a normal program: no UAC, no scheduled task.
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "GhostDeck"; ValueData: """{app}\GhostDeck.Agent.exe"""; Flags: uninsdeletevalue

[InstallDelete]
; Remove the old duplicate "Settings" Start Menu entry left over from earlier
; installs (Settings and Dashboard are now a single entry). Guarantees a clean
; Start Menu on every install/upgrade, not just fresh ones.
Type: files; Name: "{group}\GhostDeck Settings.url"

[Icons]
; Web UI (dashboard + settings are the same app, one entry only).
Name: "{group}\GhostDeck Dashboard"; Filename: "{#DashboardUrl}"; IconFilename: "{app}\ghost-deck.ico"
; Launches the agent process (tray icon + web server). Auto-starts at logon via
; the HKLM Run key; this shortcut is for manual start/restart.
Name: "{group}\GhostDeck Agent"; Filename: "{app}\GhostDeck.Agent.exe"; IconFilename: "{app}\ghost-deck.ico"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"; IconFilename: "{app}\ghost-deck.ico"

[Run]
; Elevated (installer is admin): service, URL ACL, firewall.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\gd-setup.ps1"" -AppDir ""{app}"""; WorkingDir: "{app}"; Flags: runhidden waituntilterminated; StatusMsg: "Configuring GhostDeck sensor service..."
; The agent must NOT inherit the installer's elevation.
Filename: "{app}\GhostDeck.Agent.exe"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser

[UninstallRun]
; Each command forces exit code 0 so Inno never shows an error prompt.
Filename: "{cmd}"; Parameters: "/C ""taskkill /F /IM GhostDeck.Agent.exe >nul 2>&1 & exit /b 0"""; RunOnceId: "KillAgent"; Flags: runhidden
Filename: "{cmd}"; Parameters: "/C ""taskkill /F /IM ghost-deck-helper.exe >nul 2>&1 & exit /b 0"""; RunOnceId: "KillHelper"; Flags: runhidden
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\gd-setup.ps1"" -AppDir ""{app}"" -Uninstall"; RunOnceId: "RemoveService"; Flags: runhidden waituntilterminated

[UninstallDelete]
Type: files; Name: "{app}\sensors.log"
Type: files; Name: "{app}\setup.log"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  // Release the files before they are overwritten.
  Exec(ExpandConstant('{cmd}'), '/C net stop GhostDeckSensors & taskkill /F /IM GhostDeck.Agent.exe & taskkill /F /IM ghost-deck-helper.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  // Runs after [Run]: never finish an installation with a dead sensor service.
  if CurStep = ssPostInstall then
    if (not Exec('powershell.exe', '-NoProfile -Command "if ((Get-Service GhostDeckSensors -ErrorAction SilentlyContinue).Status -ne ''Running'') { exit 1 }"', '', SW_HIDE, ewWaitUntilTerminated, Code)) or (Code <> 0) then
      SuppressibleMsgBox('The GhostDeck sensor service is not running.' + #13#10 + 'See setup.log and sensors.log in ' + ExpandConstant('{app}'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    if SuppressibleMsgBox('Delete configuration data (token, layout, settings)?', mbConfirmation, MB_YESNO, IDNO) = IDYES then
    begin
      DelTree(ExpandConstant('{app}\data'), True, True, True);
      DelTree(ExpandConstant('{localappdata}\GhostDeck'), True, True, True);
    end;
end;
