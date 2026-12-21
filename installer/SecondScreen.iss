; SecondScreen Windows Installer Script (Inno Setup 6)

#define MyAppName "SecondScreen"
#define MyAppVersion "1.0.1"
#define MyAppPublisher "Borras"
#define MyAppURL "https://github.com/bat1sta4751/SecondScreen"
#define MyAppExeName "SecondScreen.exe"

[Setup]
AppId={{7D2C8E4B-59A4-4C91-9A2E-8B1E4F3D2A90}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
LicenseFile=..\LICENSE
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist
OutputBaseFilename=SecondScreen-Setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "startup"; Description: "Start {#MyAppName} automatically when Windows starts"; GroupDescription: "Startup:"

[Files]
Source: "..\dist\SecondScreen\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{#MyAppName} Setup Wizard"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--setup"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SecondScreen"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--setup"; Description: "Launch {#MyAppName} Setup Wizard"; Flags: nowait postinstall skipifsilent; Check: IsFreshInstall
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent; Check: IsUpgradeOrReinstall

[Code]
var
  IsExistingInstall: Boolean;
  InstalledVersionStr: String;
  ExistingUninstallStr: String;

function GetInstalledInfo(var Ver, UninstStr: String): Boolean;
var
  SubKey: String;
  RootKey: Integer;
begin
  Result := False;
  Ver := '';
  UninstStr := '';
  SubKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7D2C8E4B-59A4-4C91-9A2E-8B1E4F3D2A90}_is1';

  RootKey := HKCU;
  if not RegKeyExists(RootKey, SubKey) then
  begin
    RootKey := HKLM;
    if not RegKeyExists(RootKey, SubKey) then
      Exit;
  end;

  Result := True;
  RegQueryStringValue(RootKey, SubKey, 'DisplayVersion', Ver);
  if not RegQueryStringValue(RootKey, SubKey, 'UninstallString', UninstStr) then
    RegQueryStringValue(RootKey, SubKey, 'QuietUninstallString', UninstStr);
end;

function ExtractVersionPart(var S: String): Integer;
var
  DotPos: Integer;
  Part: String;
begin
  if S = '' then
  begin
    Result := 0;
    Exit;
  end;

  DotPos := Pos('.', S);
  if DotPos > 0 then
  begin
    Part := Copy(S, 1, DotPos - 1);
    Delete(S, 1, DotPos);
  end
  else
  begin
    Part := S;
    S := '';
  end;

  Result := StrToIntDef(Trim(Part), 0);
end;

function CompareVersionStrings(const V1, V2: String): Integer;
var
  S1, S2: String;
  I, P1, P2: Integer;
begin
  S1 := V1;
  S2 := V2;
  Result := 0;
  for I := 1 to 4 do
  begin
    P1 := ExtractVersionPart(S1);
    P2 := ExtractVersionPart(S2);
    if P1 < P2 then
    begin
      Result := -1;
      Exit;
    end
    else if P1 > P2 then
    begin
      Result := 1;
      Exit;
    end;
  end;
end;

function InitializeSetup(): Boolean;
var
  Cmp: Integer;
  PromptMsg: String;
begin
  Result := True;
  IsExistingInstall := False;
  InstalledVersionStr := '';
  ExistingUninstallStr := '';

  if GetInstalledInfo(InstalledVersionStr, ExistingUninstallStr) then
  begin
    IsExistingInstall := True;
    if not WizardSilent then
    begin
      if InstalledVersionStr = '' then
        InstalledVersionStr := 'unknown';

      Cmp := CompareVersionStrings(InstalledVersionStr, '{#MyAppVersion}');
      if Cmp < 0 then
        PromptMsg :=
          '{#MyAppName} ' + InstalledVersionStr + ' is currently installed.' + #13#10 + #13#10 +
          'Do you want to upgrade to version {#MyAppVersion}?' + #13#10 +
          'Any running instance of {#MyAppName} will be closed automatically, and your settings will be preserved.'
      else if Cmp = 0 then
        PromptMsg :=
          '{#MyAppName} {#MyAppVersion} is already installed.' + #13#10 + #13#10 +
          'Do you want to reinstall / repair it?' + #13#10 +
          'Any running instance of {#MyAppName} will be closed automatically, and your settings will be preserved.'
      else
        PromptMsg :=
          'A newer version of {#MyAppName} (' + InstalledVersionStr + ') is currently installed.' + #13#10 + #13#10 +
          'Do you want to downgrade to version {#MyAppVersion}?' + #13#10 +
          'Any running instance of {#MyAppName} will be closed automatically, and your settings will be preserved.';

      if MsgBox(PromptMsg, mbConfirmation, MB_YESNO) = IDNO then
        Result := False;
    end;
  end;
end;

procedure StopRunningInstances();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM adb.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

function ExtractExecutablePath(const CmdLine: String): String;
var
  S: String;
  ExePos: Integer;
begin
  S := RemoveQuotes(Trim(CmdLine));
  ExePos := Pos('.exe', LowerCase(S));
  if ExePos > 0 then
    Result := Copy(S, 1, ExePos + 3)
  else
    Result := S;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  UninstExe: String;
  ResultCode: Integer;
begin
  StopRunningInstances();

  if IsExistingInstall and (ExistingUninstallStr <> '') then
  begin
    UninstExe := ExtractExecutablePath(ExistingUninstallStr);
    if FileExists(UninstExe) then
    begin
      Exec(UninstExe, '/VERYSILENT /NORESTART /SUPPRESSMSGBOXES', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      Sleep(500);
      StopRunningInstances();
    end;
  end;

  Result := '';
end;

function IsFreshInstall(): Boolean;
begin
  Result := not IsExistingInstall;
end;

function IsUpgradeOrReinstall(): Boolean;
begin
  Result := IsExistingInstall;
end;
