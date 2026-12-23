; OK-Manager full installer. Built by tools\build-release.ps1, which passes:
;   /DAppVersion=1.2.3 /DAppNumericVersion=1.2.3 /DSourceDir=<publish dir> /DOutputDir=<dist> /DOutputBaseName=<name>
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion AppVersion
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef OutputBaseName
  #define OutputBaseName "OK-Manager-v" + AppVersion + "-setup"
#endif

#define AppName "OK-Manager"
#define AppExe "ScriptManager.App.exe"

[Setup]
; Fixed id: upgrades and the uninstall entry stay the same across versions.
AppId={{6C1E4E37-4D57-4C31-9B0F-0A6E5E1C9A27}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=ok-oldking
AppPublisherURL=https://github.com/ok-oldking/ok-manager
AppSupportURL=https://github.com/ok-oldking/ok-manager/issues
AppUpdatesURL=https://github.com/ok-oldking/ok-manager/releases
VersionInfoVersion={#AppNumericVersion}
; The app runs as administrator and keeps its data (installed projects, state.json, logs) next to the exe,
; so the default is a plain folder outside Program Files. The user can pick another folder.
PrivilegesRequired=admin
DefaultDirName={sd}\OK-Manager
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseName}
SetupIconFile=..\src\ScriptManager.App\Assets\ok-manager.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

; The Simplified / Traditional Chinese translations are not part of every Inno Setup install,
; so use them from wherever they exist and fall back to English.
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
  #define ChineseSimplifiedIsl "compiler:Languages\ChineseSimplified.isl"
#elif FileExists(AddBackslash(CompilerPath) + "Languages\Unofficial\ChineseSimplified.isl")
  #define ChineseSimplifiedIsl "compiler:Languages\Unofficial\ChineseSimplified.isl"
#elif FileExists(AddBackslash(SourcePath) + "ChineseSimplified.isl")
  #define ChineseSimplifiedIsl AddBackslash(SourcePath) + "ChineseSimplified.isl"
#endif

#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseTraditional.isl")
  #define ChineseTraditionalIsl "compiler:Languages\ChineseTraditional.isl"
#elif FileExists(AddBackslash(CompilerPath) + "Languages\Unofficial\ChineseTraditional.isl")
  #define ChineseTraditionalIsl "compiler:Languages\Unofficial\ChineseTraditional.isl"
#elif FileExists(AddBackslash(SourcePath) + "ChineseTraditional.isl")
  #define ChineseTraditionalIsl AddBackslash(SourcePath) + "ChineseTraditional.isl"
#endif

[Languages]
#ifdef ChineseSimplifiedIsl
Name: "chinesesimplified"; MessagesFile: "{#ChineseSimplifiedIsl}"
#endif
#ifdef ChineseTraditionalIsl
Name: "chinesetraditional"; MessagesFile: "{#ChineseTraditionalIsl}"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
english.LocalizedAppName=OK-Manager
#ifdef ChineseSimplifiedIsl
chinesesimplified.LocalizedAppName=OK脚本管家
#endif
#ifdef ChineseTraditionalIsl
chinesetraditional.LocalizedAppName=OK腳本管家
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{cm:LocalizedAppName}"; Filename: "{app}\{code:ManagerHost}"; WorkingDir: "{app}"
Name: "{autodesktop}\{cm:LocalizedAppName}"; Filename: "{app}\{code:ManagerHost}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{code:ManagerHost}"; Description: "{cm:LaunchProgram,{cm:LocalizedAppName}}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
; Remove Windows auto-start scheduled task if registered.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""OK-Manager-AutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveAutoStartTask"

[UninstallDelete]
; Leftovers of in-app updates. User data (installed\, downloads\, logs\, state.json) is kept.
Type: files; Name: "{app}\*.old"
Type: files; Name: "{app}\update-cleanup.txt"

[Code]
// Probe the export, not the OS version. Serviced Windows 10 builds can have it.
// Setup runs before CoreCLR and chooses only the shortcuts and initial launch.
function KernelModule(Name: String): THandle;
  external 'GetModuleHandleW@kernel32.dll stdcall';
function FindExport(Module: THandle; Name: AnsiString): THandle;
  external 'GetProcAddress@kernel32.dll stdcall';

function ManagerHost(Param: String): String;
var
  Kernel: THandle;
begin
  Result := '{#AppExe}';
  Kernel := KernelModule('kernel32.dll');
  if (Kernel <> 0) and (FindExport(Kernel, 'QueueUserAPC2') = 0) then
    Result := 'ScriptManager.App.Compat.exe';
end;
