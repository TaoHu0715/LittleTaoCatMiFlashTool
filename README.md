# Little Tao Cat Mi Flash Tool

面向小米设备用户的 Windows Android 工具箱，使用 WinUI 3、C# 和 .NET 10。集成设备连接、ROM 处理、刷写、Root、下载、文件管理与投屏等常用功能。

[下载发行版](https://github.com/TaoHu0715/LittleTaoCatMiFlashTool/releases) ·
[问题反馈与功能建议](https://github.com/TaoHu0715/LittleTaoCatMiFlashTool/issues) ·
[开发说明](docs/DEVELOPMENT.md)

## v0.0.1 发行版

首个发行版为**不含 EDL/9008 刷写功能**的版本；9008 相关功能待后续测试充分后再发布。本版本存在问题或设备兼容性不足的可能，刷机前请备份重要数据。

发行版提供四种 Windows 包：

| 电脑架构 | 安装版 | 便携版 |
| --- | --- | --- |
| Intel / AMD 64 位（x64） | `LittleTaoCatMiFlashTool_Setup_v0.0.1_x64.exe` | `LittleTaoCatMiFlashTool_Portable_v0.0.1_x64.zip` |
| Windows ARM64 | `LittleTaoCatMiFlashTool_Setup_v0.0.1_arm64.exe` | `LittleTaoCatMiFlashTool_Portable_v0.0.1_arm64.zip` |

选择与电脑处理器架构相符的包。安装版和便携版均为自包含程序，不需要另外安装 .NET 运行时。x64 支持 Windows 10 1809 或更新版本；ARM64 主程序要求 Windows 11。当前不支持 32 位 Windows。

## 主要功能

- **设备与连接：** ADB / Fastboot 设备检测、设备信息及常用工具调用。
- **ROM 与镜像：** 小米 ROM 搜索、线刷包解压、payload / super 镜像分析与提取。
- **刷写与分区：** Fastboot 刷写、分区读取；本发行版不提供 EDL/9008 刷写。
- **Root 与内核：** boot / init_boot 镜像修补，集成 Magisk、KernelSU、APatch 相关工作流及 AnyBase Kernel 页面。
- **日常维护：** APK 管理、手机文件管理、Logcat、断点续传下载。
- **投屏：** 集成 scrcpy，支持投屏及相关控制功能。

不同功能会受设备型号、系统版本、Bootloader 状态及驱动影响；请以程序内提示和具体设备实测为准。

## 快速开始

1. 从 [Releases](https://github.com/TaoHu0715/LittleTaoCatMiFlashTool/releases) 下载对应架构的安装版或便携版。
2. 安装版运行安装程序；便携版解压后运行主程序。
3. 使用 ADB 功能时，在手机上开启 USB 调试并授权电脑；使用 Fastboot 功能时，将设备启动到 Bootloader / Fastboot 模式。
4. 按页面提示选择设备、镜像或分区。执行刷写、擦除、解锁或 Root 操作前，仔细核对设备和文件。

USB、ADB 和 Fastboot 驱动可能需要从设备厂商获取。Windows ARM64 上，USB 驱动仍须与系统原生架构匹配。

## 校验下载文件

发行版附带 SHA-256 清单、清单签名、公钥证书和 PowerShell 校验脚本。将下载的**全部 8 个发行附件**放在同一目录，然后在该目录运行：

```powershell
.\Verify-Release.ps1
```

校验脚本会验证清单签名、附件哈希，以及安装器的 Authenticode 签名。`cert.cer` 是项目的自签名公钥证书，不含私钥；它用于校验发布签名，但不代表 Windows 或 SmartScreen 已将发布者认定为受信任实体。

## 风险与反馈

刷写、擦除分区、解锁 Bootloader 和 Root 操作可能清除数据，或导致设备无法启动。请先备份，确认固件适配具体机型和地区版本，并只操作自己有权维护的设备。本工具不保证兼容所有设备，也不对误操作造成的数据丢失或设备损坏承担责任。

遇到问题或有功能建议，请通过 [GitHub Issues](https://github.com/TaoHu0715/LittleTaoCatMiFlashTool/issues) 反馈。最好附上软件版本、Windows 架构、设备型号、操作步骤和相关错误信息；公开前请移除序列号、账号、个人路径等隐私内容。

## 开发与构建

需要 Windows、固定版本的 .NET 10 SDK（见 `global.json`）；完整打包还需要 Inno Setup 6。主程序和离线回归位于 `TaoCatMiFlashTools.sln`：

```powershell
dotnet restore .\TaoCatMiFlashTools.sln
dotnet build .\源码\RomExtractor.csproj -c Release -p:Platform=x64 --no-restore
.\scripts\Test-Offline.ps1 -Configuration Release
```

生成 x64 与 ARM64 的无 EDL 发行包：

```powershell
.\package-original-winui3.ps1 -Workspace (Get-Location).Path -HideEdlFlashing
```

打包时需要本机签名证书及其私钥；私钥不会随源码或发行版提供。更多开发和架构说明见 [`docs/DEVELOPMENT.md`](docs/DEVELOPMENT.md) 与 [`docs/WINDOWS-ARCHITECTURES.md`](docs/WINDOWS-ARCHITECTURES.md)。

## Contributors

- [TaoHu0715](https://github.com/TaoHu0715) — 项目维护与发布
- [xingguangcuican6666](https://github.com/xingguangcuican6666) — 协助者

AI 协作工具：GPT、[Claude](https://github.com/claude)、[Codex](https://github.com/codex)、GLM、DeepSeek。

## 致谢与许可

感谢 Android、Root、镜像处理、投屏和 Windows 开发领域的开源项目与维护者。第三方组件的来源、版本、许可和修改说明见 [`源码/THIRD-PARTY-NOTICES.md`](源码/THIRD-PARTY-NOTICES.md) 及 [`源码/licenses/`](源码/licenses/)。

本项目主程序以 MIT 许可证发布，详见 [`LICENSE`](LICENSE)；随包第三方组件分别遵循其各自许可证。
