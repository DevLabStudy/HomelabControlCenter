; Homelab Control Center - installer for the self-contained win-x64 Release build
#ifndef SourceDir
  #define SourceDir "..\HomelabControlCenter\bin\Release\net10.0-windows\win-x64\publish"
#endif

#define AppName "Homelab Control Center"
#define AppVersion "1.2.1"
#define AppPublisher "DevLabStudy"
#define AppExeName "HomelabControlCenter.exe"
#define AppIdGuid "B1A2F8C0-4D0A-4C92-9D30-0B17CC000001"

[Setup]
AppId={{{#AppIdGuid}}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://devlabstudy.ovh
AppSupportURL=https://devlabstudy.ovh
AppUpdatesURL=https://github.com/DevLabStudy/HomelabControlCenter
DefaultDirName={autopf}\Homelab Control Center
DefaultGroupName=Homelab Control Center
OutputDir=..\artifacts\installer
OutputBaseFilename=HomelabControlCenter-v{#AppVersion}-win-x64-Setup
SetupIconFile=..\HomelabControlCenter\devlab_icon.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
AllowCancelDuringInstall=yes

[Languages]
Name: "polish"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Utwórz skrót na pulpicie"; GroupDescription: "Dodatkowe skróty:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExeName}"; AppUserModelID: "DevLabStudy.HomelabControlCenter"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon
Name: "{group}\Odinstaluj {#AppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Uruchom {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RegDeleteValue(
      HKCU,
      'Software\Microsoft\Windows\CurrentVersion\Run',
      'HomelabControlCenter');
end;
