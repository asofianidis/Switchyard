; Installs for the current user only, so it needs no administrator.
[Setup]
AppId={{6E0D5B0A-93C4-4E0B-9E0B-5C1B1F0B7A11}
AppName=Switchyard
AppVersion={#Version}
AppPublisherURL=https://github.com/asofianidis/Switchyard
DefaultDirName={localappdata}\Programs\Switchyard
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#Output}
OutputBaseFilename={#Name}
SetupIconFile=icon.ico
UninstallDisplayIcon={app}\Switchyard.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[InstallDelete]
Type: filesandordirs; Name: "{app}"

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userprograms}\Switchyard"; Filename: "{app}\Switchyard.exe"

[Run]
Filename: "{app}\Switchyard.exe"; Description: "Start Switchyard"; Flags: nowait postinstall skipifsilent
