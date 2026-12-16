[Setup]
; 公共负载模板；根目录打包脚本默认据此分别生成 x64 / ARM64 两个安装器。
; 显示名称可更新；显式固定旧版本默认生成的 AppId，确保覆盖升级到已有安装。
; AppVersion 与 RomExtractor.csproj 的 InformationalVersion 保持一致，打包脚本会检查。
AppName=Little TaoCat Mi Flash Tool
AppId=Little Tao Cat Mi Flash Tool
AppVersion=0.0.5Beta
AppPublisher=Little TaoCat Mi Flash Tool
DefaultDirName={localappdata}\LittleTaoCatMiFlashTool
; per-user 安装（PrivilegesRequired=lowest）：装/卸全程零 UAC，注册表卸载条目进 HKCU，
; 自卸载的「直接删文件」路线永远可行；驱动等运行时提权由程序内部按需弹 UAC，与安装无关
DefaultGroupName=Little TaoCat Mi Flash Tool
UninstallDisplayIcon={app}\RomExtractor.exe
; 相对路径以脚本所在目录为基准，换机器/换目录都能直接打包
SetupIconFile=Assets\icon.ico
Compression=lzma2/ultra
SolidCompression=yes
; 不启用 Encryption：Inno 的 Encryption=yes 强制要求 Password，而 Password 是「安装密码」，
; 意味着用户每次安装/升级都得输入，体验代价大于收益。程序逻辑由 obfuscar 混淆保护，
; 包内文件解出后也是混淆过的 DLL。
OutputDir=..\安装包
OutputBaseFilename=LittleTaoCatMiFlashTool_Setup_v0.0.5Beta_x64_ARM64
PrivilegesRequired=lowest
; 只接收 x64 / ARM64；根据原生系统架构选择负载，不受安装器自身的仿真架构影响。
ArchitecturesAllowed=x64os arm64
ArchitecturesInstallIn64BitMode=x64os arm64
MinVersion=10.0.17763
CloseApplications=force
RestartApplications=no
; 自包含部署（含 .NET 运行时 + Windows App SDK），无需单独安装 Windows App Runtime

; ---- 数字签名（自签名证书，密码为空）----
; 不走 Inno 的 SignTool 逐文件签名：本机 cert.pfx 无法被 X509Certificate2 直载（CSP 兼容问题），
; 旧管线实际形态 = 内层 exe 不签、编译完成后对安装包本体 Set-AuthenticodeSignature
; （证书已导入用户库，thumbprint 2CF5DF9D6700EC9E0676F82E25560F4157946FDF）

[Files]
; 打包脚本先校验两套自包含负载，再将字节相同的文件提取到 common，仅压缩/分发一次。
Source: "installer-payload\common\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,Mapping.txt"
Source: "installer-payload\x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,Mapping.txt"; Check: not IsArm64
Source: "installer-payload\arm64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,Mapping.txt"; Check: IsArm64

[Icons]
Name: "{autoprograms}\Little TaoCat Mi Flash Tool"; Filename: "{app}\RomExtractor.exe"
Name: "{autodesktop}\Little TaoCat Mi Flash Tool"; Filename: "{app}\RomExtractor.exe"
Name: "{autoprograms}\卸载 Little TaoCat Mi Flash Tool"; Filename: "{uninstallexe}"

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
; 清理架构专属 USB 库，避免跨架构迁移或覆盖安装留下旧文件。
Type: filesandordirs; Name: "{app}\tools\native"

[UninstallDelete]
Type: files; Name: "{app}\crash.log"
Type: filesandordirs; Name: "{app}\data"
Type: dirifempty; Name: "{app}"

[Code]
function InitializeSetup: Boolean;
var
  ResultCode: Integer;
begin
  // 独立的 x64 辅助进程使用 Windows 11 ARM 的系统仿真；驱动仍须原生 ARM64。
  if IsArm64 and (GetWindowsVersion < $0A0055F0) then
  begin
    MsgBox('ARM64 版本需要 Windows 11 或更高版本。', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM RomExtractor.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;
