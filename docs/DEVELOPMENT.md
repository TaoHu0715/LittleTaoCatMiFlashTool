# 开发与维护

## 工程入口

当前正式桌面入口是 `源码/RomExtractor.csproj`，使用 WinUI 3、C# 和 .NET 10。根目录的 `TaoCatMiFlashTools.sln` 包含主程序与离线回归项目。Flutter + Rust 目录属于停止维护的迁移预览，不参与主程序构建或发布。正式打包脚本生成 x64 与 ARM64 安装器，详见 `WINDOWS-ARCHITECTURES.md`。

```powershell
dotnet build .\源码\RomExtractor.csproj -c Release -p:Platform=x64
.\scripts\Test-Offline.ps1
```

NuGet 首次还原需要可用的包源；“离线回归”指不连接手机、不执行刷机、不操作实际串口。下载引擎压力测试使用本机回环服务，需要显式开启。每套测试的输入、选项和日志位置见 `tests/README.md`。

## 代码职责

| 路径 | 职责与约束 |
|---|---|
| `源码/Pages/` | 页面状态、用户输入、交互与服务调用；事件订阅应有明确的生命周期 |
| `源码/Controls/` | 可复用 WinUI 控件；加载和卸载后应允许再次加载 |
| `源码/Services/` | 工具调用、解压、镜像分析、下载与设备服务；尽量保持可独立测试 |
| `源码/Services/Edl/` | EDL 协议、进程和存储几何；保留独立的协议时序及会话清理 |
| `源码/Models/`、`ViewModels/` | 数据与通知状态，避免直接控制页面 |
| `源码/Services/AbDownload/` | 上游移植代码；独立维护，常规格式整理不覆盖这里 |
| `源码/tools/`、`源码/licenses/` | 随包工具与第三方许可证；调整分发内容时同步第三方声明 |
| `tests/` | 以真实生产源文件或发布程序集验证行为；夹具放在各套件目录内 |

较大的页面可以按职责拆为同一类的 `partial` 文件，保持 XAML 类名、事件名、公开成员和字段初始化顺序。不要仅为了缩短行数重命名绑定或改变初始化流程。

`PatchPage` 现按以下职责组织，共享同一个页面实例：

- `PatchPage.xaml.cs`：构造、公共状态、字段与页面基础交互。
- `PatchPage.ImagePatching.cs`：镜像选择和修补。
- `PatchPage.OneKeyRoot.cs`：一键 Root 流程。
- `PatchPage.Modules.cs`：模块列表与模块操作。
- `PatchPage.ToolsUpdates.cs`：相关工具选择与更新。

## 格式与改动边界

`.editorconfig` 统一 UTF-8、空格缩进和换行；C# 使用 4 空格，项目及 XML 配置使用 2 空格。`.gitattributes` 统一文本检出规则。Markdown 保留有意义的行末空格，Shell 脚本使用 LF。`NotificationManager.cs` 和 `WebUiBridge.cs` 也保留 LF，避免格式整理改变内嵌 XML / JavaScript 多行字符串的运行时内容。

只修正空白格式时使用：

```powershell
dotnet format whitespace .\TaoCatMiFlashTools.sln --no-restore --exclude 源码/Services/AbDownload
dotnet format whitespace .\TaoCatMiFlashTools.sln --no-restore --exclude 源码/Services/AbDownload --verify-no-changes
git diff --check
```

格式命令只针对解决方案中的自有代码，不处理历史备份、原型、发布产物、测试归档夹具或许可证。不在格式整理中顺带升级依赖、改写命名空间、修改设备协议或统一吞掉异常。

`tests/Directory.Build.props` 仅包含测试项目共同的目标框架和编译约定，不影响主程序。额外依赖、编译链接、资源和特殊程序集名保留在各自项目里。

## 子进程与界面生命周期

通用本地工具调用集中在 `Services/ProcessRunner.cs`，同时消费标准输出和错误输出，取消时清理进程并等待输出结束。调用方仍负责工具参数、编码、工作目录、退出码含义和临时文件。EDL 会话与 ADB 长连接保留自身的专用实现。

新增工具调用时沿用已有参数构造规则，不把未经校验的输入拼成 Shell 指令。保持用户取消和普通失败可区分；完成输出读取后再删除临时目录。

页面和控件的 `Loaded` 可能多次触发。重复加载不得累加订阅；在 `Unloaded` 或实际操作结束时对称释放。设置忙碌状态、创建取消令牌或输出流后，即使校验失败提前返回，也必须经过 `finally` 恢复界面和释放资源。

应用启动时直接显示主窗口和默认设备详情页；设备监控、日志会话与历史文件清理在窗口激活后启动。启动不要求密码验证。

## 回归与发布

新增无设备测试后，加入解决方案、离线脚本的显式白名单和 `tests/README.md`。不要让脚本自动发现并运行任意项目，防止后续手工设备测试被意外执行。默认回归使用合成镜像、固定夹具、替身或受控本地子进程。

涉及固件脚本、解压和根镜像选择的调整，应同时验证原有输入与失败、取消等分支。实际刷机、串口会话、显示效果仍需单独的设备或界面验收，离线测试不代替这些验证。

```powershell
# 使用已经还原的包运行回归
.\scripts\Test-Offline.ps1 -NoRestore

# 发布，自动还原固定版本的 Obfuscar，使用发布机已有的 Inno Setup 和签名配置
.\package-original-winui3.ps1 -Workspace (Get-Location).Path

# 对发布程序集追加只读验证
.\scripts\Test-Offline.ps1 -PublishedAppDirectory .\release_winui3_<时间>\app -NoRestore

# 检查安装器的两套架构负载与选择规则
.\scripts\Test-ArchitecturePackage.ps1 -ReleaseDirectory .\release_winui3_<时间> -ExpectedDotNetMajor 10
```

`Test-Offline.ps1` 和 `package-original-winui3.ps1` 均可用 `-DotNetPath` 指定 SDK。发布前同步 `RomExtractor.csproj` 与 `setup.iss` 的版本信息，检查第三方声明、安装器签名、便携 ZIP 与 SHA256 清单。`release_winui3_*`、`build-validation` 和本机固件验证目录不进入源码版本库。签名私钥和混淆映射不得随公开包分发。
