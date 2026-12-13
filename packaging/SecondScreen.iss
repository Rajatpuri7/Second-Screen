; SPDX-License-Identifier: MIT
; Inno Setup 6 installer script for Second Screen (per-user, zero-admin Windows x64)

#ifndef MyAppVersion
  #define MyAppVersion "1.1.0"
#endif

#ifndef MyAppNumericVersion
  #define MyAppNumericVersion "1.1.0.0"
#endif

#ifndef MyOutputBaseFilename
  #define MyOutputBaseFilename "SecondScreen-v" + MyAppVersion + "-win64-setup"
#endif

[Setup]
AppId={{7E8C2B9A-6D41-4F3B-9E12-5EC0D5C8EE01}
AppName=Second Screen
AppVersion={#MyAppVersion}
AppVerName=Second Screen {#MyAppVersion}
AppPublisher=Second Screen Contributors
AppPublisherURL=https://github.com/Rajatpuri7/Second-Screen
AppSupportURL=https://github.com/Rajatpuri7/Second-Screen/issues
AppUpdatesURL=https://github.com/Rajatpuri7/Second-Screen/releases
VersionInfoVersion={#MyAppNumericVersion}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoCopyright=Copyright (c) 2026 Second Screen Contributors
DefaultDirName={autopf}\Second Screen
DefaultGroupName=Second Screen
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename={#MyOutputBaseFilename}
SetupIconFile=..\ui\secondscreen.ico
UninstallDisplayIcon={app}\SecondScreen.exe
UninstallDisplayName=Second Screen
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\bin\SecondScreen.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Start-SecondScreen.cmd"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Launch-SecondScreen.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\NOTICE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\SECURITY.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\USER_GUIDE.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\driver\SudoVDA.dll"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\SudoVDA.inf"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\sudovda.cat"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\sudovda.cer"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\nefconc.exe"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\install-driver.cmd"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\allow-firewall.cmd"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\driver\uninstall-driver.cmd"; DestDir: "{app}\driver"; Flags: ignoreversion
Source: "..\src\*.cs"; DestDir: "{app}\src"; Flags: ignoreversion
Source: "..\ui\host.html"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "..\ui\client.html"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "..\ui\manifest.json"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "..\ui\icon-192.png"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "..\ui\icon-512.png"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "..\ui\secondscreen.ico"; DestDir: "{app}\ui"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Second Screen"; Filename: "{app}\SecondScreen.exe"; WorkingDir: "{app}"; IconFilename: "{app}\SecondScreen.exe"; Comment: "Turn any tablet, phone, laptop, or Smart TV into an extended Windows display"
Name: "{autodesktop}\Second Screen"; Filename: "{app}\SecondScreen.exe"; WorkingDir: "{app}"; IconFilename: "{app}\SecondScreen.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SecondScreen.exe"; Description: "{cm:LaunchProgram,Second Screen}"; Flags: nowait postinstall skipifsilent
