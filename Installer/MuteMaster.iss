; MuteMaster installer (Inno Setup 6)
;
; Build with:
;   dotnet publish MuteMaster/MuteMaster.csproj -c Release
;   ISCC.exe Installer\MuteMaster.iss
;
; Installs per-user so no admin prompt is needed. That matters beyond
; convenience: the app's autostart writes to HKCU\...\Run, which points at
; the install path, so a per-machine install under Program Files would leave
; every user but the installer with a Run entry they cannot manage.

#define AppName        "MuteMaster"
#ifndef AppVersion
  #define AppVersion   "1.1.0"
#endif
#define AppPublisher   "3M Design Solutions"
#define AppAuthor      "Muhtasim Mahbub"
#define AppURL         "https://github.com/mmatul06/MuteMaster"
#define AppExeName     "MuteMaster.exe"
#define SourceDir      "..\MuteMaster\bin\Release\net9.0-windows\win-x64\publish"

[Setup]
; Never change AppId: it is how Windows recognises an existing install and
; upgrades it in place rather than stacking a second entry in Apps & features.
AppId={{8F3C6A21-6E4D-4B7E-9C2A-5D1B0E7A94F3}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Setup
VersionInfoCopyright=Copyright (c) 2026 {#AppAuthor}

DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
AllowNoIcons=yes
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename={#AppName}-{#AppVersion}-Setup
SetupIconFile=..\MuteMaster\Assets\tray_active.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
WizardStyle=modern
SolidCompression=yes
Compression=lzma2/max

; The published exe is win-x64 and self-contained; refuse to install it
; anywhere it cannot run rather than failing later with no explanation.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; MuteMaster is single-instance and lives in the tray, so an upgrade would
; otherwise fail on a locked exe with the window nowhere in sight. Naming
; the mutex lets Setup spot it and offer to close it.
AppMutex=MuteMaster_SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb";   Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE";     DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}";           Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}";     Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey     = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run';
  RunValue   = 'MuteMaster';

{ The app's "Autostart with Windows" setting writes the exe path into HKCU
  Run. Leaving that behind after an uninstall means Windows tries to launch
  a deleted file at every logon, so clear it, but only if it still points
  into the directory being removed, in case the user runs a copy elsewhere. }
procedure RemoveAutostartEntry;
var
  Existing, AppPath: String;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, RunKey, RunValue, Existing) then
    Exit;

  AppPath := RemoveBackslash(ExpandConstant('{app}'));
  if Pos(Uppercase(AppPath), Uppercase(Existing)) > 0 then
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, RunValue);
end;

{ Settings live outside the install directory because the app writes them
  at runtime, so they survive an uninstall unless removed deliberately. Ask
  rather than assume: someone reinstalling to fix a problem wants their
  hotkeys back. }
procedure RemoveSettingsIfWanted;
var
  SettingsDir: String;
begin
  SettingsDir := ExpandConstant('{userappdata}\{#AppName}');
  if not DirExists(SettingsDir) then
    Exit;

  if SuppressibleMsgBox('Also remove your MuteMaster settings?' + #13#10 +
       'Choose No to keep your hotkeys and overlay options for a reinstall.',
       mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
    DelTree(SettingsDir, True, True, True);
end;

procedure CurUninstallStepChanged(CurStep: TUninstallStep);
begin
  if CurStep = usPostUninstall then
  begin
    RemoveAutostartEntry;
    RemoveSettingsIfWanted;
  end;
end;

{ An install into a new location leaves the old Run entry pointing at the
  previous path. Refresh it so autostart keeps working across an upgrade
  that moves the app, rather than silently launching the stale copy. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  Existing: String;
begin
  if CurStep <> ssPostInstall then
    Exit;

  if RegQueryStringValue(HKEY_CURRENT_USER, RunKey, RunValue, Existing) then
    RegWriteStringValue(HKEY_CURRENT_USER, RunKey, RunValue,
      '"' + ExpandConstant('{app}\{#AppExeName}') + '"');
end;
