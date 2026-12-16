# Windows 64 位安装包

正式应用使用 WinUI 3 与 .NET 10，并以自包含方式发布；用户不需要单独安装 .NET 运行时。不支持 32 位 Windows。安装器按主程序架构分为 x64 与 ARM64 两个版本，请按电脑架构选择。

| 系统 | 安装内容 | 最低要求 |
| --- | --- | --- |
| Intel / AMD x64 | x64 WinUI 3 / .NET 10 主程序和工具链 | Windows 10 1809（版本 17763） |
| Windows ARM64 | 原生 ARM64 WinUI 3 / .NET 10 主程序和工具链 | Windows 11（版本 22000） |

ADB / Fastboot 保持现有 MeowArch 版本；scrcpy、镜像处理与 QDL 等独立辅助程序保留现有 x86/x64 构建，在 Windows 11 ARM64 上依赖系统仿真。没有将这些程序标记为 ARM64 原生。组件在线更新仍按现有独立工具架构选择，不会覆盖 ARM64 主进程的 USB 库。

ARM64 主进程的 libusb 位于 `tools/native/arm64/`，来源、版本和 SHA-256 见同目录 `source.json`；x64 主进程和独立 scrcpy 工具继续使用原有 `tools/platform-tools/libusb-1.0.dll`。发布时逐项检查两套主程序、运行时和 WebView2 的 PE 架构，并校验安装器每种架构的文件选择与原始完整负载一致。

USB / 9008 驱动必须与 Windows 原生架构一致，系统仿真不能替代 ARM64 内核驱动。ARM64 电脑上的“安装驱动”会提示自行安装设备厂商提供的签名 ARM64 驱动，不运行内置 OPLUS 驱动包。已有适配驱动的设备仍可进行检测和操作。

该发布机为 x64；交叉编译、负载架构与离线回归不等同于 ARM64 真机验收。ARM64 上的实际 USB 连接、9008 驱动及各辅助工具仍需在相应电脑和设备上验证。

构建两套程序并分别生成安装器：

~~~powershell
.\package-original-winui3.ps1 -Workspace (Get-Location).Path
.\scripts\Test-ArchitecturePackage.ps1 -ReleaseDirectory .\release_winui3_<时间> -ExpectedDotNetMajor 10
~~~

发布目录的 `app/` 是 x64 完整负载，`app-arm64/` 是 ARM64 完整负载；`installer-payload/common/` 只包含两者字节相同的文件，另外两个目录保存架构差异。每个安装器只打入公共文件和自身架构文件，名称分别以 `_x64.exe` 和 `_arm64.exe` 结尾，安装时拒绝不匹配的系统架构。便携版也按架构分别提供。

仅重新打包已验证的发布文件，不重新编译或混淆：

~~~powershell
.\scripts\Package-ArchitectureInstallers.ps1 -ReleaseDirectory .\release_winui3_<时间>
~~~

脚本核对原始文件清单和 SHA-256 后，在该发布目录的 `installers-split/` 生成两个签名安装包、单独的安装脚本和校验值。原有安装包保留。需要合并安装器时，完整打包脚本仍可显式传入 `-UniversalInstaller`。
