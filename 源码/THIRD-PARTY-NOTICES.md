# 第三方开源组件许可声明 / Third-Party Notices

本工具（Little Tao Cat Mi Flash Tool / 胡桃猫刷机工具）内置并使用以下第三方组件。
各组件的版权归其各自作者所有，均按其原始许可协议分发。完整许可证全文见 `licenses/` 目录。

---

## 1. 开源组件（GPL 系）

| 组件 | 用途 | 版本 | 许可证 | 源码 |
|------|------|------|--------|------|
| **Magisk** | magiskboot / magiskinit / magisk / init-ld / stub / boot_patch.sh | 31.1 | GPL-3.0 | https://github.com/topjohnwu/Magisk |
| **Magisk Alpha** | magiskinit / magisk / init-ld / stub / boot_patch.sh | — | GPL-3.0 | https://github.com/vvb2060/Magisk |
| **KitsuneMagisk (Magisk Delta)** | magiskinit / magisk32 / magisk64 / stub / boot_patch.sh | 31.1-canary (5869bd7f) | GPL-3.0 | https://github.com/Jordan231111/KitsuneMagisk |
| **KernelSU** | kernelsu.ko / ksuinit / ksud | 3.3.1 | GPL-3.0 | https://github.com/tiann/KernelSU |
| **SukiSU-Ultra** | kernelsu.ko / ksuinit | 4.3.0 | GPL-3.0 | https://github.com/SukiSU-Ultra/SukiSU-Ultra |
| **ReSukiSU** | kernelsu.ko / ksuinit | 4.2.0-rc3 | GPL-3.0 | https://github.com/ReSukiSU/ReSukiSU |
| **KernelPatch (APatch)** | kptools.exe / kpimg | 0.13.9 | GPL-2.0 | https://github.com/bmax121/KernelPatch |
| **BusyBox (busybox-w32)** | sh.exe（运行 Magisk boot_patch.sh） | — | GPL-2.0 | https://github.com/rmyorston/busybox-w32 |
| **AnyBase Kernel (ABK)** | 云端构建内核（产物经 GitHub API 下载，不随本工具分发） | — | GPL-3.0 | https://github.com/xingguangcuican6666/ABK_repo |
| **AnyKernel3** | 内核 zip 刷写脚本（ak3-core.sh，本工具对齐其 flash_boot 行为） | — | GPL-2.0 | https://github.com/osm0sis/AnyKernel3 · ABK 产物所用分支：https://github.com/WildKernels/AnyKernel3 |

> GPL 组件以其原始形式（原样二进制）随本工具分发，未做修改。完整对应源码可从上述仓库获取。
> AnyBase Kernel 由上游 GitHub Actions 构建，本工具只负责按官方约定发起构建、校验并下载产物，未修改其源码或二进制。
> `licenses/GPL-3.0.txt`、`licenses/GPL-2.0.txt`、`licenses/BusyBox-LICENSE.txt` 为其许可证全文。

## 2. 开源组件（Apache 系）

| 组件 | 用途 | 版本 | 许可证 | 源码 |
|------|------|------|--------|------|
| **payload-dumper-go** | 从 payload.bin 提取分区 | 2.1.0 | Apache-2.0 | https://github.com/ssut/payload-dumper-go |
| **AOSP partition_tools** | lpunpack / lpdumps / simg2img / img2simg | android-15.0.0_r25 | Apache-2.0 | https://android.googlesource.com/platform/system/extras/ (+ system/core/libsparse) |
| **magiskboot_build** | magiskboot 的 Windows 构建工具链 | — | Apache-2.0 | https://github.com/ookiineko/magiskboot_build |
| **scrcpy** | 投屏 / 多开投屏窗口 | 5.0.1 | Apache-2.0 | https://github.com/Genymobile/scrcpy |
| **AB Download Manager** | 多线程断点续传下载引擎（`Services/AbDownload/`，Kotlin→C# 移植并修改） | — | Apache-2.0 | https://github.com/amir1376/ab-download-manager |

> `licenses/Apache-2.0.txt` 为其许可证全文。
> AB Download Manager 以 C# 移植（`Services/AbDownload/`，已修改）形式随本工具分发，依 Apache-2.0 第 3/4 条声明其源码与修改情况；详见该目录 `NOTICE.md` 及各源文件头。

## 2b. 随 platform-tools 一并分发的第三方运行库

以下 DLL/EXE 与 scrcpy / platform-tools 一同随包分发，均以其原始形式、未做修改：

| 组件 | 文件 | 许可证 | 源码 |
|------|------|--------|------|
| **FFmpeg** | avcodec-60/61.dll、avformat-60/61.dll、avutil-58/59.dll、swresample-4/5.dll | LGPL-2.1-or-later（构建可能启用 GPL 组件，详见上游配置） | https://ffmpeg.org |
| **SDL2** | SDL2.dll | zlib | https://github.com/libsdl-org/SDL |
| **BoringSSL** | （scrcpy 静态链接） | ISC-ish OpenSSL 变体 | https://boringssl.googlesource.com/boringssl |
| **libusb** | libusb-1.0.dll | LGPL-2.1 | https://github.com/libusb/libusb |
| **libwinpthread** | libwinpthread-1.dll | LGPL-3.0（MIT 变体部分，见上游） | https://github.com/mingw-w64/mingw-w64 |
| **SQLite3** | sqlite3.exe | Public Domain | https://www.sqlite.org |
| **e2fsprogs / mke2fs** | mke2fs.exe、mke2fs.conf | GPL-2.0 | https://git.kernel.org/pub/scm/fs/ext2/e2fsprogs.git |
| **f2fs-tools / make_f2fs** | make_f2fs.exe、make_f2fs_casefold.exe | GPL-2.0 | https://git.kernel.org/pub/scm/linux/kernel/git/jaegeuk/f2fs-tools.git |
| **Expat** | （scrcpy/adb 依赖） | MIT | https://github.com/libexpat/libexpat |

> GPL-2.0 组件（mke2fs / make_f2fs）的许可证全文见 `licenses/GPL-2.0.txt`；其余许可证全文可从上述官方地址获取。

## 3. 平台 / 框架

| 组件 | 版本 | 许可证 |
|------|------|--------|
| .NET 8 Runtime | 8.x | MIT |
| Windows App SDK (Microsoft.WindowsAppSDK) | 1.6.x | MIT |
| Microsoft.Windows.SDK.BuildTools | — | MIT |
| System.Management (NuGet) | 10.0.x | MIT |
| System.Security.Cryptography.ProtectedData (NuGet) | 8.0.x | MIT |

## 4. 厂商专有组件（非开源，随附用于设备通信）

| 组件 | 用途 | 版权 |
|------|------|------|
| **Android SDK Platform-Tools** (adb, fastboot) 36.0.0 | ADB / fastboot 通信 | © Google LLC · Android SDK License（源码 Apache-2.0） |
| **Qualcomm QDL 工具** (fh_loader.exe / QSaharaServer.exe / qcedlcmdhelper.exe) | EDL(9008) 刷写 | © Qualcomm Technologies, Inc.（专有） |
| **OPLUS USB Driver 4.0.1.6** | USB 驱动 | © OPPO / OnePlus（专有） |

> 上述专有组件并非开源软件，其使用/分发受各自厂商许可条款约束，请遵守相应条款。

---

## 免责声明

本工具仅为设备固件刷写/提取的技术辅助工具。使用第三方组件及刷机操作产生的风险由使用者自行承担。
如某组件权利人认为本工具的分发方式不当，请联系移除。
