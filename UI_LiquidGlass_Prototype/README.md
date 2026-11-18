# Little Tao Cat Mi Flash Tool · 液态玻璃全功能 UI 规范与落地原型

> **专为下一代小米刷机救砖箱定制的液态玻璃（Liquid Glass）视觉系统与交互控制台**  
> 包含 6 大核心功能页、底层桌面透光模拟器、硬件按键投屏控制板与抽屉式全局日志控制台。

---

## 📁 目录文件清单

| 文件名 | 类型 | 说明 |
| :--- | :--- | :--- |
| **`index.html`** / **`liquid_glass_preview.html`** | 完整独立原型 | 包含所有样式、动画、6 大页面、全局抽屉控制台与模拟逻辑的完整单文件原型，可直接用任何浏览器打开或在桌面 App 模式运行。 |
| **`icon.svg`** | 矢量图标 | 原版小猫赤蝶主题高清 SVG 矢量 Logo。 |
| **`icon.png`** | 高清光栅图标 | 512x512 高清 PNG 图标。 |
| **`README.md`** | 架构规范说明 | 本文件，提供给后续开发 Agent 与工程师的完整架构设计与落地接入指南。 |

---

## 🎨 视觉与交互体系设计规范

### 1. 双层玻璃体系（Dual-Layer Glassmorphism）
- **底层窗口（Window Acrylic Base）**：
  - 模拟 Windows 11 原生 DWM Acrylic（亚克力磨砂）：
    ```css
    background: rgba(13, 16, 23, 0.52);
    backdrop-filter: blur(44px) saturate(190%) brightness(95%);
    border: 1px solid rgba(255, 255, 255, 0.15);
    box-shadow: 0 25px 70px rgba(0, 0, 0, 0.65);
    ```
  - 能够实时透出用户桌面壁纸与底层窗口轮廓，彻底告别阿三原生 WinUI 3 沉闷发灰的塑料质感。
- **上层浮动卡片（Liquid Glass Card）**：
  - 核心参数：
    ```css
    background: rgba(255, 255, 255, 0.05);
    backdrop-filter: blur(24px) saturate(210%) contrast(110%);
    border: 1px solid rgba(255, 255, 255, 0.14);
    box-shadow: 0 12px 32px -8px rgba(0, 0, 0, 0.4),
                inset 0 1.2px 1.2px 0 rgba(255, 255, 255, 0.32),
                inset 0 -1px 1px 0 rgba(0, 0, 0, 0.2);
    ```
  - 特点：内边缘具有 `inset` 高光描边，悬浮时平滑放大并增强边缘光亮，具有类似 Apple visionOS 的液态折射质感。

### 2. 侧栏吸附胶囊（Side Capsule Indicator）
- 修复了原先用固定公式（如 `index * 44px`）在不同 DPI/字体缩放下累积漂移的顽疾：
  ```javascript
  indicator.style.top = `${activeBtn.offsetTop}px`;
  indicator.style.height = `${activeBtn.offsetHeight}px`;
  indicator.style.transition = 'top 0.28s cubic-bezier(0.34, 1.25, 0.64, 1)';
  ```
- 严格遵循真实 DOM 元素的物理像素位置对齐。

### 3. 全局抽屉式日志控制台（Global Console Tray）
- **常驻位置**：右侧工作区底部，跨所有 6 个主标签页全局共享。
- **两态切换**：
  - **折叠态（38px）**：呼吸指示灯 + 运行状态 Ready 徽章 + 单行实时 Ticker 跑马灯 + 成功/警告/错误计数器 + 一键展开按钮。完全不挤占上方页面空间。
  - **展开态（240px ~ 480px）**：滑出完整终端面板，支持按 `全部`、`Fastboot`、`ADB`、`9008 EDL`、`Scrcpy`、`系统` 独立分通道过滤。
  - **工具链**：自动滚屏开关、一键复制到剪贴板（带毛玻璃 Toast）、清空日志、放大/还原、快捷键呼出（`Alt + ~`）。
  - **智能自弹起（Auto-Pop）**：当用户在任何页面触发线刷或救砖操作时，控制台自动滑出并流式打印底层命令。

---

## 🛠️ 下一任 Agent 落地技术选型建议

如果后续交由其他 Agent（如 Claude Code, Cursor, Codex）重写落地客户端，推荐以下三种技术路径：

### 方案 A：Tauri 2.0 + Vue 3 / Svelte + Tailwind CSS（⭐⭐⭐⭐⭐ 最佳推荐）
- **优势**：
  1. **原生系统磨砂支持**：Tauri 2.0 配合 `window-vibrancy` 库（或 Windows 上的 `DwmSetWindowAttribute`），可直接开启 Windows 原生真实 Acrylic / Mica 特效，真真正正透出用户桌面！
  2. **极速与低内存**：冷启动 < 0.2 秒，内存仅占用 25~35 MB（相比之下原版 WinUI 约 120MB，Electron 约 160MB）。
  3. **前端原型零损复用**：当前目录下的 `index.html` 和 CSS/Tailwind 可几乎 100% 直接拷贝为组件模板。
  4. **底层与驱动安全**：Rust 后端直接 spawn `fastboot.exe`、`adb.exe`、`scrcpy.exe` 进程，管道输出通过 Tauri 事件（`window.emit`）实时推送到底层控制台，性能强悍且绝不卡死主界面。

### 方案 B：Wails v2/v3 + Go + 前端（⭐⭐⭐⭐ 推荐）
- **优势**：
  - Go 协程极度适合处理 AbDownload 移植的多线程下载引擎和 Sahara 9008 协议握手。
  - 前端同样直接复用本目录原型。

### 方案 C：原有 C# .NET 8 / WinUI 3 继续重构（⭐⭐⭐）
- **若坚持使用原有 C# 源码工程**：
  1. 引入第三方库 `WinUIEx`（提供 `AcrylicSystemBackdrop` 支持真正的窗口透明磨砂）；
  2. 将 `MainWindow.xaml` 底部的 `ctl:LogView` 按照本设计替换为可伸缩的 `Expander` / 抽屉式控制台，并按通道分离日志源；
  3. 使用 Win2D 的 `CanvasControl` 或自定义 `Border` 样式还原液态玻璃内发光高光。

---

## 🚀 快速启动测试方式

在任何终端中运行：
```powershell
# 使用 Edge 应用模式无缝查看原生窗口质感
Start-Process "msedge.exe" -ArgumentList '--app="file:///f:/windows/desktop/test Tao Cat Mi Flash Tools/UI_LiquidGlass_Prototype/index.html" --window-size=1280,880'
```
