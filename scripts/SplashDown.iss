#ifndef AppVersion
  #define AppVersion "2.2.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\dist\SplashDown-win-x64"
#endif

#ifndef SourceIcon
  #define SourceIcon "..\src\SplashDown.App\Assets\rocket.ico"
#endif

#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{8E7C3B1A-4D2F-4B9E-9A5C-2F6D1E8B7A30}
AppName=SplashDown
AppVersion={#AppVersion}
AppPublisher=SplashDown
AppPublisherURL=https://github.com/XN-25/SplashDown
DefaultDirName={localappdata}\Programs\SplashDown
DefaultGroupName=SplashDown
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
CloseApplications=yes
RestartApplications=yes
OutputDir={#OutputDir}
OutputBaseFilename=SplashDown-Setup-v{#AppVersion}
SetupIconFile={#SourceIcon}
UninstallDisplayName=SplashDown
UninstallDisplayIcon={app}\Assets\rocket.ico
UninstallIconFile={#SourceIcon}
Compression=lzma
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{autoprograms}\SplashDown"; Filename: "{app}\SplashDown.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\rocket.ico"
Name: "{autodesktop}\SplashDown"; Filename: "{app}\SplashDown.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\rocket.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\SplashDown.exe"; Description: "{cm:LaunchProgram,SplashDown}"; Flags: nowait postinstall skipifsilent
