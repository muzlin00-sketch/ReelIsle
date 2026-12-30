; 片屿 ReelIsle —— Inno Setup 安装包脚本
; 由 scripts/build-installer.ps1 调用，不要直接双击运行（需要 /D 传入源码目录）。
;
; 设计要点：
;   1. 独立 AppId，默认装到 %LOCALAPPDATA%\Programs\ReelIsle；与旧版 Jvedio 安装并存，
;      不覆盖、不卸载、不关闭旧版（升级回滚点仍在）。旧数据由新版首次启动时复制导入。
;   2. 程序要在自己目录下写 data\（库、封面、日志），装进 Program Files 就得管理员权限才能跑。
;   3. 卸载只删安装器放进去的文件，不删 data\：用户的影片库和封面在里面，误删代价太大；
;      也不碰旧 Jvedio 安装目录与旧卸载项。
;   4. 未签名，首次运行会弹 SmartScreen，README 里写了怎么过。

#define AppName "ReelIsle"
#define AppDisplayName "片屿 ReelIsle"
#define AppPublisher "muzlin00-sketch"
#define AppUrl "https://github.com/muzlin00-sketch/ReelIsle"
; 版本号可由 build-installer.ps1 用 /DAppVersion=... 覆盖，所以必须用 ifndef 包住：
; ISPP 里命令行 /D 只是"先定义"，脚本里再 #define 一次会把它盖掉。
; AppVersion 为四段文件版本（如 2026.12.0.0），同时写入安装包的 VersionInfoVersion，
; 在线更新 appcast 的版本号取自安装包 PE FileVersion；发布包与安装包文件名用短版本。
#ifndef AppVersion
  #define AppVersion "2026.12.2.0"
#endif
#ifndef ShortVersion
  #define ShortVersion "2026.12.2"
#endif

#ifndef SourceDir
  #define SourceDir "..\..\release\_stage_installer"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\release"
#endif

[Setup]
; 独立的新 AppId（旧 Jvedio 是 {8C2A5F41-6B7D-4E93-A2C5-1D9F3E7B8A64}）：
; 控制面板里是独立产品，安装/卸载都不会动旧安装，新 AppId 只能用于本产品自身的覆盖升级。
AppId={{B4E7C9A2-3F61-4D8A-9C52-6E1F0D7A8B93}
AppName={#AppDisplayName}
AppVersion={#AppVersion}
AppVerName={#AppDisplayName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
VersionInfoVersion={#AppVersion}
VersionInfoDescription={#AppDisplayName} 安装程序
VersionInfoProductName={#AppDisplayName}
VersionInfoProductVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppDisplayName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename=ReelIsle-{#ShortVersion}-setup-win-x64
SetupIconFile=reelisle.ico
UninstallDisplayIcon={app}\ReelIsle.exe
UninstallDisplayName={#AppDisplayName} {#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AllowNoIcons=yes
; 排障用：无论成功失败都写安装日志到 %TEMP%\Setup Log*.txt
SetupLogging=yes
; 不碰用户正在运行的实例（Restart Manager 会尝试关闭占用文件的进程）；旧版 Jvedio 同样不碰
CloseApplications=no
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 覆盖升级时保留用户配置文件与主题设置；程序数据在 data\ 下，本安装包不包含也不会触碰。
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "config.ini,Data\theme.json"; Flags: ignoreversion recursesubdirs createallsubdirs
; 仅在首次安装（文件不存在）时写入默认配置。
Source: "{#SourceDir}\config.ini"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "{#SourceDir}\Data\theme.json"; DestDir: "{app}\Data"; Flags: onlyifdoesntexist uninsneveruninstall

[Icons]
Name: "{group}\{#AppDisplayName}"; Filename: "{app}\ReelIsle.exe"; Comment: "启动 {#AppDisplayName}"
Name: "{group}\卸载 {#AppDisplayName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppDisplayName}"; Filename: "{app}\ReelIsle.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ReelIsle.exe"; Description: "{cm:LaunchProgram,{#AppDisplayName}}"; Flags: nowait postinstall skipifsilent

[Code]
function DotNetRelease(): Cardinal;
var
  release: Cardinal;
  ok: Boolean;
begin
  release := 0;
  try
    if IsWin64 then
      ok := RegQueryDWordValue(HKLM64, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', release)
    else
      ok := RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', release);
  except
    ok := False;
  end;
  if ok then
    Result := release
  else
    Result := 0;
end;

// 只做提示，不做拦截：装完再补 .NET 也能用，别让用户卡在安装这一步
function InitializeSetup(): Boolean;
begin
  Result := True;
  // 4.7.2 对应 Release = 461808；Windows 10 1803 及以上系统自带
  if DotNetRelease() < 461808 then
    MsgBox('没有检测到 .NET Framework 4.7.2 或更高版本。' + #13#10 +
           '片屿 ReelIsle 需要它才能运行（Windows 10 1803 及以上的系统自带）。' + #13#10#13#10 +
           '安装会继续，装好 .NET 之后即可启动。',
           mbInformation, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  installDir: String;
begin
  if CurStep = ssInstall then begin
    installDir := ExpandConstant('{app}');
    // 程序运行时会往自己的目录写 data\，装在 Program Files 下会因权限失败
    if Pos(Lowercase(ExpandConstant('{commonpf}')), Lowercase(installDir)) = 1 then
      MsgBox('当前安装目录在 Program Files 下，程序运行时可能因为权限问题无法保存数据（data 目录）。' + #13#10 +
             '建议改装到默认位置：' + ExpandConstant('{localappdata}') + '\Programs\ReelIsle。',
             mbInformation, MB_OK);
  end;
end;
