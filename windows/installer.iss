#ifndef AppVersion
  #define AppVersion "0.3.0"
#endif

[Setup]
AppId={{8D6B2A1E-9C4D-4F32-A4E1-28B7D4C5E901}
AppName=Cellar
AppVersion={#AppVersion}
AppPublisher=Cellar
AppPublisherURL=https://hystericmoon.github.io/cellar/
DefaultDirName={localappdata}\Programs\Cellar
DefaultGroupName=Cellar
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=Cellar-Setup
SetupIconFile=AppIcon.ico
UninstallDisplayIcon={app}\Cellar.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex=Local\CellarDesktopApp
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "sendto"; Description: "Add ""Send to Cellar"" in File Explorer"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startup"; Description: "Open Cellar when Windows starts"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\Cellar\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Cellar"; Filename: "{app}\Cellar.exe"
Name: "{group}\Uninstall Cellar"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Cellar"; Filename: "{app}\Cellar.exe"; Tasks: desktopicon
Name: "{usersendto}\Cellar"; Filename: "{app}\Cellar.exe"; Tasks: sendto

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Cellar"; ValueData: """{app}\Cellar.exe"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\Cellar.exe"; Description: "{cm:LaunchProgram,Cellar}"; Flags: nowait postinstall skipifsilent
