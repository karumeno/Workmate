#ifndef PublishRoot
  #define PublishRoot "..\outputs\Workmate-Desktop-win-x64-DotNet8"
#endif

[Setup]
AppId={{B710AC3F-0858-4CC2-B52C-87AFC234C93E}
AppName=Workmate
AppVersion=0.0.124
AppPublisher=Workmate
VersionInfoVersion=0.0.124.0
VersionInfoTextVersion=0.0.124
VersionInfoCompany=Workmate
DefaultDirName={localappdata}\Workmate
DisableDirPage=no
DefaultGroupName=Workmate
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\outputs\Workmate-Installer
OutputBaseFilename=Workmate-0.0.124-Setup-zh-CN-x64
SetupIconFile=..\src\Workmate.App\Assets\Workmate.ico
UninstallDisplayIcon={app}\Workmate.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
Uninstallable=yes
UsePreviousAppDir=yes
ShowLanguageDialog=no
UsePreviousLanguage=no

[Languages]
Name: "zhcn"; MessagesFile: "ChineseSimplified.isl"

[Files]
Source: "{#PublishRoot}\*"; DestDir: "{app}"; Excludes: "*.pdb,DotNet8\workmate-legacy-cleanup.iss"; Flags: ignoreversion recursesubdirs createallsubdirs

[Dirs]
Name: "{app}"
Name: "{app}\Data"; Flags: uninsneveruninstall
Name: "{app}\Attachment"; Flags: uninsneveruninstall

[Icons]
Name: "{autodesktop}\Workmate"; Filename: "{app}\Workmate.exe"; WorkingDir: "{app}"
Name: "{autoprograms}\Workmate\Workmate"; Filename: "{app}\Workmate.exe"; WorkingDir: "{app}"

[Code]
procedure RemoveLegacyRuntimeFile(RelativePath: String);
var
  Target, Parent: String;
begin
  Target := ExpandConstant('{app}\') + RelativePath;
  if FileExists(Target) then
  begin
    if DeleteFile(Target) then
    begin
      Parent := ExtractFileDir(RelativePath);
      if Parent <> '' then
        RemoveDir(ExpandConstant('{app}\') + Parent);
    end
    else
      Log('Could not remove older .NET runtime file: ' + Target);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep <> ssPostInstall then
    exit;
  if not FileExists(ExpandConstant('{app}\coreclr.dll')) and
     not FileExists(ExpandConstant('{app}\hostfxr.dll')) then
    exit;
  #include PublishRoot + "\DotNet8\workmate-legacy-cleanup.iss"
end;

[Run]
Filename: "{app}\Workmate.exe"; Description: "运行 Workmate"; Flags: nowait postinstall skipifsilent runasoriginaluser
