; The outer client installer never installs, starts or removes a Unified host.
; PackageRoot contains either the client alone or Unified's composed full tree.
[Setup]
AppId={{AE6C818B-CE43-4F1D-ABBE-0D6A1EE4F811}
AppName=Amplifier for Windows
AppVersion={#ProductVersion}
AppPublisher=Amplifier contributors
DefaultDirName={localappdata}\Programs\Amplifier
DefaultGroupName=Amplifier
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir={#ArtifactDirectory}
OutputBaseFilename={#ArtifactName}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\Amplifier.exe
AppMutex=Local\Microsoft.Amplifier.Windows
CloseApplications=no
RestartApplications=no
SetupLogging=yes

[Files]
#include FileList

[Icons]
Name: "{userprograms}\Amplifier"; Filename: "{app}\Amplifier.exe"; WorkingDir: "{app}"

[Registry]
Root: HKCU; Subkey: "Software\Amplifier\WindowsClient"; ValueType: string; ValueName: "PackageKind"; ValueData: "{#PackageKind}"; Flags: uninsdeletevalue uninsdeletekeyifempty

[Run]
Filename: "{app}\Amplifier.exe"; Description: "Open Amplifier"; Flags: nowait postinstall skipifsilent

[Code]
function InitializeSetup(): Boolean;
var PreviousKind: String;
begin
  Result := True;
  { A client-only update must not silently retain an older full-package helper. }
  if ('{#PackageKind}' = 'client-only') and
     RegQueryStringValue(HKCU, 'Software\Amplifier\WindowsClient', 'PackageKind', PreviousKind) and
     (PreviousKind = 'full') then begin
    MsgBox('Remove the existing Amplifier app first to switch to the client-only package. Your connections, chats and installed host will be kept.', mbInformation, MB_OK);
    Result := False;
  end;
end;
