; ----------------------------------------------------------------------------
; GhostDeck Agent - Inno Setup installer script
; Build:  ISCC.exe GhostDeck.iss
; Source: installer\publish  (dotnet publish self-contained win-x64)
; ----------------------------------------------------------------------------

#define MyAppName      "GhostDeck"
#define MyAppVersion   "1.0.0"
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
PrivilegesRequiredOverridesAllowed=dialog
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

[Tasks]
Name: "deleteuserdata"; Description: "Delete configuration data (token, layout, settings) on uninstall"; Flags: unchecked

[Files]
; Self-contained publish output (exe + helper + runtime DLLs + Ui\index.html).
; data\ is excluded so the installer never overwrites the user's config/layout;
; gd-setup.ps1 owns {app}\data (migrate on fresh install, seed defaults if empty).
Source: "publish\*"; DestDir: "{app}"; Excludes: "data\*"; Flags: ignoreversion recursesubdirs createallsubdirs
; App icon (also used by the uninstaller entry).
Source: "..\assets\ghost-deck.ico"; DestDir: "{app}"; Flags: ignoreversion
; Post-install helper: data migration + elevated auto-start task + agent start.
Source: "gd-setup.ps1"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; Remove the old duplicate "Settings" Start Menu entry left over from earlier
; installs (Settings and Dashboard are now a single entry). Guarantees a clean
; Start Menu on every install/upgrade, not just fresh ones.
Type: files; Name: "{group}\GhostDeck Settings.url"

[Icons]
; Web UI (dashboard + settings are the same app, one entry only).
Name: "{group}\GhostDeck Dashboard"; Filename: "{#DashboardUrl}"; IconFilename: "{app}\ghost-deck.ico"
; Launches the agent process (tray icon + web server). Auto-starts at logon via
; the GhostDeckAgentElevated task; this shortcut is for manual start/restart.
Name: "{group}\GhostDeck Agent"; Filename: "{app}\GhostDeck.Agent.exe"; IconFilename: "{app}\ghost-deck.ico"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"; IconFilename: "{app}\ghost-deck.ico"

[Run]
; Runs elevated (installer is admin). Migrates data, registers the logon task
; with ExecutionTimeLimit=PT0S, stops any old agent, then starts the new one.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\gd-setup.ps1"" -AppDir ""{app}"""; WorkingDir: "{app}"; Flags: runhidden; StatusMsg: "Configuring GhostDeck agent and startup task..."

[UninstallRun]
; Stop agent + helper so their files are not locked, then remove the task.
; Each command forces exit code 0 so Inno never shows an error prompt.
Filename: "{cmd}"; Parameters: "/C ""taskkill /F /IM GhostDeck.Agent.exe >nul 2>&1 & exit /b 0"""; RunOnceId: "KillAgent"; Flags: runhidden
Filename: "{cmd}"; Parameters: "/C ""taskkill /F /IM ghost-deck-helper.exe >nul 2>&1 & exit /b 0"""; RunOnceId: "KillHelper"; Flags: runhidden
Filename: "{cmd}"; Parameters: "/C ""schtasks /Delete /TN GhostDeckAgentElevated /F >nul 2>&1 & exit /b 0"""; RunOnceId: "DelTask"; Flags: runhidden

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    // Only wipe {app}\data if the user opted in via the uninstall task checkbox.
    if WizardIsTaskSelected('deleteuserdata') then
      DelTree(ExpandConstant('{app}\data'), True, True, True);
  end;
end;
