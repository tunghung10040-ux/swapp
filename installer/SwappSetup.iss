#define AppVersion "1.0"
#define AppName "Swapp"
#define AppExe "Swapp.exe"
#define ReleaseDir "C:\Swapp-Release"

[Setup]
AppId={{7E25D2E7-5C0C-4CF1-9D6D-SWAPP10000001}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Swapp
AppPublisherURL=https://github.com/KnifeLemon/Filee
DefaultDirName={autopf}\Swapp
DefaultGroupName=Swapp
OutputDir=C:\Swapp-Installer
OutputBaseFilename=Swapp-Setup-v1.0
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=lowest
SetupIconFile=C:\Users\tungh\Filee\src\Filee.App\Assets\Icons\swapp.ico
UninstallDisplayIcon={app}\Swapp.exe
LicenseFile=C:\Users\tungh\Filee\LICENSE

[Types]
Name: full; Description: Full installation
Name: compact; Description: Compact installation
Name: custom; Description: Custom installation; Flags: iscustom

[Components]
Name: core; Description: Swapp Core (Images, PDF, Office, Archives); Types: full compact custom; Flags: fixed
Name: libreoffice; Description: Old and rare office formats (downloads about 420 MB, uses 1.3 GB); Types: full
Name: ffmpeg; Description: Video and audio (downloads about 105 MB, uses 270 MB); Types: full

[InstallDelete]
; Engines the earlier installers put next to the app. Swapp now downloads them into the user's own folder.
Type: filesandordirs; Name: "{app}\engines\libreoffice"
Type: filesandordirs; Name: "{app}\engines\jre"
Type: filesandordirs; Name: "{app}\engines\ffmpeg"
Type: filesandordirs; Name: "{app}\engines\rhwp"

[Files]
; Only 7-Zip is shipped.
Source: "{#ReleaseDir}\*"; DestDir: "{app}"; Excludes: "\engines\libreoffice,\engines\jre,\engines\ffmpeg,\engines\rhwp,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: core

[Icons]
Name: "{group}\Swapp"; Filename: "{app}\Swapp.exe"
Name: "{userdesktop}\Swapp"; Filename: "{app}\Swapp.exe"; Tasks: desktopicon

[Tasks]
Name: desktopicon; Description: Create a desktop shortcut; Flags: unchecked
Name: startup; Description: Start Swapp when Windows starts

[Registry]
Root: HKCU; Subkey: "Software\Classes\*\shell\Swapp"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Convert with Swapp"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\Swapp"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\Swapp.exe,0"
Root: HKCU; Subkey: "Software\Classes\*\shell\Swapp\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Swapp.exe"" --convert ""%1"""

; Start with Windows: ticked by default, and the switch in Swapp's settings reads and changes this same value.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Swapp"; ValueData: """{app}\Swapp.exe"" --background"; Flags: uninsdeletevalue; Tasks: startup
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Swapp"; Flags: deletevalue; Tasks: not startup

[Run]
; Swapp downloads the ticked packs itself: progress window, checksum check, proper unpacking.
Filename: "{app}\Swapp.exe"; Parameters: "--install-engines={code:EngineList}"; Description: "Open Swapp and download the selected packs"; Flags: nowait postinstall skipifsilent

[Code]
function EngineList(Param: String): String;
begin
  Result := '';
  if WizardIsComponentSelected('libreoffice') then
    Result := 'libreoffice';
  if WizardIsComponentSelected('ffmpeg') then begin
    if Result <> '' then
      Result := Result + ',';
    Result := Result + 'ffmpeg';
  end;
end;
