; Инсталлятор DaVinciSync (Inno Setup 6).
; Собирается скриптом build.cmd после dotnet publish в artifacts\publish.

#define AppName "DaVinciSync"
#ifndef AppVersion
  #define AppVersion "0.3.6"
#endif
#define AppExe "DaVinciSync.exe"

[Setup]
AppId={{6F2B1C8E-4D7A-4E9B-9C3F-2A5D8E1B7C40}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=BD
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Установка для текущего пользователя, без прав администратора
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts\installer
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\src\DaVinciSync.App\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать значок на рабочем столе"; GroupDescription: "Дополнительно:"

[Files]
Source: "..\artifacts\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "Запустить {#AppName}"; Flags: nowait postinstall skipifsilent

; Настройки и база учёта (%LOCALAPPDATA%\DaVinciSync) при удалении программы
; сохраняются, чтобы повторная установка не потеряла проекты и историю _OLD.
