# NOTICE — AB Download Manager（C# 移植）

本目录 `Services/AbDownload/` 的代码移植自开源项目 **AB Download Manager**：

- 上游项目：https://github.com/amir1376/ab-download-manager
- 版权所有：Copyright (c) amir1376
- 许可证：Apache License, Version 2.0（全文见 `../../licenses/Apache-2.0.txt`）

## 修改声明（Apache-2.0 第 3 / 4 条）

原项目以 Kotlin / Kotlin Multiplatform 编写。本目录将其下载内核（多连接分段调度、
断点状态持久化、输出文件原子落盘、速度限制、任务状态机等）移植为 C#，并做了适配性修改，包括但不限于：

- 与本工具 `DownloadManager` 任务队列 / 优先级调度的接入；
- 僵尸连接看门狗与分段动态拆分参数调整；
- UI 绑定模型（`DownloadTask`）与日志接口的对接。

移植与修改后的源文件在文件头标注 `Modified`。移植后的代码按 Apache-2.0 分发；
主程序的许可条款见[仓库根目录的 LICENSE](../../../LICENSE)，不适用于本目录的移植代码。
