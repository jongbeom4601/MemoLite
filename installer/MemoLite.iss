; Built by build-installer.bat. Installs for the current user, without administrator rights.
; Memos live in %LocalAppData%\MemoLite, outside the program folder, and are never touched here.
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{6F0C2B1E-0F5A-4E0B-9C57-7B8B0E7D4A21}
AppName=MemoLite
AppVersion={#AppVersion}
AppPublisher=MemoLite
DefaultDirName={autopf}\MemoLite
DefaultGroupName=MemoLite
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
; The app holds this mutex, so setup asks the user to close it instead of ending it with unsaved work.
AppMutex=MemoLite.Running
CloseApplications=no
SetupIconFile=..\src\MemoLite\Assets\AppIcon.ico
UninstallDisplayIcon={app}\MemoLite.exe
UninstallDisplayName=MemoLite
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir=..\artifacts
OutputBaseFilename=MemoLite-Setup

[Languages]
#if FileExists(CompilerPath + "Languages\Korean.isl")
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
#else
Name: "default"; MessagesFile: "compiler:Default.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\artifacts\setup-app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\MemoLite"; Filename: "{app}\MemoLite.exe"
Name: "{autodesktop}\MemoLite"; Filename: "{app}\MemoLite.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MemoLite.exe"; Description: "{cm:LaunchProgram,MemoLite}"; Flags: nowait postinstall skipifsilent
