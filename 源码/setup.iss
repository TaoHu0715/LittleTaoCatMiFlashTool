[Setup]
; AppName 会被 Inno Setup 用作 AppId，改名会导致无法覆盖升级（变成两个并存安装），保持不动
; 版本号必须与 RomExtractor.csproj 的 Version/InformationalVersion 手工保持一致（当前统一 0.0.3Beta）
AppName=Little Tao Cat Mi Flash Tool
AppVersion=0.0.3Beta
AppPublisher=GENSHIN-HUTAO
DefaultDirName={localappdata}\LittleTaoCatMiFlashTool
; per-user 安装（PrivilegesRequired=lowest）：装/卸全程零 UAC，注册表卸载条目进 HKCU，
; 自卸载的「直接删文件」路线永远可行；驱动等运行时提权由程序内部按需弹 UAC，与安装无关
DefaultGroupName=Little Tao Cat Mi Flash Tool
UninstallDisplayIcon={app}\RomExtractor.exe
; 相对路径以脚本所在目录为基准，换机器/换目录都能直接打包
SetupIconFile=Assets\icon.ico
Compression=lzma2/ultra
SolidCompression=yes
; 不启用 Encryption：Inno 的 Encryption=yes 强制要求 Password，而 Password 是「安装密码」，
; 意味着用户每次安装/升级都得输入，体验代价大于收益。程序逻辑由 obfuscar 混淆保护，
; 包内文件解出后也是混淆过的 DLL。
OutputDir=..\安装包
OutputBaseFilename=LittleTaoCatMiFlashTool_Setup_v0.0.3Beta
PrivilegesRequired=lowest
; x64os = 仅 64 位 x64 系统（等价于旧写法 x64，但不再是弃用值，打包时无警告）
ArchitecturesInstallIn64BitMode=x64os
CloseApplications=force
RestartApplications=no
; 自包含部署（含 .NET 运行时 + Windows App SDK），无需单独安装 Windows App Runtime

; ---- 数字签名（自签名证书，密码为空）----
; 不走 Inno 的 SignTool 逐文件签名：本机 cert.pfx 无法被 X509Certificate2 直载（CSP 兼容问题），
; 旧管线实际形态 = 内层 exe 不签、编译完成后对安装包本体 Set-AuthenticodeSignature
; （证书已导入用户库，thumbprint 2CF5DF9D6700EC9E0676F82E25560F4157946FDF）

[Files]
; 源目录用混淆后的产物：obf-out 是把 Release publish 整体复制后，替换成 Obfuscar 处理过的 RomExtractor.dll
Source: "obf-out\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,publish\*,Mapping.txt"
Source: "obf-out\RomExtractor.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Little Tao Cat Mi Flash Tool"; Filename: "{app}\RomExtractor.exe"
Name: "{autodesktop}\Little Tao Cat Mi Flash Tool"; Filename: "{app}\RomExtractor.exe"
Name: "{autoprograms}\卸载 Little Tao Cat Mi Flash Tool"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\RomExtractor.exe"; Description: "运行 LittleTaoCatMiFlashTool"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; 先杀主程序。⚠️ 绝不能带 /T（杀进程树）：启动密码 5 次全错的自动卸载流程里，卸载器是
; RomExtractor 的子进程，/T 会顺着树把卸载器自己也杀掉（实证：卸载日志戛然而止于 taskkill
; 行，文件注册表全残留）。投屏 scrcpy 等残留子进程由下面一行按安装路径精确收割
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM RomExtractor.exe"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillApp"
; adb/fastboot 只杀本产品目录与 %APPDATA%\RomExtractor 覆盖目录下的（adb server 是 5037
; 单例、进程落在谁家目录就是谁拉起的）；别的工具的 adb 可能正跑着在飞的推送/刷写，
; 按名字全杀会打断人家的操作。scrcpy/RestartAgent 也按路径收割，兜住主程序被强杀后的孤儿
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Get-Process adb,fastboot,scrcpy,RomExtractor,RestartAgent -ErrorAction SilentlyContinue | Where-Object Path -like '{app}\*' | Stop-Process -Force; Get-Process adb,fastboot -ErrorAction SilentlyContinue | Where-Object Path -like ""$env:APPDATA\RomExtractor\*"" | Stop-Process -Force"""; Flags: runhidden; RunOnceId: "KillOurs"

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
