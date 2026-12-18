# Little TaoCat Mi Flash Tool

面向 Android 与小米设备用户的 Windows 桌面工具箱，当前正式主程序使用 **WinUI 3、C# 和 .NET 10**。
集成 ADB / Fastboot、线刷与卡刷包处理、9008（EDL）救砖、payload 与 super 分区提取、
boot 修补、下载管理、分区回读、文件管理、Logcat 和 scrcpy 投屏等功能。

Flutter + Rust 迁移曾作为预览实验进行，目前不属于正式程序或发布流程；本仓库以 WinUI 主程序为准。

## 目录结构

| 目录 | 内容 |
|---|---|
| `源码/` | WinUI 3 主程序、内置工具、第三方声明及 Inno Setup 安装脚本 |
| `TaoCatMiFlashTools.sln` | 主程序与回归测试的解决方案 |
| `tests/` | 按功能划分的离线回归；公共项目配置见 `Directory.Build.props`，各套件用途见 `tests/README.md` |
| `scripts/` | 回归、架构包检查和安装器辅助脚本 |
| `docs/` | 开发说明、Windows 架构要求和发布流程 |

本地 Flutter / Rust 迁移实验、发布产物、构建缓存和签名文件不属于当前 WinUI 发布源码；忽略规则会阻止它们被意外加入提交。

## 线刷包解压

线刷包解压支持 `.tgz`、`.tar.gz`、`.tar`、`.zip`、`.7z`、`.rar`。遇到加密包时提示输入本次解压密码，密码不保存到配置或日志。
如果归档只有一个顶层目录且直接包含 `flash_all*.bat`，解压后去掉这一层包装，内部脚本与 `images` 的相对路径保持不变；混合内容、多顶层目录和已有目标中的无关文件保持原样。

TAR / TGZ 的大镜像按大块流式读写，复用缓冲区；GNU 大文件头、PAX 扩展和条目尾部填充仍由原解析器处理。ZIP 的 Deflate 使用系统解压实现，并复用中央目录中的尺寸来限定每个条目的读取边界；尺寸未知时保留原解码器作为兼容路径。密码、CRC / 文件大小校验及取消清理继续保留。7z / RAR 的解码算法不变，不保证获得同样的提速。

## 线刷脚本检查

清数据和回锁提示依据所选 BAT 的指令内容生成，执行前会重新检查。本工具不向入口脚本传递参数，因此按 `%*` 为空进行分析；条件分支中的擦除、数据分区刷写和回锁指令仍按可能执行列入提醒。无法解析的动态命令会明确列出，检查结果不代表设备端执行保证。

## 内置 ADB / Fastboot

`源码/tools/platform-tools/` 中的 ADB、Fastboot 及两个 AdbWin DLL 使用 MeowArch 构建，版本分别为 `36.0.0-meowarch-adb`、`36.0.0-meowarch-fastboot`；相关二改项目为 [MeowArchMobile_android_tools](https://github.com/MeowArch-open/MeowArchMobile_android_tools)，修改者为 [xingguangcuican6666](https://github.com/xingguangcuican6666)。来源归档和 SHA-256 记录在同目录的 `meowarch-build.json`，其中未记录该预置包对应的具体仓库修订。
程序调用时固定英文输出并关闭彩色控制码，以兼容状态和进度解析。ADB、Fastboot 及两个 AdbWin DLL 固定使用上述内置 MeowArch 文件，其余工具保留覆盖目录优先的规则。
流式 Fastboot 和线刷 BAT 通过隐藏控制台读取 MeowArch 的真实传输百分比、字节数及速率；sparse 按当前分块从 0–100% 显示，分区字节数累计。100% 仅表示传输完成，写入回执或进程失败仍判失败。旧版 Fastboot 缺少实时输出时回退到阶段信息，按历史速率推算的百分比标记为“估”。

## 模块 WebUI

内置 WebUI 按所选设备和模块固定 root 命令上下文、MODDIR、工作目录与环境变量；兼容 KernelSU/APatch 原生同步 `exec(cmd)`、SDK 异步 exec/spawn 回调与 Promise 调用。每个模块使用独立设备端端口，重复打开复用服务，不会关闭其他模块的 WebUI；页面脚本错误和 HTTP 失败会写入工具箱日志。

打开时先验证 root，窗口显示当前设备、模块与连接/命令错误。ADB 标准输入显式关闭，避免配置已输出但退出码 255 被模块当作读取失败。系统浏览器没有工具箱的 root 桥；要使用模块控制功能应在内置窗口打开。

内置窗口会在 WebView2 控件加载完成后初始化，并把用户数据放在可写的 `%LOCALAPPDATA%`；若系统未安装 Microsoft Edge WebView2 Runtime，窗口会显示具体 HRESULT 和运行时提示，点“刷新”可重试，点“浏览器打开”可查看页面。

## 分区擦除

分区读取页在 Fastboot/Fastbootd 模式下支持“擦除勾选分区”，也可右键某一分区选择“擦除此分区”。执行前确认完整设备序列号和分区列表，默认取消；逐个分区执行，遇到失败、超时或设备选择变化即停止后续操作。只操作明确选择的分区名，不自动扩展 A/B 槽位。擦除不可撤销，可能造成数据丢失或设备无法启动，请先备份。ADB 模式不提供擦除。

## 构建与打包

需要 Windows 和 .NET 10 SDK；SDK 版本要求由根目录的 `global.json` 固定。主程序为 WinUI 3 自包含应用，安装包按 x64 与 ARM64 分开生成。ARM64 需要 Windows 11；USB / 9008 驱动仍需设备厂商提供匹配的 ARM64 驱动。架构限制和验收边界见 `docs/WINDOWS-ARCHITECTURES.md`。

```powershell
dotnet restore .\TaoCatMiFlashTools.sln
dotnet build .\源码\RomExtractor.csproj -c Release -p:Platform=x64 --no-restore
.\scripts\Test-Offline.ps1 -Configuration Release
```

完整发布脚本会构建 x64 与 ARM64 程序并生成两个安装包和便携包：

```powershell
.\package-original-winui3.ps1 -Workspace (Get-Location).Path
```

打包需要 Inno Setup 6 和发布者证书存储中的签名证书；私钥不随源码提交。发布前运行 `scripts/Test-ArchitecturePackage.ps1 -ReleaseDirectory <发布目录> -ExpectedDotNetMajor 10` 检查两套负载与架构选择。随包分发的第三方组件及许可见 `源码/THIRD-PARTY-NOTICES.md` 和 `源码/licenses/`。
发布资产包含 SHA-256 清单、由发布证书签名的清单签名、发布者公钥证书和校验脚本。下载后将这些文件放在同一目录，运行 `.\Verify-Release.ps1`；脚本会先验证清单数字签名，再校验每个安装包/便携包的 SHA-256，并确认安装器的 Authenticode 签名来自固定发布者证书。

## 上游项目与致谢

感谢为 Android 刷机、Root、镜像处理、投屏、下载、压缩、设备通信及 Windows 桌面开发提供开源项目和工具的作者、维护者与贡献者。主程序的界面和设备工作流由本仓库维护；第三方代码、移植代码、随包工具、运行库和构建依赖分别标明，不代表整个应用来自某个上游项目。

### 上游仓库与官方项目链接

- **Root 与内核工具：** [Magisk](https://github.com/topjohnwu/Magisk)、[Magisk Alpha](https://github.com/vvb2060/Magisk)、[KitsuneMagisk](https://github.com/Jordan231111/KitsuneMagisk)、[KernelSU](https://github.com/tiann/KernelSU)、[SukiSU Nova](https://github.com/SukiSU-Nova/SukiSU-Nova)、[BakaSU](https://github.com/Baka-SU/BakaSU)、[KernelPatch](https://github.com/bmax121/KernelPatch)、[APatch](https://github.com/bmax121/APatch)、[busybox-w32](https://github.com/rmyorston/busybox-w32)、[AnyBase Kernel](https://github.com/xingguangcuican6666/ABK_repo)、[AnyKernel3](https://github.com/osm0sis/AnyKernel3)、[ABK 使用的 WildKernels AnyKernel3 分支](https://github.com/WildKernels/AnyKernel3)。
- **设备工具、镜像处理与投屏：** [Android Platform-Tools 源码](https://android.googlesource.com/platform/packages/modules/adb/)、[Android Platform-Tools 官方下载页](https://developer.android.com/tools/releases/platform-tools)、[MeowArchMobile Android Tools（二改项目）](https://github.com/MeowArch-open/MeowArchMobile_android_tools)、[payload-dumper-go](https://github.com/ssut/payload-dumper-go)、[AOSP partition_tools](https://android.googlesource.com/platform/system/extras/)（另含 [system/core/libsparse](https://android.googlesource.com/platform/system/core/)）、[AOSP AAPT](https://android.googlesource.com/platform/frameworks/base/+/refs/heads/main/tools/aapt/)、[magiskboot_build](https://github.com/ookiineko/magiskboot_build)、[scrcpy](https://github.com/Genymobile/scrcpy)、[AB Download Manager](https://github.com/amir1376/ab-download-manager)。
- **随包运行库与系统工具：** [FFmpeg](https://ffmpeg.org)、[SDL](https://github.com/libsdl-org/SDL)、[BoringSSL](https://boringssl.googlesource.com/boringssl)、[libusb](https://github.com/libusb/libusb)、[libusb 1.0.29 源码](https://github.com/libusb/libusb/tree/v1.0.29)、[mingw-w64](https://github.com/mingw-w64/mingw-w64)、[MSYS2 runtime](https://github.com/msys2/msys2-runtime)、[zlib](https://github.com/madler/zlib)、[SQLite](https://www.sqlite.org)、[e2fsprogs](https://git.kernel.org/pub/scm/fs/ext2/e2fsprogs.git)、[f2fs-tools](https://android.googlesource.com/platform/external/f2fs-tools/)、[Expat](https://github.com/libexpat/libexpat)、[Brotli](https://github.com/google/brotli)、[ICU](https://icu.unicode.org)。
- **应用框架、依赖与构建工具：** [.NET](https://github.com/dotnet/runtime)、[System.CodeDom](https://github.com/dotnet/dotnet)、[Windows App SDK](https://github.com/microsoft/WindowsAppSDK)、[WinUI](https://github.com/microsoft/microsoft-ui-xaml)、[WebView2 NuGet 包](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.2651.64)、[WebView2 文档](https://learn.microsoft.com/microsoft-edge/webview2/)、[System.Reactive](https://github.com/dotnet/reactive)、[QRCoder](https://github.com/Shane32/QRCoder)、[Zeroconf](https://github.com/novotnyllc/Zeroconf)、[SharpZipLib](https://github.com/icsharpcode/SharpZipLib)、[SharpCompress](https://github.com/adamhathcock/sharpcompress)、[ANTLR 3](https://github.com/antlr/antlr3)、[StringTemplate4](https://github.com/antlr/stringtemplate4)、[Windows SDK BuildTools NuGet 包](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools/10.0.22621.756)、[Windows SDK 许可条款](https://aka.ms/WinSDKLicenseURL)、[Inno Setup](https://jrsoftware.org/isinfo.php)。
- **厂商工具信息：** [Qualcomm](https://www.qualcomm.com)、[OPPO](https://www.oppo.com)。相关组件为厂商专有软件，不属于开源上游。

内置 ADB / Fastboot 使用用户提供的 MeowArchMobile 构建包；相关二改项目为 [MeowArchMobile_android_tools](https://github.com/MeowArch-open/MeowArchMobile_android_tools)，修改者为 [xingguangcuican6666](https://github.com/xingguangcuican6666)。当前未记录预置二进制对应的具体仓库修订版本。来源归档名与 SHA-256 见 `源码/tools/platform-tools/meowarch-build.json`。完整组件清单、用途、版本、许可证及逐项来源说明见 [`源码/THIRD-PARTY-NOTICES.md`](源码/THIRD-PARTY-NOTICES.md)；对应许可证文件见 [`源码/licenses/`](源码/licenses/)。

### 制作人

GPT、GLM、DeepSeek

其中 `源码/Services/AbDownload/` 是依据 Apache-2.0 从 AB Download Manager 移植并修改的 C# 下载引擎，细节见该目录的 [`NOTICE.md`](源码/Services/AbDownload/NOTICE.md)。

## 旧版下载引擎测试

```bat
cd tests\wkrtest
dotnet run -c Release
```

该套件针对下载引擎的 Range 请求、分段下载和内容完整性做独立回归；常规设备无关测试由 `scripts/Test-Offline.ps1` 运行。

## 许可

主程序以 MIT 发布（见仓库根目录 `LICENSE`）；第三方工具和依赖按各自许可证分发，具体声明、上游来源及修改情况见 `源码/THIRD-PARTY-NOTICES.md`。
刷机有风险，本工具仅供学习研究使用。
