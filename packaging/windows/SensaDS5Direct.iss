#ifndef AppVersion
  #define AppVersion "1.0"
#endif

[Setup]
AppId={{B4A81C3E-7D22-4A91-9E0B-514F8C302D91}
AppName=SensaDS5Direct
AppVersion={#AppVersion}
AppVerName=SensaDS5Direct {#AppVersion}
AppPublisher=Yamerooo-hd
AppPublisherURL=https://github.com/Yamerooo-hd/SensaDS5Direct
AppSupportURL=https://github.com/Yamerooo-hd/SensaDS5Direct/issues
AppUpdatesURL=https://github.com/Yamerooo-hd/SensaDS5Direct/releases
DefaultDirName={autopf}\SensaDS5Direct
DefaultGroupName=SensaDS5Direct
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\..\dist-packages
OutputBaseFilename=SensaDS5Direct-Setup-win-x64
SetupIconFile=..\..\app\SensaDS5Control.App\Assets\app_icon.ico
UninstallDisplayIcon={app}\SensaDS5Direct.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableWelcomePage=no
DisableDirPage=no
DisableReadyPage=no
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "startmenuicon"; Description: "Create a &Start Menu shortcut"; GroupDescription: "Additional shortcuts:"
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: checkedonce

[Files]
Source: "..\..\dist-win\SensaDS5Direct.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\CREDITS.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\SensaDS5Direct"; Filename: "{app}\SensaDS5Direct.exe"; IconFilename: "{app}\SensaDS5Direct.exe"; Comment: "DualSense USB Wired & PC Bluetooth Control Suite"; Tasks: startmenuicon
Name: "{autodesktop}\SensaDS5Direct"; Filename: "{app}\SensaDS5Direct.exe"; IconFilename: "{app}\SensaDS5Direct.exe"; Comment: "DualSense USB Wired & PC Bluetooth Control Suite"; Tasks: desktopicon

[Run]
Filename: "{app}\SensaDS5Direct.exe"; Description: "Launch SensaDS5Direct"; Flags: nowait postinstall skipifsilent
