[Setup]
; AppName 会被 Inno Setup 用作 AppId，改名会导致无法覆盖升级（变成两个并存安装），保持不动
AppName=Little Tao Cat Mi Flash Tool
AppVersion=1.2.3
AppPublisher=LittleTaoCat
DefaultDirName={autopf}\LittleTaoCatMiFlashTool
DefaultGroupName=Little Tao Cat Mi Flash Tool
UninstallDisplayIcon={app}\RomExtractor.exe
; 相对路径以脚本所在目录为基准，换机器/换目录都能直接打包
SetupIconFile=Assets\icon.ico
Compression=lzma2/ultra
SolidCompression=yes
OutputDir=..\安装包
OutputBaseFilename=LittleTaoCatMiFlashTool_Setup_v1.2.3
PrivilegesRequired=admin
; x64os = 仅 64 位 x64 系统（等价于旧写法 x64，但不再是弃用值，打包时无警告）
ArchitecturesInstallIn64BitMode=x64os
CloseApplications=force
RestartApplications=no
; 自包含部署（含 .NET 运行时 + Windows App SDK），无需单独安装 Windows App Runtime

[Files]
Source: "bin\Release\net8.0-windows10.0.19041.0\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{autoprograms}\Little Tao Cat Mi Flash Tool"; Filename: "{app}\RomExtractor.exe"
Name: "{autodesktop}\Little Tao Cat Mi Flash Tool"; Filename: "{app}\RomExtractor.exe"
Name: "{autoprograms}\卸载 Little Tao Cat Mi Flash Tool"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\RomExtractor.exe"; Description: "运行 LittleTaoCatMiFlashTool"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM RomExtractor.exe /T"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillApp"

[InstallDelete]
; 清理旧版遗留的散装运行时产物
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.winmd"
Type: files; Name: "{app}\*.pri"
Type: files; Name: "{app}\*.pdb"
Type: filesandordirs; Name: "{app}\publish_sc"
Type: filesandordirs; Name: "{app}\NpuDetect"
Type: filesandordirs; Name: "{app}\Microsoft.UI.Xaml"
Type: files; Name: "{app}\WindowsAppRuntime.png"
; 旧版 76 个语言资源目录（af-ZA、zh-CN 等，均含连字符，新部署无此类目录）
Type: filesandordirs; Name: "{app}\*-*"
; 旧版误打包的 tools 嵌套副本（纯冗余，约 65MB，新部署已移除）
Type: filesandordirs; Name: "{app}\tools\tools"

[UninstallDelete]
Type: files; Name: "{app}\crash.log"
Type: filesandordirs; Name: "{app}\data"
Type: dirifempty; Name: "{app}"

[Code]
function InitializeSetup: Boolean;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM RomExtractor.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;
