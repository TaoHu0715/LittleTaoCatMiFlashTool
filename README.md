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

## 上游项目与工作流引用

AnyBase Kernel 页面可在用户自己的 GitHub fork 上触发 [ABK](https://github.com/xingguangcuican6666/ABK) 的云端构建。下表整理自 ABK README 的[上游项目与工作流引用](https://github.com/xingguangcuican6666/ABK)，用于说明其构建流程引用的来源；不表示本工具直接复制、修改或随包分发了表中的每个项目。许可证信息以各上游仓库当前声明为准。本工具实际内置或链接的组件及其用途、版本和许可见 [`源码/THIRD-PARTY-NOTICES.md`](源码/THIRD-PARTY-NOTICES.md)。

| 项目 | 上游地址 | 上游声明的许可证 |
| --- | --- | --- |
| zzh20188/GKI_KernelSU_SUSFS | [GitHub](https://github.com/zzh20188/GKI_KernelSU_SUSFS) | GPL-2.0 |
| WildKernels/GKI_KernelSU_SUSFS | [GitHub](https://github.com/WildKernels/GKI_KernelSU_SUSFS) | 上游仓库许可证；未检测到 SPDX |
| CodeLinaro CLO LA | [CLO](https://git.codelinaro.org/clo/la) | 顶层上游各项目许可证 |
| OnePlusOSS/kernel_manifest | [GitHub](https://github.com/OnePlusOSS/kernel_manifest) | 上游仓库许可证；未检测到 SPDX |
| Xiaomichael/kernel_manifest | [GitHub](https://github.com/Xiaomichael/kernel_manifest) | 上游仓库许可证；未检测到 SPDX |
| Xiaomichael/kernel_patches | [GitHub](https://github.com/Xiaomichael/kernel_patches) | 上游仓库许可证；未检测到 SPDX |
| KernelSU | [GitHub](https://github.com/tiann/KernelSU) | GPL-3.0 |
| KernelSU Next | [GitHub](https://github.com/KernelSU-Next/KernelSU-Next) | GPL-3.0 |
| SukiSU Ultra | [GitHub](https://github.com/SukiSU-Ultra/SukiSU-Ultra) | GPL-3.0 |
| BakaSU | [GitHub](https://github.com/Baka-SU/BakaSU) | GPL-3.0 |
| SUSFS | [GitLab](https://gitlab.com/simonpunk/susfs4ksu) | GPL-2.0 |
| ShirkNeko/susfs4ksu | [GitHub](https://github.com/ShirkNeko/susfs4ksu) | GPL-2.0 |
| SukiSU_patch | [GitHub](https://github.com/ShirkNeko/SukiSU_patch) | GPL-2.0 |
| AnyKernel3 | [GitHub](https://github.com/WildKernels/AnyKernel3) | GPL-2.0 |
| Xiaomichael/AnyKernel3 | [GitHub](https://github.com/Xiaomichael/AnyKernel3) | [Custom License](https://github.com/Xiaomichael/AnyKernel3/blob/master/LICENSE) |
| WildKernels/kernel_patches | [GitHub](https://github.com/WildKernels/kernel_patches) | GPL-2.0 |
| cctv18/susfs4oki | [GitHub](https://github.com/cctv18/susfs4oki) | GPL-3.0 |
| SukiSU_KernelPatch_patch | [GitHub](https://github.com/SukiSU-Ultra/SukiSU_KernelPatch_patch) | GPL-2.0 |
| Action-Build | [GitHub](https://github.com/Numbersf/Action-Build) | [Custom License](https://github.com/Numbersf/Action-Build/blob/SukiSU-Ultra/LICENSE) |
| SUSFS 模块构建来源 | [GitHub](https://github.com/sidex15/susfs4ksu-module) | AGPL-3.0 |
| GCC prebuilts | [LineageOS GitHub](https://github.com/LineageOS/android_prebuilts_gcc_linux-x86_aarch64_aarch64-linux-gnu-6.4.1) | GPL 系工具链声明 |
| Baseband Guard | [GitHub](https://github.com/vc-teahouse/Baseband-guard) | GPL-2.0 |
| Re-Kernel | [GitHub](https://github.com/Sakion-Team/Re-Kernel) | GPL-2.0 |
| Droidspaces / 虚拟化支持补丁来源 | [GitHub](https://github.com/ravindu644/Droidspaces-OSS) | GPL-3.0 |
| ABK_repo 模块仓库 | [GitHub](https://github.com/xingguangcuican6666/ABK_repo) | GPL-3.0 |
| AOSP kernel/common、manifest、mkbootimg、build-tools | [Android Open Source Project](https://android.googlesource.com/) | GPL-2.0 / Apache-2.0 / AOSP notices |
| Android GKI certified boot images / command line tools | [Google Android](https://dl.google.com/android/) | Android 分发条款 / Android SDK License |

## Contributors

- [TaoHu0715](https://github.com/TaoHu0715) — 项目维护与发布
- [xingguangcuican6666](https://github.com/xingguangcuican6666) — 协助者

AI 协作工具：GPT、[Claude](https://github.com/claude)、[Codex](https://github.com/codex)、GLM、DeepSeek。

## 致谢与许可

感谢 Android、Root、镜像处理、投屏和 Windows 开发领域的开源项目与维护者。第三方组件的来源、版本、许可和修改说明见 [`源码/THIRD-PARTY-NOTICES.md`](源码/THIRD-PARTY-NOTICES.md) 及 [`源码/licenses/`](源码/licenses/)。

本项目主程序以 MIT 许可证发布，详见 [`LICENSE`](LICENSE)；随包第三方组件分别遵循其各自许可证。
