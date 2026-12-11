; PipeDown Inno Setup 6 Installer Script
; Builds per-user, self-contained Windows x64 installer (PipeDown_Setup.exe)
; Supports interactive install/upgrade, native /VERYSILENT auto-updates,
; and backwards-compatible --silent-update calls from PipeDown v1.1.0-v1.1.5.

#ifndef AppVersion
  #define AppVersion "1.2.1"
#endif

#ifndef SourceDir
  #define SourceDir "..\dist\PipeDown-Portable-win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "PipeDown_Setup"
#endif

[Setup]
AppId=PipeDown
AppName=PipeDown
AppVersion={#AppVersion}
AppVerName=PipeDown {#AppVersion}
AppPublisher=Timothy Hoogland
AppPublisherURL=https://github.com/houseofbugs/PipeDown
AppSupportURL=https://github.com/houseofbugs/PipeDown/issues
AppUpdatesURL=https://github.com/houseofbugs/PipeDown/releases
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=PipeDown
VersionInfoProductVersion={#AppVersion}.0
VersionInfoDescription=PipeDown Windows x64 Installer
VersionInfoCompany=Timothy Hoogland
DefaultDirName={code:GetDefaultDir}
DisableProgramGroupPage=yes
DisableWelcomePage=no
DirExistsWarning=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\PipeDown.ico
UninstallDisplayIcon={app}\PipeDown.ico
UninstallDisplayName=PipeDown
WizardStyle=modern
WizardImageFile=wizard_banner.bmp,wizard_banner_200.bmp
WizardSmallImageFile=wizard_small.bmp,wizard_small_200.bmp
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=force
CloseApplicationsFilter=PipeDown.exe,*.dll
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=Welcome to PipeDown Setup
WelcomeLabel2=This will install PipeDown {#AppVersion} on your PC.%n%nEverything is included and runs 100% locally on your computer with nothing extra to download.

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop shortcut"; GroupDescription: "Additional options:"
Name: "autostart"; Description: "Start PipeDown automatically when Windows starts (minimized to tray)"; GroupDescription: "Additional options:"; Flags: unchecked

[InstallDelete]
; Clean up legacy custom uninstaller from PipeDown v1.0.0-v1.1.5
Type: files; Name: "{app}\Uninstall.exe"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\PipeDown"; Filename: "{app}\PipeDown.exe"; WorkingDir: "{app}"; IconFilename: "{app}\PipeDown.ico"; Comment: "PipeDown"
Name: "{autodesktop}\PipeDown"; Filename: "{app}\PipeDown.exe"; WorkingDir: "{app}"; IconFilename: "{app}\PipeDown.ico"; Comment: "PipeDown"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PipeDown"; ValueData: """{app}\PipeDown.exe"" --autostart"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\PipeDown.exe"; WorkingDir: "{app}"; Description: "Launch PipeDown"; Flags: nowait postinstall skipifsilent
Filename: "{app}\PipeDown.exe"; WorkingDir: "{app}"; Flags: nowait skipifnotsilent; Check: ShouldLaunchAfterSilentUpdate

[Code]
const
  SYNCHRONIZE = $00100000;
  BM_CLICK = $00F5;

var
  LegacySilentMode: Boolean;
  LegacyTargetDir: string;
  LegacyNoLaunch: Boolean;

function OpenProcess(dwDesiredAccess: DWORD; bInheritHandle: BOOL; dwProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: THandle; dwMilliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function StripQuotes(const S: string): string;
var
  Len: Integer;
begin
  Result := Trim(S);
  Len := Length(Result);
  if (Len >= 2) and (Result[1] = '"') and (Result[Len] = '"') then
    Result := Copy(Result, 2, Len - 2);
end;

function HasCliFlag(const Flag: string): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), Flag) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function GetCliFlagValue(const Flag: string): string;
var
  I: Integer;
begin
  Result := '';
  for I := 1 to ParamCount - 1 do
  begin
    if CompareText(ParamStr(I), Flag) = 0 then
    begin
      Result := StripQuotes(ParamStr(I + 1));
      Exit;
    end;
  end;
end;

procedure WaitForPidExit(const PidStr: string; TimeoutMs: DWORD);
var
  Pid: Integer;
  HProc: THandle;
begin
  Pid := StrToIntDef(Trim(PidStr), 0);
  if Pid <= 0 then
    Exit;

  HProc := OpenProcess(SYNCHRONIZE, False, DWORD(Pid));
  if HProc <> 0 then
  begin
    try
      WaitForSingleObject(HProc, TimeoutMs);
    finally
      CloseHandle(HProc);
    end;
    Sleep(350);
  end;
end;

function GetDefaultDir(Param: string): string;
var
  LegacyDir: string;
begin
  if LegacySilentMode and (LegacyTargetDir <> '') then
  begin
    Result := LegacyTargetDir;
    Exit;
  end;

  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown', 'InstallLocation', LegacyDir) then
  begin
    LegacyDir := Trim(LegacyDir);
    if LegacyDir <> '' then
    begin
      Result := LegacyDir;
      Exit;
    end;
  end;
  Result := ExpandConstant('{localappdata}\Programs\PipeDown');
end;

function ShouldLaunchAfterSilentUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:PIPEDOWN_LAUNCH|0}') = '1';
end;

function InitializeSetup(): Boolean;
var
  PidParam: string;
begin
  LegacySilentMode := HasCliFlag('--silent-update') and (not WizardSilent);
  if LegacySilentMode then
  begin
    LegacyTargetDir := GetCliFlagValue('--target');
    LegacyNoLaunch := HasCliFlag('--no-launch');
    PidParam := GetCliFlagValue('--pid');
    if PidParam <> '' then
      WaitForPidExit(PidParam, 10000);
  end
  else
  begin
    PidParam := ExpandConstant('{param:PIPEDOWN_PID|}');
    if PidParam <> '' then
      WaitForPidExit(PidParam, 10000);
  end;

  Result := True;
end;

procedure InitializeWizard();
begin
  if LegacySilentMode then
  begin
    if LegacyTargetDir <> '' then
      WizardForm.DirEdit.Text := LegacyTargetDir;

    { Preserve user's existing Desktop shortcut preference when migrating from v1.1.0-v1.1.5 }
    if WizardForm.TasksList.Items.Count > 0 then
      WizardForm.TasksList.Checked[0] := FileExists(ExpandConstant('{autodesktop}\PipeDown.lnk'));
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if LegacySilentMode then
  begin
    if (PageID = wpWelcome) or (PageID = wpSelectDir) or (PageID = wpSelectTasks) or (PageID = wpReady) then
      Result := True;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if LegacySilentMode then
  begin
    if (CurPageID = wpWelcome) or (CurPageID = wpReady) then
      PostMessage(WizardForm.NextButton.Handle, BM_CLICK, 0, 0)
    else if CurPageID = wpFinished then
    begin
      if WizardForm.RunList.Items.Count > 0 then
        WizardForm.RunList.Checked[0] := not LegacyNoLaunch;
      PostMessage(WizardForm.NextButton.Handle, BM_CLICK, 0, 0);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    { Remove legacy custom installer uninstall key so Windows Installed Apps does not show a duplicate entry }
    if RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown') then
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\PipeDown');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { Always clear Run entry in case autostart was toggled from inside PipeDown Settings }
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'PipeDown');

    if not UninstallSilent then
    begin
      DataDir := ExpandConstant('{localappdata}\PipeDown');
      if DirExists(DataDir) then
      begin
        if MsgBox('Do you also want to delete your saved voices and settings?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
          DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
