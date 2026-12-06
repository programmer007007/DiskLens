; DiskLens installer – Inno Setup 7
; Build:  E:\tools\InnoSetup7\ISCC.exe installer\DiskLens.iss     (or run build.ps1)
;
; Silent install / uninstall (for deployment):
;   DiskLens-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART            per-machine (Program Files, needs admin)
;   DiskLens-Setup-x.y.z.exe /VERYSILENT /CURRENTUSER                            per-user (no admin, %LOCALAPPDATA%\Programs)
;   ... /DIR="E:\Apps\DiskLens"  /TASKS="desktopicon"  /NOICONS  /LOG="install.log"  /CLOSEAPPLICATIONS
;   "<install dir>\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART       silent uninstall
;   Add /PURGE=1 to the uninstaller to also remove settings, API keys and saved scans of the current user.

#define AppName "DiskLens"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\app"
#endif
#define AppExe "DiskLens.exe"

[Setup]
AppId={{B4E1C6D2-7A39-4C1E-9F5B-2D8A61F0C3E7}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=DiskLens
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Admin install by default; users without admin rights (or /CURRENTUSER) get a per-user install.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\src\Assets\DiskLens.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
LZMANumBlockThreads=4
WizardStyle=modern dynamic
; Detect a running copy (DiskLens creates this mutex) and close it via Restart Manager.
AppMutex=DiskLens.Running.7F3A
CloseApplications=yes
RestartApplications=no
ChangesAssociations=no
ChangesEnvironment=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "contextmenu"; Description: "Add ""Analyze with DiskLens"" to the folder right-click menu"; GroupDescription: "Integration:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Folder / drive right-click entry (HKCU for per-user installs, HKLM for per-machine via HKA)
Root: HKA; Subkey: "Software\Classes\Directory\shell\DiskLens"; ValueType: string; ValueName: ""; ValueData: "Analyze with DiskLens"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Directory\shell\DiskLens"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"""; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\Directory\shell\DiskLens\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\Drive\shell\DiskLens"; ValueType: string; ValueName: ""; ValueData: "Analyze with DiskLens"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Drive\shell\DiskLens"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#AppExe}"""; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\Drive\shell\DiskLens\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: contextmenu

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; saved scans kept next to the exe (per-user installs)
Type: filesandordirs; Name: "{app}\cache"

[Code]
function PurgeRequested(): Boolean;
begin
  Result := ExpandConstant('{param:PURGE|0}') = '1';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Saved scans in %LOCALAPPDATA% are only a cache: always remove them.
    DelTree(ExpandConstant('{localappdata}\DiskLens\cache'), True, True, True);
    RemoveDir(ExpandConstant('{localappdata}\DiskLens'));
    // Settings + encrypted API keys: ask (interactive) or honour /PURGE=1 (silent).
    if DirExists(ExpandConstant('{userappdata}\DiskLens')) then
    begin
      if PurgeRequested() then
        DelTree(ExpandConstant('{userappdata}\DiskLens'), True, True, True)
      else if not UninstallSilent() then
        if SuppressibleMsgBox('Also remove your DiskLens settings and saved AI API keys?', mbConfirmation, MB_YESNO, IDNO) = IDYES then
          DelTree(ExpandConstant('{userappdata}\DiskLens'), True, True, True);
    end;
  end;
end;
