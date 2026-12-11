; InkWeaver v3 Official Inno Setup Installer Script

#define MyAppName "InkWeaver v3"
#define MyAppShortName "InkWeaver"
#define MyAppVersion "3.0.0"
#define MyAppPublisher "Lord Sattu"
#define MyAppURL "https://github.com/Lord-Sattu/InkWeaver"
#define MyAppExeName "StudySuit.PdfReader.exe"

[Setup]
AppId={{8F4B9A2C-3E71-4C84-A91B-5D2E7F3C0A30}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} ({#MyAppVersion})
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppShortName}
DefaultGroupName={#MyAppShortName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=InkWeaver-v3-Setup
SetupIconFile=..\src\StudySuit.PdfReader\Assets\InkWeaver.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "docassoc"; Description: "Register InkWeaver v3 in Windows 'Open with' menu for .pdf, .pptx, and .ppt files"; GroupDescription: "File Integration:"

[Files]
Source: "_staging_app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppShortName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autoprograms}\{#MyAppShortName}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppShortName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\InkWeaver.Document"; ValueType: string; ValueName: ""; ValueData: "InkWeaver Document"; Flags: uninsdeletekey; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\InkWeaver.Document\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\InkWeaver.Document\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: none; ValueName: "InkWeaver.Document"; Flags: uninsdeletevalue; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\.pptx\OpenWithProgids"; ValueType: none; ValueName: "InkWeaver.Document"; Flags: uninsdeletevalue; Tasks: docassoc
Root: HKA; Subkey: "Software\Classes\.ppt\OpenWithProgids"; ValueType: none; ValueName: "InkWeaver.Document"; Flags: uninsdeletevalue; Tasks: docassoc

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
