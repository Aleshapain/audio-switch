#define AppVersion "0.2.0"

[Setup]
AppId={{39FAF68A-830A-4C5B-AE62-F92AC191004E}
AppName=Audio Switch
AppVersion={#AppVersion}
AppPublisher=Aleshapain
AppPublisherURL=https://github.com/Aleshapain/audio-switch
AppSupportURL=https://github.com/Aleshapain/audio-switch/issues
DefaultDirName={localappdata}\Programs\AudioSwitch
DefaultGroupName=Audio Switch
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
MinVersion=10.0.17134
UninstallDisplayIcon={app}\AudioSwitch.exe
AppMutex=Local\AudioSwitchPanel-Calmi
Compression=lzma2
SolidCompression=yes
OutputDir=dist
OutputBaseFilename=AudioSwitch-Setup-{#AppVersion}-win-x64
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.StartWithWindows=Start Audio Switch in the system tray when I sign in
russian.StartWithWindows=Запускать Audio Switch в трее при входе в Windows
english.LaunchApp=Start Audio Switch
russian.LaunchApp=Запустить Audio Switch

[Tasks]
Name: "autostart"; Description: "{cm:StartWithWindows}"; Flags: unchecked

[Files]
Source: "dist\AudioSwitch.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "dist\SoundVolumeCommandLine\svcl.exe"; DestDir: "{app}\SoundVolumeCommandLine"; Flags: ignoreversion
Source: "dist\SoundVolumeCommandLine\svcl.chm"; DestDir: "{app}\SoundVolumeCommandLine"; Flags: ignoreversion
Source: "dist\SoundVolumeCommandLine\readme.txt"; DestDir: "{app}\SoundVolumeCommandLine"; Flags: ignoreversion

[Icons]
Name: "{group}\Audio Switch"; Filename: "{app}\AudioSwitch.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AudioSwitch"; ValueData: """{app}\AudioSwitch.exe"" --tray"; Tasks: autostart; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "AudioSwitch"; Tasks: not autostart; Check: InstalledAutoStart; Flags: deletevalue

[Run]
Filename: "{app}\AudioSwitch.exe"; Parameters: "--tray"; Description: "{cm:LaunchApp}"; Flags: postinstall nowait skipifsilent

[Code]
function InstalledAutoStart: Boolean;
var
  Command: String;
begin
  Result := RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AudioSwitch', Command)
    and (CompareText(Command, '"' + ExpandConstant('{app}\AudioSwitch.exe') + '" --tray') = 0);
end;
