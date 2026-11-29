; Inno Setup script for Cerberus. Build with:
;   iscc /DAppVersion=1.0.0 /DSourceDir=..\artifacts\publish installer\Argus.iss
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\publish"
#endif

[Setup]
AppId={{AD85C435-7223-4A89-894F-A8E44A2E34EF}
AppName=Cerberus
AppVersion={#AppVersion}
AppPublisher=Cerberus
DefaultDirName={autopf}\Cerberus
DefaultGroupName=Cerberus
UninstallDisplayIcon={app}\Cerberus.exe
SetupIconFile=..\src\Argus\Assets\Argus.ico
OutputDir=Output
OutputBaseFilename=Cerberus-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
WizardStyle=modern
DisableProgramGroupPage=yes

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Cerberus"; Filename: "{app}\Cerberus.exe"
Name: "{autodesktop}\Cerberus"; Filename: "{app}\Cerberus.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Cerberus.exe"; Description: "Launch Cerberus"; Flags: nowait postinstall skipifsilent

[Code]
procedure KillCerberus();
var rc: Integer;
begin
  Exec('taskkill.exe', '/im Cerberus.exe /f', '', SW_HIDE, ewWaitUntilTerminated, rc);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillCerberus();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var dataDir: String; rc: Integer;
begin
  if CurUninstallStep = usUninstall then KillCerberus();
  if CurUninstallStep = usPostUninstall then
  begin
    dataDir := ExpandConstant('{userappdata}\Cerberus');
    if DirExists(dataDir) then
      if MsgBox('Also delete your Cerberus settings, activity log, enrolled face data and recorded incidents?', mbConfirmation, MB_YESNO) = IDYES then
        DelTree(dataDir, True, True, True);
    // remove the "Start with Windows" entry the app may have created
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Argus');
  end;
end;
