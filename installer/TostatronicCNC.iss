; Instalador de Tostatronic PCB CNC (Inno Setup 6). Lo compila installer/publicar.ps1, que pasa la version
; y la carpeta publicada:  ISCC /DAppVersion=1.0.0 /DPublishDir=... /DRepoDir=... TostatronicCNC.iss
; Instala por usuario (sin permisos de administrador) para que las actualizaciones no pidan UAC.

#ifndef AppVersion
  #define AppVersion "0.0.0"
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
; NO cambiar AppId: es lo que permite que una version nueva reemplace a la anterior.
AppId={{6E0B5C0E-6B0C-4B8E-9C5D-7A1D5E7C3F21}
AppName=Tostatronic PCB CNC
AppVersion={#AppVersion}
AppPublisher=Tostatronic
AppPublisherURL=https://github.com/jorgeAlvaradoBeep/CNC-Software-By-Tostatronic
AppSupportURL=https://github.com/jorgeAlvaradoBeep/CNC-Software-By-Tostatronic/issues
DefaultDirName={autopf}\Tostatronic PCB CNC
DefaultGroupName=Tostatronic PCB CNC
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=TostatronicCNC-Setup
SetupIconFile={#RepoDir}\src\Tostatronic.Cnc.App\Tostatronic.ico
UninstallDisplayIcon={app}\Tostatronic.Cnc.App.exe
LicenseFile={#RepoDir}\LICENSE
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
VersionInfoVersion={#AppVersion}.0

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "Crear un acceso directo en el escritorio"; GroupDescription: "Accesos directos:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#RepoDir}\examples gcode\*"; DestDir: "{app}\Ejemplos\G-code"; Flags: ignoreversion
Source: "{#RepoDir}\examples gerber\*"; DestDir: "{app}\Ejemplos\Gerber"; Flags: ignoreversion
Source: "{#RepoDir}\LICENSE"; DestDir: "{app}"; DestName: "LICENCIA.txt"; Flags: ignoreversion

[Icons]
Name: "{group}\Tostatronic PCB CNC"; Filename: "{app}\Tostatronic.Cnc.App.exe"
Name: "{group}\Ejemplos"; Filename: "{app}\Ejemplos"
Name: "{autodesktop}\Tostatronic PCB CNC"; Filename: "{app}\Tostatronic.Cnc.App.exe"; Tasks: desktopicon

[Run]
; Sin "skipifsilent": tras una actualizacion (instalacion silenciosa) el programa vuelve a abrir solo.
Filename: "{app}\Tostatronic.Cnc.App.exe"; Description: "Abrir Tostatronic PCB CNC"; Flags: nowait postinstall
