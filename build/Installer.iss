; ============================================================================
;  영상에 자유를 - 교통 관련 영상을 위한 영상 시청툴
;  Inno Setup 6 installer script
;
;  One setup EXE contains:
;    * Self-contained x64 .NET 8 app + x64 FFmpeg/LibVLC/MediaInfo/DirectML/AI models
;    * Self-contained x86 .NET 8 app + x86 FFmpeg/LibVLC/MediaInfo/AI models
;    * Offline Microsoft Visual C++ Redistributable installers (VC++ is installed only when missing)
;
;  The correct architecture is selected automatically on the target PC.
;  Nothing is downloaded during installation.
; ============================================================================

#ifndef SourceRoot
  #define SourceRoot "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\installer"
#endif
#ifndef RedistDir
  #define RedistDir "..\third_party\installer"
#endif
#ifndef LicenseFile
  #define LicenseFile "..\src\FreedomToVideo.App\licenses\GPL-3.0.txt"
#endif
#ifndef IconFile
  #define IconFile "..\src\FreedomToVideo.App\Assets\app.ico"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "영상에 자유를"
#define AppNameEn "Freedom to Video"
#define AppPublisher "김현우"
#define AppExe "FreedomToVideo.exe"
#define ProgId "FreedomToVideo.Video"
#define ProjectProgId "FreedomToVideo.Project"

[Setup]
AppId={{9D3A0E42-6C2B-4F7A-9E51-8B7C4A1D2F63}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} v{#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppNameEn} - Traffic Video Analysis Player
VersionInfoCopyright=Copyright (c) 2026 김현우. GPL-3.0.
DefaultDirName={autopf}\FreedomToVideo
DefaultGroupName={#AppName}
UsePreviousAppDir=no
ChangesAssociations=yes
DisableProgramGroupPage=yes
LicenseFile={#LicenseFile}
OutputDir={#OutputDir}
OutputBaseFilename=FreedomToVideo_Setup
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x86 x64
ArchitecturesInstallIn64BitMode=x64
MinVersion=10.0.14393
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
UninstallDisplayName={#AppName} ({#AppNameEn})

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "바탕 화면 바로 가기 만들기 / Create desktop shortcut"; GroupDescription: "추가 아이콘 / Additional icons"; Flags: unchecked
Name: "associate"; Description: "영상 파일을 Freedom to Video로 열 수 있도록 등록 / Register video file associations"; GroupDescription: "파일 연결 / File associations"; Flags: checkedonce

[Dirs]
; Runtime logs live in the install folder. Grant Modify only on this subfolder so
; a standard user can write diagnostics without making Program Files writable.
Name: "{app}\logs"; Permissions: users-modify

[Files]
; 64-bit application payload
Source: "{#SourceRoot}\x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: Is64BitInstallMode
; 32-bit application payload
Source: "{#SourceRoot}\x86\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: not Is64BitInstallMode

; Offline prerequisite installers (selected architecture only; app already bundles self-contained .NET 8 runtime)
Source: "{#RedistDir}\VC_redist.x64.exe"; DestDir: "{tmp}\redist"; Flags: deleteafterinstall; Check: Is64BitInstallMode
Source: "{#RedistDir}\VC_redist.x86.exe"; DestDir: "{tmp}\redist"; Flags: deleteafterinstall; Check: not Is64BitInstallMode

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKLM; Subkey: "Software\{#AppNameEn}"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\{#AppNameEn}"; ValueType: string; ValueName: "Version"; ValueData: "{#AppVersion}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\{#AppNameEn}"; ValueType: string; ValueName: "License"; ValueData: "GPL-3.0"; Flags: uninsdeletekey

; ---- Windows "Open with" / Default apps registration ----------------------
; Windows 10/11 intentionally requires the user to confirm the default app.
; We register a ProgID, OpenWith entries and Default Apps capabilities; the user
; selects "Freedom to Video" in Settings > Apps > Default apps.
Root: HKLM; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "FreedomToVideo"; ValueData: "Software\FreedomToVideo\Capabilities"; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppNameEn}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Traffic video analysis player"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: """{app}\{#AppExe}"",0"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mp4"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mkv"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".avi"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mov"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".wmv"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".webm"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".m4v"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ts"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mts"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".m2ts"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mpg"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".mpeg"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".h264"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".264"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".h265"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".265"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".hevc"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".tat"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".jdr"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".dav"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".sdv"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".drv"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".sec"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".bvf"; ValueData: "{#ProgId}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\FreedomToVideo\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ftvproj"; ValueData: "{#ProjectProgId}"; Flags: uninsdeletekey; Tasks: associate

Root: HKLM; Subkey: "Software\Classes\{#ProjectProgId}"; ValueType: string; ValueData: "Freedom to Video Project"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\{#ProjectProgId}"; ValueType: string; ValueName: "FriendlyTypeName"; ValueData: "Freedom to Video Project"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\{#ProjectProgId}\DefaultIcon"; ValueType: string; ValueData: """{app}\{#AppExe}"",0"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\{#ProjectProgId}\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" ""%1"""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.ftvproj"; ValueType: string; ValueData: "{#ProjectProgId}"; Flags: uninsdeletevalue uninsdeletekeyifempty; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.ftvproj\OpenWithProgids"; ValueType: string; ValueName: "{#ProjectProgId}"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty; Tasks: associate

Root: HKLM; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueData: "Video file"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: "FriendlyTypeName"; ValueData: "Video file"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\{#ProgId}\DefaultIcon"; ValueType: string; ValueData: """{app}\{#AppExe}"",0"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\{#ProgId}\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" ""%1"""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#AppNameEn}"; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" ""%1"""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".mp4"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".mkv"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".avi"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".mov"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".wmv"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".webm"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".ts"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".h264"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".hevc"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".tat"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".jdr"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".dav"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".ftvproj"; ValueData: ""; Flags: uninsdeletekey; Tasks: associate

Root: HKLM; Subkey: "Software\Classes\.mp4\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.mkv\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.avi\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.mov\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.wmv\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.webm\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.m4v\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.ts\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.mts\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.m2ts\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.mpg\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.mpeg\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.h264\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.264\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.h265\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.265\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.hevc\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.tat\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.jdr\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.dav\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.sdv\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.drv\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.sec\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate
Root: HKLM; Subkey: "Software\Classes\.bvf\OpenWithProgids"; ValueType: string; ValueName: "{#ProgId}"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associate

[Run]
; VC++ runtime (only if missing), then the self-contained app.
Filename: "{tmp}\redist\VC_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Microsoft Visual C++ 2015-2022 x64 재배포 패키지 설치 중..."; Flags: waituntilterminated runhidden; Check: Is64BitInstallMode and NeedsVCRedist64
Filename: "{tmp}\redist\VC_redist.x86.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Microsoft Visual C++ 2015-2022 x86 재배포 패키지 설치 중..."; Flags: waituntilterminated runhidden; Check: (not Is64BitInstallMode) and NeedsVCRedist32
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallDelete]
Type: filesandordirs; Name: "{app}\runtime"
Type: filesandordirs; Name: "{app}\licenses"
Type: filesandordirs; Name: "{app}\logs"

[Code]
function RegDwordIsOne(RootKey: Integer; const SubKey, ValueName: string): Boolean;
var
  Value: Cardinal;
begin
  Result := RegQueryDWordValue(RootKey, SubKey, ValueName, Value) and (Value = 1);
end;

function NeedsVCRedist64: Boolean;
begin
  Result := not RegDwordIsOne(HKLM64, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64', 'Installed');
end;

function NeedsVCRedist32: Boolean;
begin
  Result := not RegDwordIsOne(HKLM32, 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x86', 'Installed');
end;
