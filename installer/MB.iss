; Run Update-MBlox.ps1 -Package first to generate the exact file list.
[Setup]
AppId={{00B175B8-40DA-43AF-835F-C0D83848AB08}
AppName=M|B
AppVersion={#GetFileVersion("..\artifacts\MBlox-Hybrid\MBlox.exe")}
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

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
#include "MB-files.iss"

[Icons]
Name: "{userdesktop}\MB"; Filename: "{app}\MBlox.exe"; WorkingDir: "{app}"
Name: "{userprograms}\MB"; Filename: "{app}\MBlox.exe"; WorkingDir: "{app}"
