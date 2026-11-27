#ifndef MyArch
  #define MyArch "x64"
#endif
#ifndef MyVersion
  #define MyVersion "1.0.0-beta.2"
#endif
#ifndef MyFileVersion
  #define MyFileVersion "1.0.0.1"
#endif
#ifndef MySourceRoot
  #error Build using installer/build-release.ps1 to provide verified source files.
#endif
#ifndef MyOutputDir
  #error Build using installer/build-release.ps1 to provide an output directory.
#endif

[Setup]
AppId={{C5D5410A-49D2-4C56-B61E-30E478F2BFD6}
AppName=Glacier
AppVersion={#MyVersion}
AppPublisher=Glacier
VersionInfoVersion={#MyFileVersion}
VersionInfoProductVersion={#MyFileVersion}
VersionInfoTextVersion={#MyVersion}
VersionInfoProductTextVersion={#MyVersion}
AppPublisherURL=https://github.com/BENALI-Islam/Glacier
AppSupportURL=https://github.com/BENALI-Islam/Glacier/issues
MinVersion=10.0.22621
LicenseFile={#MySourceRoot}\INSTALLATION-TERMS.txt
DefaultDirName={localappdata}\Programs\Glacier
DefaultGroupName=Glacier
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir={#MyOutputDir}
OutputBaseFilename=Glacier-Setup-{#MyVersion}-{#MyArch}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
SetupIconFile={#MySourceRoot}\src\Glacier.App\Assets\Glacier.ico
UninstallDisplayIcon={app}\Glacier.App.exe
SetupLogging=yes
#if MyArch == "x64"
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "defaultmanager"; Description: "Make Glacier my default file manager"; GroupDescription: "Windows integration:"; Flags: unchecked
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#MySourceRoot}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.log,*.dmp"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Glacier"; Filename: "{app}\Glacier.App.exe"
Name: "{autodesktop}\Glacier"; Filename: "{app}\Glacier.App.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Glacier.Config.exe"; Parameters: "--enable-default"; Tasks: defaultmanager; Flags: runhidden waituntilterminated
Filename: "{app}\Glacier.App.exe"; Description: "Launch Glacier"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\Glacier.Config.exe"; Parameters: "--disable-default"; Flags: runhidden waituntilterminated; RunOnceId: "RestoreExplorerDefaults"

[Code]
function InitializeSetup(): Boolean;
begin
  Result := True;
  if not IsWin64 then
  begin
    MsgBox('Glacier requires 64-bit Windows 11.', mbError, MB_OK);
    Result := False;
  end;
end;
