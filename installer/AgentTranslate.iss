#ifndef AppVersion
  #define AppVersion "0.2.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\release\build-tmp\publish-singlefile"
#endif

#ifndef OutputDir
  #define OutputDir "..\release"
#endif

[Setup]
AppId={{8D6E4A29-9B5C-4D2B-A1E3-7C8F62409E11}
AppName=AgentTranslate
AppVersion={#AppVersion}
AppPublisher=AgentTranslate Contributors
AppSupportURL=https://github.com/TClizha/agent-translate
DefaultDirName={localappdata}\Programs\AgentTranslate
DefaultGroupName=AgentTranslate
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
AppMutex=Local\AgentTranslate_SingleInstance_Mutex
OutputDir={#OutputDir}
OutputBaseFilename=AgentTranslate-v{#AppVersion}-win-x64-setup
SetupIconFile=..\src\TranslateApp\Assets\app.ico
UninstallDisplayIcon={app}\AgentTranslate.exe
LicenseFile=SETUP-LICENSE.txt
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional tasks:"; Flags: unchecked
Name: "autostart"; Description: "Launch AgentTranslate automatically when signing in to Windows"; GroupDescription: "Additional tasks:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\AgentTranslate.exe"; DestDir: "{app}"; Flags: replacesameversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\AgentTranslate"; Filename: "{app}\AgentTranslate.exe"
Name: "{autodesktop}\AgentTranslate"; Filename: "{app}\AgentTranslate.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AgentTranslate"; ValueData: """{app}\AgentTranslate.exe"""; Tasks: autostart

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RegVal: String;
  ExpectedExe: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AgentTranslate', RegVal) then
    begin
      ExpectedExe := '"' + ExpandConstant('{app}\AgentTranslate.exe') + '"';
      if CompareText(Trim(RegVal), ExpectedExe) = 0 then
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AgentTranslate');
    end;
  end;
end;

[Run]
Filename: "{app}\AgentTranslate.exe"; Description: "Launch AgentTranslate"; Flags: nowait postinstall skipifsilent
