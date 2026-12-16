# 第三方开源组件许可声明 / Third-Party Notices

本工具（Little TaoCat Mi Flash Tool）内置、链接或在构建时使用以下第三方组件。
各组件的版权归其各自作者所有；组件用途、版本、许可证和可核验的上游来源列于下表。
本仓库中的主程序界面与设备工作流由本项目维护，不应据此理解为整体源自任一第三方项目。
`licenses/` 目录收录了本仓库单独附带的许可证和 NOTICE 文本；其他组件的许可证以表中上游页面及随包原始声明为准。
仅用于开发或打包、不会随最终应用分发的工具会特别注明。

---

## 0. 项目代码来源与致谢

感谢以下上游项目的作者、维护者和贡献者。第三方代码仅用于表格注明的具体范围；除明确标注为移植或修改的内容外，不表示本项目复制或修改了相应项目的全部源码。

| 来源类型 | 项目 / 作者 | 本项目使用范围 | 来源 |
|----------|-------------|----------------|------|
| 移植并修改的代码 | AB Download Manager / amir1376 | `Services/AbDownload/` 中的 Kotlin 下载引擎 C# 移植 | https://github.com/amir1376/ab-download-manager |
| 原样工具 / 二进制 | Android Platform-Tools / Android Open Source Project | ADB、Fastboot 工具家族及随附原始许可声明；当前可执行文件是 MeowArchMobile 构建 | https://android.googlesource.com/platform/packages/modules/adb/ · https://developer.android.com/tools/releases/platform-tools |
| 二次修改的工具 / 原样导入二进制 | MeowArchMobile / [xingguangcuican6666](https://github.com/xingguangcuican6666) | 用户提供的 `platform-tools-meowarch.zip`；ADB / Fastboot 工具由该账号二次修改，本仓库按原样导入 | 二改项目：[MeowArchMobile_android_tools](https://github.com/MeowArch-open/MeowArchMobile_android_tools)；预置二进制对应的具体仓库修订未记录；归档名和 SHA-256：[`tools/platform-tools/meowarch-build.json`](tools/platform-tools/meowarch-build.json) |

其余内置工具、第三方运行库、应用框架和 NuGet 依赖见下表。链接指向上游仓库、官方项目页或包页面；包页面而非源码仓库的条目会明确标注。

## 1. 开源组件（GPL 系）

| 组件 | 用途 | 版本 | 许可证 | 源码 |
|------|------|------|--------|------|
| **Magisk** | magiskboot / magiskinit / magisk / init-ld / stub / boot_patch.sh | 31.1 | GPL-3.0 | https://github.com/topjohnwu/Magisk |
| **Magisk Alpha** | magiskinit / magisk / init-ld / stub / boot_patch.sh | 31100 | GPL-3.0 | https://github.com/vvb2060/Magisk |
| **KitsuneMagisk (Magisk Delta)** | magiskinit / magisk32 / magisk64 / stub / boot_patch.sh | 31.1-canary (5869bd7f) | GPL-3.0 | https://github.com/Jordan231111/KitsuneMagisk |
| **KernelSU** | kernelsu.ko / ksuinit / ksud | 3.3.1 | GPL-3.0 | https://github.com/tiann/KernelSU |
| **SukiSU Nova** | kernelsu.ko / ksuinit | 3.0.0 | GPL-3.0 | https://github.com/SukiSU-Nova/SukiSU-Nova |
| **BakaSU (formerly ReSukiSU)** | kernelsu.ko / ksuinit | 未固定（配置为 check-only） | GPL-3.0 | https://github.com/Baka-SU/BakaSU |
| **KernelPatch** | kptools.exe / kpimg 及其 Windows 运行库 | 0.13.9 | GPL-2.0 | https://github.com/bmax121/KernelPatch |
| **APatch** | Root 修补流程适配参考；APatch APK 本身不随包分发，二进制工具见 KernelPatch 条目 | GPL-3.0（上游项目） | https://github.com/bmax121/APatch |
| **BusyBox (busybox-w32)** | sh.exe（运行 Magisk boot_patch.sh） | — | GPL-2.0 | https://github.com/rmyorston/busybox-w32 |
| **AnyBase Kernel (ABK)** | 云端构建内核（产物经 GitHub API 下载，不随本工具分发） | — | GPL-3.0 | https://github.com/xingguangcuican6666/ABK_repo |
| **AnyKernel3** | 内核 zip 刷写脚本（ak3-core.sh，本工具对齐其 flash_boot 行为） | — | GPL-2.0 | https://github.com/osm0sis/AnyKernel3 · ABK 产物所用分支：https://github.com/WildKernels/AnyKernel3 |

> 表中随本工具提供的 GPL 二进制按原始形式分发；对应上游仓库链接见表。ABK 只用于请求上游云端构建，本工具不分发 ABK 源码或其内核产物。
> AnyBase Kernel 由上游 GitHub Actions 构建，本工具只负责按官方约定发起构建、校验并下载产物，未修改其源码或二进制。
> `licenses/GPL-3.0.txt`、`licenses/GPL-2.0.txt`、`licenses/BusyBox-LICENSE.txt` 为其许可证全文。

## 2. 开源组件（Apache 系）

| 组件 | 用途 | 版本 | 许可证 | 源码 |
|------|------|------|--------|------|
| **payload-dumper-go** | 从 payload.bin 提取分区 | 2.1.0 | Apache-2.0 | https://github.com/ssut/payload-dumper-go |
| **AOSP partition_tools** | lpunpack / lpdumps / simg2img / img2simg | android-15.0.0_r25 | Apache-2.0 | https://android.googlesource.com/platform/system/extras/ (+ system/core/libsparse) |
| **AOSP AAPT** | `tools/platform-tools/aapt-arm-pie`（Android 侧 APK 工具） | 随附 `tools/platform-tools/NOTICE.txt` 声明为 Apache-2.0；精确二进制构建修订未记录 | https://android.googlesource.com/platform/frameworks/base/+/refs/heads/main/tools/aapt/ |
| **magiskboot_build** | magiskboot 的 Windows 构建工具链 | — | Apache-2.0 | https://github.com/ookiineko/magiskboot_build |
| **scrcpy** | 投屏 / 多开投屏窗口 | 3.1 | Apache-2.0 | https://github.com/Genymobile/scrcpy |
| **AB Download Manager** | 多线程断点续传下载引擎（`Services/AbDownload/`，Kotlin→C# 移植并修改） | — | Apache-2.0 | https://github.com/amir1376/ab-download-manager |

> `licenses/Apache-2.0.txt` 为其许可证全文。
> AB Download Manager 以 C# 移植（`Services/AbDownload/`，已修改）形式随本工具分发，依 Apache-2.0 第 3/4 条声明其源码与修改情况；详见该目录 `NOTICE.md` 及各源文件头。

## 2b. 随工具一并分发的第三方运行库

以下 DLL/EXE 随工具包分发，均以其原始形式、未做修改：

| 组件 | 文件 | 许可证 | 源码 |
|------|------|--------|------|
| **FFmpeg** | avcodec-60/61.dll、avformat-60/61.dll、avutil-58/59.dll、swresample-4/5.dll | LGPL-2.1-or-later（构建可能启用 GPL 组件，详见上游配置） | https://ffmpeg.org |
| **SDL2** | SDL2.dll | zlib | https://github.com/libsdl-org/SDL |
| **BoringSSL** | （scrcpy 静态链接） | ISC-ish OpenSSL 变体 | https://boringssl.googlesource.com/boringssl |
| **libusb** | libusb-1.0.dll | LGPL-2.1 | https://github.com/libusb/libusb |
| **libwinpthread** | libwinpthread-1.dll | LGPL-3.0（MIT 变体部分，见上游） | https://github.com/mingw-w64/mingw-w64 |
| **MSYS2 runtime** | `tools/apatch/msys-2.0.dll`（3.6.10） | GPL-2.0；组件许可及例外以对应源码文件为准 | https://github.com/msys2/msys2-runtime |
| **zlib** | `tools/apatch/msys-z.dll`（1.3.2） | zlib | https://github.com/madler/zlib |
| **SQLite3** | sqlite3.exe | Public Domain | https://www.sqlite.org |
| **e2fsprogs / mke2fs** | mke2fs.exe、mke2fs.conf | GPL-2.0 | https://git.kernel.org/pub/scm/fs/ext2/e2fsprogs.git |
| **f2fs-tools / make_f2fs** | make_f2fs.exe、make_f2fs_casefold.exe | GPL-2.0 | https://android.googlesource.com/platform/external/f2fs-tools/ |
| **Expat** | （scrcpy/adb 依赖） | MIT | https://github.com/libexpat/libexpat |
| **Brotli** | 压缩运行库 | MIT | https://github.com/google/brotli |
| **ICU** | Unicode / 国际化运行库 | Unicode License V3 | https://icu.unicode.org |

> GPL-2.0 组件（mke2fs / make_f2fs）的许可证全文见 `licenses/GPL-2.0.txt`；其余许可证全文可从上述官方地址获取。

ARM64 主程序另附未经修改的官方 **libusb 1.0.29 ARM64** 动态库，位于 `tools/native/arm64/libusb-1.0.dll`，与 platform-tools 内的 x64 版本隔离。来自官方 `libusb-1.0.29.7z` 的 `MinGW-llvm-aarch64/dll/`，完整对应源码为 https://github.com/libusb/libusb/tree/v1.0.29 ，二进制及归档 SHA-256 见同目录 `source.json`。许可证全文见 `licenses/libusb-LGPL-2.1.txt`（LGPL-2.1-or-later）。本程序通过动态链接调用，用户可用兼容 ABI 的 ARM64 libusb 替换该文件。

## 3. 应用框架、NuGet 依赖与构建工具

下表按当前 `RomExtractor.csproj` 的直接依赖和其还原得到的相关运行库整理。NuGet 包版本以项目文件或当前还原清单为准；传递依赖可能随上游包更新。

| 组件 | 用途 / 版本 | 许可证 | 上游 / 包页面 |
|------|-------------|--------|----------------|
| **.NET 10 Runtime** | 自包含运行时，10.x | MIT | https://github.com/dotnet/runtime |
| **Windows App SDK / WinUI 3** | 应用框架，1.6.250602001 | MIT | https://github.com/microsoft/WindowsAppSDK · https://github.com/microsoft/microsoft-ui-xaml |
| **Microsoft.Web.WebView2** | WebView2 SDK，1.0.2651.64 | BSD-3-Clause；包内还附带 NOTICE | [Microsoft NuGet 包页](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.2651.64)；[官方文档](https://learn.microsoft.com/microsoft-edge/webview2/) |
| **System.IO.Ports** | 串口访问，10.0.14 | MIT | https://github.com/dotnet/runtime |
| **System.Management** | Windows 管理接口，10.0.14 | MIT | https://github.com/dotnet/runtime |
| **System.Security.Cryptography.ProtectedData** | Windows 数据保护 API，10.0.14 | MIT | https://github.com/dotnet/runtime |
| **System.Reactive** | Zeroconf 传递依赖，6.0.1 | MIT | https://github.com/dotnet/reactive |
| **Microsoft.Win32.SystemEvents** | 传递运行库，6.0.0 | MIT | https://github.com/dotnet/runtime |
| **System.Drawing.Common** | 传递运行库，6.0.0 | MIT | https://github.com/dotnet/runtime |
| **System.CodeDom** | 传递运行库，10.0.14 | MIT | https://github.com/dotnet/dotnet |
| **QRCoder** | QR 码生成，1.8.1 | MIT | https://github.com/Shane32/QRCoder |
| **Zeroconf** | 局域网服务发现，3.7.16 | MIT | https://github.com/novotnyllc/Zeroconf |
| **SharpZipLib** | TAR / GNU 大镜像解析，1.4.2 | MIT | `licenses/SharpZipLib-MIT.txt` · https://github.com/icsharpcode/SharpZipLib |
| **SharpCompress** | ZIP / 7z / RAR 与加密归档读取，0.50.12 | MIT | `licenses/SharpCompress-LICENSE.txt` · https://github.com/adamhathcock/sharpcompress |
| **Microsoft.Windows.SDK.BuildTools** | Windows SDK 编译工具，10.0.22621.756；仅构建时使用 | Microsoft Windows SDK 许可条款 | [NuGet 包页](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools/10.0.22621.756) · [许可条款](https://aka.ms/WinSDKLicenseURL) |
| **Inno Setup** | 安装器生成；仅打包时使用 | Inno Setup License | https://jrsoftware.org/isinfo.php |

WebView2 SDK 包内的原始许可与 NOTICE 已分别保存在 [`licenses/WebView2-LICENSE.txt`](licenses/WebView2-LICENSE.txt) 和 [`licenses/WebView2-NOTICE.txt`](licenses/WebView2-NOTICE.txt)。该 NOTICE 还列出 ANTLR 3.5.2-rc1 与 StringTemplate4 4.0.9-rc1（BSD-3-Clause），其上游分别为 [ANTLR](https://github.com/antlr/antlr3) 和 [StringTemplate4](https://github.com/antlr/stringtemplate4)。本工具使用 WebView2 SDK；WebView2 Runtime 浏览器内核由用户系统提供或另行安装，不作为 SDK 包本身随本工具分发。

## 4. 厂商专有组件（非开源，随附或由用户安装）

| 组件 | 用途 | 版权 / 许可 | 官方信息 |
|------|------|-------------|----------|
| **Qualcomm QDL 工具** (fh_loader.exe / QSaharaServer.exe / qcedlcmdhelper.exe) | EDL(9008) 刷写 | © Qualcomm Technologies, Inc.（专有） | https://www.qualcomm.com |
| **OPLUS USB Driver 4.0.1.6** | USB 驱动 | © OPPO / OnePlus（专有） | https://www.oppo.com |

> 上述组件并非开源软件，其使用/分发受各自厂商许可条款约束，请遵守相应条款。Windows SDK BuildTools 也受 Microsoft Windows SDK 许可条款约束，但仅作为构建工具，不随最终安装包分发。

## 5. 来源记录尚不完整的预置文件

以下文件随 `tools/**` 规则进入构建输出，但在当前代码中没有可核验的公开上游仓库或许可证记录。为避免误认作者或许可证，先明确列为待补来源；这不是对其许可证的确认。

| 文件 | 当前可确认的信息 | 上游 / 许可证状态 |
|------|------------------|-------------------|
| `tools/list_apps` | Android ELF 辅助程序，应用管理与 Logcat 页面会推送到设备运行；二进制包含 `com.mirfatif` 命名空间 | 项目中未找到对应源码、版本或许可证；仅凭命名空间无法确认具体仓库或许可 |
| `tools/platform-tools/fastbootcli.exe` | 文件版本资源显示 `fastboot 1.0.0.0`；当前主程序源码未引用 | 项目中未找到对应上游仓库或许可证 |

---

## 免责声明

本工具仅为设备固件刷写/提取的技术辅助工具。使用第三方组件及刷机操作产生的风险由使用者自行承担。
如某组件权利人认为本工具的分发方式不当，请联系移除。
