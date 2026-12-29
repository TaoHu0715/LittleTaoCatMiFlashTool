# 离线回归测试

这些控制台项目直接编译需要验证的生产源码，使用合成文件、内存桩和测试自身的子进程。默认测试不启动主程序，不执行实际刷机脚本，也不访问真实串口或手机。webui-bridge 会调用内置 MeowArch ADB，但始终通过显式的本机回环地址和随机端口连接隔离的模拟服务，不接触正常 ADB 服务或设备；其他项目不调用 ADB / fastboot。fastboot-progress 仅执行自行生成、只含 echo/pause/exit 的 BAT 夹具，用于验证隐藏控制台与非交互输入。

运行环境需要 .NET 10 SDK，webui-bridge 还需要 PATH 上的 Node.js。测试运行本身不依赖外部网络；首次 NuGet 还原可能下载依赖，已经还原后可以加 `-NoRestore`。

## 统一入口

在仓库根目录运行：

```powershell
.\scripts\Test-Offline.ps1
.\scripts\Test-Offline.ps1 -NoRestore
.\scripts\Test-Offline.ps1 -Suite flash-variants,edl-gpt -NoRestore
```

脚本依次检查 `PATH` 中的 `dotnet`、`DOTNET_ROOT`、当前用户的 `.dotnet` / `.dotnet-sdk` 以及仓库的 `build-validation/dotnet10-sdk`，选择带有正式版 .NET 10 SDK 的可执行文件。也可以显式指定：

```powershell
.\scripts\Test-Offline.ps1 -DotNetPath 'D:\SDK\dotnet.exe'
```

默认使用 `Release` 配置，每个项目包含构建的超时为 180 秒。脚本按明确的项目白名单运行；单项失败后继续剩余项目，最后以非零退出码报告失败。每次运行会在 `artifacts/test-results/<时间>-<进程号>/` 保存各项目日志和 `summary.csv`。

| 参数 | 作用 |
| --- | --- |
| `-Suite <名称列表>` | 只运行指定白名单项目，名称见下表 |
| `-Configuration Debug` | 改用 Debug 配置 |
| `-NoRestore` | 跳过 NuGet 还原；需事先成功还原对应项目 |
| `-TimeoutSeconds 300` | 设置每个项目的超时秒数 |
| `-LogDirectory <目录>` | 指定日志输出目录 |
| `-RomDirectory <目录>` | 给脚本分析和脚本变体测试额外提供本地 ROM 目录 |
| `-PublishedAppDirectory <目录>` | 检查已发布的 `RomExtractor.dll`，目录必须包含该文件 |
| `-IncludeDownloadBenchmark` | 额外运行本机回环下载基准，默认关闭 |

## 默认项目

| 项目 | 验证范围 |
| --- | --- |
| `adb-readback` | ADB 回读文件命名和本地文件处理 |
| `android-toolchain` | 共用 MeowArch 连接文件、scrcpy 整套回退、主投屏/多开共用启动参数、SDL2/SDL3 本地 ZIP 更新、缺失/损坏/取消时保留旧版；不启动真实工具 |
| `apps-uninstall` | 实际应用页卸载方法：区分普通应用与系统应用命令、按当前用户识别和复查、保留数据、未知类型拒绝执行；纯托管 ADB 替身，不连接设备 |
| `archive-extractor` | 解压目录、V7 / GNU / PAX 大块读取、奇数尺寸与填充、长文件名、GNU >8 GiB 头、截断 / 头校验和 / 取消及发布程序集回归 |
| `archive-formats` | ZIP / 7z / RAR、加密与 Unicode 密码、Deflate CRC、ZIP 数据描述符 / 空条目 / 后续条目边界、解压中途取消、内置夹具及发布程序集回归 |
| `boot-image` | 本地 Android boot 镜像头识别 |
| `device-detection` | 设备探测策略 |
| `device-monitor` | 使用桩实现的设备变化监控 |
| `download-manager-completion` | 隔离目录内的下载完成与恢复状态 |
| `download-rate-meter` | 下载速度窗口的平滑、衰减与重置 |
| `download-recovery` | 下载文件恢复规则 |
| `download-task-completion` | 下载任务模型的完成状态与单任务 1–512 连接上限 |
| `edl-gpt` | 合成 GPT 几何数据 |
| `edl-power` | EDL 电源响应解析 |
| `edl-probe` | 合成协议数据及预先取消的串口探测 |
| `edl-process` | 测试自身子进程的输出、取消、超时和清理 |
| `edl-progress` | 合成 sparse 镜像几何和进度计算 |
| `edl-readback-xml` | 回读 XML 的生成和重新导入、备用 GPT 末尾相对地址、镜像内偏移、拒绝错误扇区地址 |
| `fastboot-progress` | MeowArch/旧版/stock 进度、控制台重绘、取消、退出码及仅含 echo/pause/exit 的 BAT 夹具；不运行 fastboot |
| `flash-script-analysis` | 脚本文本的清数据、回锁及不确定性分析 |
| `flash-variants` | 脚本变体发现、选择路径及内容风险判断 |
| `partition-erase` | 精确设备和分区参数、成功回执、超时清理，以及实际页面的确认、设备切换和批量失败停止；只使用测试自身子进程与托管替身 |
| `process-runner` | 公共进程执行器的输出、退出、取消及超时 |
| `root-image-selection` | root 镜像选择规则 |
| `xiaomi-gpt-restore` | `gpt_both0`–`gpt_both5` 的自动映射、单分区刷写、未编号文件手动映射，以及拒绝不完整或重复映射；仅使用临时文件，不连接设备 |
| `native-architecture` | x64 / ARM64 原生 USB 库路径、拒绝不支持架构、工作目录同名 DLL 无法覆盖固定组件、系统 DLL 仍正常解析；只读取 libusb 版本，不初始化 USB 或枚举设备 |
| `scrcpy-retry` | 投屏重试策略 |
| `startup-no-auth` | 确认启动密码门禁已移除、主窗口可直接启动并初始化默认页面 |
| `temporary-su` | 内存桩下的临时 su 命令和路径规则 |
| `ui-lifecycle` | 实际页面的事件订阅及日志采集资源收尾；实际日志控件的延迟布局、开始新日志、批量裁剪、滚轮 / 键盘 / 触控 / 滚动条暂停与恢复、后台清空和卸载重载；模块 `remove` 标记待重启状态识别、校验和界面提示；使用纯托管替身，不启动真实界面或刷机 |
| `webui-bridge` | 执行生产 JS 桥，验证 exec/spawn 的同步 host-object 与异步 SDK 签名、JSON 选项、回调对象、Unicode；后端验证空参数时原样执行 shell 命令、带参数时安全引用、root 包装、cwd/env、取消与标准输入关闭，并通过隔离模拟服务验证实际 MeowArch ADB 的返回码 |

缺失白名单项目始终视为失败，避免检出不完整时漏过回归。

`tests/Directory.Build.props` 统一维护测试项目的 `OutputType`、`TargetFramework`、`ImplicitUsings` 和 `Nullable`。特定项目的包依赖、警告设置和夹具复制仍放在各自的 `.csproj` 中。

安装包另外运行 `scripts/Test-ArchitecturePackage.ps1 -ReleaseDirectory <发布目录> -ExpectedDotNetMajor 10`：检查两套主程序 / .NET / WinUI / WebView2 / libusb 的 PE 架构、随包的 .NET 运行时版本、官方 ARM64 库校验值、架构与系统版本门槛，以及安装文件是否逐字节还原为完整负载。这个检查不运行安装器、不修改已安装应用，也不代替 ARM64 真机验证。

## 脚本与发布产物检查

`flash-variants` 无参数时创建临时的三种小米刷机脚本夹具，完成后删除。它只读取脚本内容，保留以下原有调用方式：

```powershell
dotnet run --project tests/flash-variants -- 'D:\ROM'
dotnet run --project tests/flash-variants -- 'D:\ROM' 'D:\PublishedApp'
dotnet run --project tests/flash-variants -- --published 'D:\PublishedApp'
```

统一入口可组合本地 ROM 与发布目录；只指定发布目录时，脚本变体测试自动使用合成夹具。传入真实 ROM 只会读取其中的脚本文本：

```powershell
.\scripts\Test-Offline.ps1 -RomDirectory 'D:\ROM' -PublishedAppDirectory 'D:\PublishedApp'
```

`archive-extractor --real <压缩包> <新目录>` 会实际解压文件并保留结果，因此统一入口不会自动运行该模式。`edl-progress` 的可选镜像参数针对特定几何样本，统一入口使用无参数合成数据模式。

## 可选解压基准

在仓库根目录显式运行（输出目录必须尚不存在）：

```powershell
dotnet run --project tests/archive-extractor -c Release -- --benchmark 'artifacts/archive-benchmark-local-01' 'local'
```

自生成 256 MiB + 127 字节的混合随机 / 零填充镜像，分别制成 TAR / TGZ / Deflate ZIP，各解压 3 次。调用实际线刷包解压入口，包含目录整理；每次核对输出 SHA-256，记录耗时、输出 MiB/s、CPU 时间和托管分配量到 results.json。夹具和本次输出在正常结束后删除，只保留测速结果。

该模式默认不运行，不调用任何设备工具。结果受文件缓存、磁盘和 CPU 影响，只适合同机同条件前后比较；合成包不能代替真实多 GiB ROM 或加密包的测试，也不代表 7z / RAR 性能。

## 可选下载基准

`wkrtest` 在 `127.0.0.1:19901` 启动本机 HTTP 服务，默认使用 64 个线程下载 36 MiB 合成数据。它不连接外部网络，但可能受端口占用影响，且负载高于普通回归测试，因此必须显式启用：

```powershell
.\scripts\Test-Offline.ps1 -Suite wkrtest -IncludeDownloadBenchmark
dotnet run --project tests/wkrtest -- 36 uniform
dotnet run --project tests/wkrtest -- 36 head200
```
