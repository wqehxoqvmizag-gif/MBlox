; Run Update-MBlox.ps1 -Package first to generate the exact file list.
[Setup]
AppId={{00B175B8-40DA-43AF-835F-C0D83848AB08}
AppName=M|B
AppVersion={#GetFileVersion("..\artifacts\MBlox-Hybrid\MBlox.exe")}
VersionInfoVersion={#GetFileVersion("..\artifacts\MBlox-Hybrid\MBlox.exe")}
UsePreviousAppDir=yes
SetupMutex=MBloxSetup-00B175B8-40DA-43AF-835F-C0D83848AB08
AppPublisher=MBlox
DefaultDirName={localappdata}\Programs\MB
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\MBlox.Desktop\Assets\MBlox.ico
UninstallDisplayIcon={app}\MBlox.exe
OutputDir=..
OutputBaseFilename=MB-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
#include "MB-files.iss"

[Icons]
Name: "{userdesktop}\MB"; Filename: "{app}\MBlox.exe"; WorkingDir: "{app}"
Name: "{userprograms}\MB"; Filename: "{app}\MBlox.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\MBlox.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,M|B}"; Flags: postinstall nowait skipifsilent unchecked

[CustomMessages]
english.CloseLauncher=Close M|B and try again.
russian.CloseLauncher=Закройте M|B и повторите попытку.
english.InvalidTarget=The installed copy of M|B has changed. Check for updates again.
russian.InvalidTarget=Установка M|B изменилась. Проверьте обновления ещё раз.

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I: Integer;
  RegisteredDir: String;
  InstalledVersion, SetupVersion: Int64;
begin
  Result := '';
  // The launcher starts Setup before closing, so a failed CreateProcess leaves it usable.
  for I := 1 to 150 do begin
    if not CheckForMutexes('MBloxRunning-00B175B8-40DA-43AF-835F-C0D83848AB08') then break;
    Sleep(100);
  end;
  if CheckForMutexes('MBloxRunning-00B175B8-40DA-43AF-835F-C0D83848AB08') then begin
    Result := CustomMessage('CloseLauncher');
    exit;
  end;

  if ExpandConstant('{param:MBUPDATE|0}') = '1' then begin
    if not RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{00B175B8-40DA-43AF-835F-C0D83848AB08}_is1', 'InstallLocation', RegisteredDir)
      or (CompareText(RemoveBackslashUnlessRoot(RegisteredDir), WizardDirValue) <> 0)
      or not GetPackedVersion(ExpandConstant('{app}\MBlox.exe'), InstalledVersion)
      or not GetPackedVersion(ExpandConstant('{srcexe}'), SetupVersion)
      or (ComparePackedVersion(InstalledVersion, SetupVersion) >= 0) then
      Result := CustomMessage('InvalidTarget');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Expected, RegisteredCommand, OwnerCommand, RegisteredPath: String;
begin
  if CurUninstallStep <> usUninstall then exit;
  // Remove only this installation's optional browser integration. Windows owns
  // UserChoice; never modify Roblox's original protocol or another launcher.
  Expected := '"' + ExpandConstant('{app}\MBlox.exe') + '" "%1"';
  if not RegQueryStringValue(HKCU, 'Software\Classes\MBlox.RobloxPlayer\shell\open\command', '', RegisteredCommand)
    or (CompareText(RegisteredCommand, Expected) <> 0) then exit;
  if not RegQueryStringValue(HKCU, 'Software\MBlox\BrowserCapabilities', 'OwnerCommand', OwnerCommand)
    or (CompareText(OwnerCommand, Expected) <> 0) then exit;
  if RegQueryStringValue(HKCU, 'Software\RegisteredApplications', 'MBlox', RegisteredPath)
     and (CompareText(RegisteredPath, 'Software\MBlox\BrowserCapabilities') = 0) then
    RegDeleteValue(HKCU, 'Software\RegisteredApplications', 'MBlox');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\MBlox\BrowserCapabilities');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\MBlox.RobloxPlayer');
end;
