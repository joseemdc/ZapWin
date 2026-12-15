#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef AppArch
  #define AppArch "x64"
#endif
#ifndef PublishDir
  #define PublishDir "..\dist\publish-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{E6FFE17E-9D0B-4D69-AF10-35B8E7F61D1B}
AppName=ZapWin
AppVersion={#AppVersion}
AppVerName=ZapWin {#AppVersion}
AppPublisher=ZapWin
AppPublisherURL=https://github.com/
DefaultDirName={localappdata}\Programs\ZapWin
DefaultGroupName=ZapWin
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename=ZapWin-Setup-{#AppVersion}-win-{#AppArch}
SetupIconFile=..\ZapWin\Assets\AppIcon.ico
UninstallDisplayIcon={app}\ZapWin.exe
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=yes
#if AppArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\ZapWin"; Filename: "{app}\ZapWin.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\ZapWin"; Filename: "{app}\ZapWin.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\ZapWin.exe"; Description: "{cm:LaunchProgram,ZapWin}"; Flags: nowait postinstall skipifsilent
