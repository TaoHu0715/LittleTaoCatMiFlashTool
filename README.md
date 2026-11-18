# Little Tao Cat Mi Flash Tool（小陶猫米刷机工具）

面向小米手机用户的 Windows 桌面刷机工具箱（WinUI 3 + .NET 8），集成 ADB/Fastboot/scrcpy 等工具：
设备检测、线刷 / 卡刷 / 9008(EDL) 救砖、payload 与 super 分区提取（支持免整包远程提取）、
boot 修补注入 Magisk/KernelSU/APatch、多线程断点下载、投屏控制、分区回读与文件管理等。

## 目录结构

| 目录 | 内容 |
|---|---|
| `源码/` | 主程序源码（`RomExtractor.csproj`，WinUI 3 单项目）+ 内置工具二进制（`tools/`）+ Inno Setup 打包脚本（`setup.iss`）+ Obfuscar 混淆配置（`obfuscar.xml`） |
| `tests/wkrtest` | 下载引擎（AbDownload 移植部分）的手工测试台：本地 TCP Range 服务器驱动真实引擎做完整性校验 |
| `安装包/` | 历史版本安装包（不入库） |
| `证书/` | 代码签名证书（**含私钥，已 gitignore，绝不入库**） |

## 构建与打包

环境要求：Windows 10 1809+，.NET 8 SDK（x64）。

```bat
:: 编译（自包含，输出含全部内置工具）
cd 源码
dotnet publish RomExtractor.csproj -c Release -r win-x64 --self-contained true

:: 打安装包（Inno Setup 6，读取 bin\Release\...\win-x64\）
iscc setup.iss
```

发布前检查清单：

1. **版本号两处同步**：`源码/RomExtractor.csproj` 的 `Version` / `InformationalVersion` 与 `源码/setup.iss` 的 `AppVersion` / `OutputBaseFilename`（当前统一 `0.0.2Beta`；csproj `Version` 须是合法 NuGet 版本写 `0.0.2`，Beta 标签放 `InformationalVersion`）。
2. `dotnet publish` 产物路径必须与 `setup.iss` 的 `Source` 一致。
3. 可选：先跑 `obfuscar.xml` 混淆（产物与 `Mapping.txt` 在 `源码/obf-out/`，已 gitignore，**Mapping.txt 不要随包分发**）。
4. 随包分发的第三方声明见 `源码/THIRD-PARTY-NOTICES.md`，内置工具有变更时记得同步。

## 下载引擎测试

```bat
cd tests\wkrtest
dotnet run -c Release
```

本地起 TCP Range 服务器驱动真实引擎（动态分段 + 断点续传），结束后做字节级完整性校验，
输出 `file-size=OK byte-pattern=OK` 即通过。

## 许可

主程序以 MIT 发布（见 `源码/LICENSE`）；内置的 Magisk/KernelSU/APatch/scrcpy 等第三方工具
按其原始许可证（GPL/Apache 等）原样分发，声明清单见 `源码/THIRD-PARTY-NOTICES.md`。
刷机有风险，本工具仅供学习研究使用。
