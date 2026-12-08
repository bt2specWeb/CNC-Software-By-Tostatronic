; Separate preview installer. Intentionally not an upgrade of the original.
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef RepoDir
  #define RepoDir ".."
#endif
#ifndef OutDir
  #define OutDir "..\artifacts"
#endif

[Setup]
AppId={{B04010CD-49B4-4D44-AE8A-FE2CBF21A50A}
AppName=Tostatronic PCB CNC Localisation Preview
AppVersion={#AppVersion}
AppPublisher=Tostatronic (localisation preview)
AppPublisherURL=https://github.com/jorgeAlvaradoBeep/CNC-Software-By-Tostatronic
DefaultDirName={autopf}\Tostatronic PCB CNC Localisation Preview
DefaultGroupName=Tostatronic PCB CNC Localisation Preview
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=TostatronicCNC-Localisation-Preview-Setup
SetupIconFile={#RepoDir}\src\Tostatronic.Cnc.App\Tostatronic.ico
UninstallDisplayIcon={app}\Tostatronic.Cnc.App.exe
LicenseFile={#RepoDir}\LICENSE
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
VersionInfoVersion={#AppVersion}.0

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Tostatronic PCB CNC Localisation Preview"; Filename: "{app}\Tostatronic.Cnc.App.exe"
Name: "{autodesktop}\Tostatronic PCB CNC Localisation Preview"; Filename: "{app}\Tostatronic.Cnc.App.exe"; Tasks: desktopicon
; No automatic launch, original release publishing, or update manifest.
