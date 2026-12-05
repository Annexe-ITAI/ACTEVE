[Setup]
AppId={#AppKey}
AppName={#AppTitle}
AppVersion={#AppVersion}
AppPublisher=ACTEVE
DefaultDirName={localappdata}\Programs\{#AppKey}
DefaultGroupName={#AppTitle}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#ReleaseFolder}
OutputBaseFilename={#OutputName}
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
[Files]
Source: "{#SourceFolder}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
[Icons]
Name: "{group}\{#AppTitle}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppTitle}"; Flags: nowait postinstall skipifsilent
#if AppKey == "ACTEVE.Client.Avalonia"
[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "ACTEVE.Avalonia"; Flags: dontcreatekey uninsdeletevalue
#endif
