; SecondScreen Windows Installer Script (Inno Setup 6)

#define MyAppName "SecondScreen"
#define MyAppVersion "1.0.2"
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
AppMutex=SecondScreen_Desktop_SingleInstance_v1
SetupIconFile=..\desktop\Assets\SecondScreen.ico
#ifdef SignTool
SignTool=signtool
SignedUninstaller=yes
#endif
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright=Copyright (C) 2026 {#MyAppPublisher} (GPL-3.0)
LicenseFile=..\LICENSE
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist
OutputBaseFilename=SecondScreen-Setup
Compression=lzma2
SolidCompression=no
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe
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
Name: "installvdd"; Description: "Download and install Virtual Display Driver (for Extended Monitor mode)"; GroupDescription: "Virtual Display Driver:"; Flags: checkedonce; Check: not IsVirtualDisplayDriverInstalled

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
Filename: "{tmp}\VirtualDriverControl-2.0.1-x64.exe"; Description: "Install Virtual Display Driver"; Flags: shellexec waituntilterminated skipifsilent; Tasks: installvdd; Check: FileExists(ExpandConstant('{tmp}\VirtualDriverControl-2.0.1-x64.exe'))
Filename: "{app}\{#MyAppExeName}"; Parameters: "--setup"; Description: "Launch {#MyAppName} Setup Wizard"; Flags: nowait postinstall skipifsilent; Check: IsFreshInstall
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent; Check: IsUpgradeOrReinstall

[Code]
var
  IsExistingInstall: Boolean;
  InstalledVersionStr: String;
  DownloadPage: TDownloadWizardPage;

function IsVirtualDisplayDriverInstalled(): Boolean;
begin
  Result :=
    FileExists('C:\VirtualDisplayDriver\MttVDD.inf') or
    RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\MttVDD');
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  if Progress = ProgressMax then
    Log(Format('Successfully downloaded file to {tmp}: %s', [FileName]));
  Result := True;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), @OnDownloadProgress);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ErrorMsg: String;
begin
  Result := True;
  if (CurPageID = wpReady) and WizardIsTaskSelected('installvdd') then
  begin
    DownloadPage.Clear;
    DownloadPage.Add(
      'https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/26.12.3/VirtualDriverControl-2.0.1-x64.exe',
      'VirtualDriverControl-2.0.1-x64.exe',
      '875b905fdc1b4b589f99bf96cdfa31cb3b813e7755738645326cee80e275f1cc');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        if DownloadPage.AbortedByUser then
          Log('Virtual Display Driver download aborted by user.')
        else
        begin
          ErrorMsg :=
            'Could not download the optional Virtual Display Driver (' +
            DownloadPage.LastBaseNameOrUrl + ': ' + GetExceptionMessage + ').' + #13#10 + #13#10 +
            'Setup will continue without it. You can install it later from the SecondScreen Setup Wizard.';
          SuppressibleMsgBox(ErrorMsg, mbError, MB_OK, IDOK);
        end;
        Result := True;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

function GetInstalledInfo(var Ver: String): Boolean;
var
  SubKey: String;
  RootKey: Integer;
begin
  Result := False;
  Ver := '';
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

  if GetInstalledInfo(InstalledVersionStr) then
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

function IsFreshInstall(): Boolean;
begin
  Result := not IsExistingInstall;
end;

function IsUpgradeOrReinstall(): Boolean;
begin
  Result := IsExistingInstall;
end;
