# 技术附录 · v0.5.3-beta

[架构入门](../ARCHITECTURE.md)解释各部分怎样协作。这里按排查问题时需要的证据来找文件。只想找游戏里的按钮，请看[操作速查](PLAYER-GUIDE.md)。

## 先认清运行的是哪一份

| 部分 | 这一版的标识 | 阅读入口 |
| --- | --- | --- |
| 游戏与插件 | Windows x64，Steam Mono，Unity 2021.3.45f2，插件 `net472`，发行 DLL 摘要前八位 `c07095aa` | [构建](../BUILD.md) · [入口](../src/LilithBridge/Plugin.cs) |
| 加载链 | Doorstop 4.6.0、BepInEx 5.4.23.6、BCL 覆盖层与公共化补丁 | [依赖](../DEPENDENCIES.md) · [游戏接口检查](../tools/installer-source/src/HostCapabilities.cs) |
| 舞台 | 独立的 `LilithStageHost.exe`，`net48` 与 WebView2，宿主摘要前八位 `0fc6d76c` | [工程文件](../src/LilithStageHost/LilithStageHost.csproj) · [舞台通信](../src/LilithBridge/LilithStageClient.cs) |
| 安装器 | `0.1.5.36`，安装器清单版本 21，配置版本 1，交接协议 1 | [安装与恢复](INSTALLER-WIZARD.md) · [版本交接](HANDOFF-PROTOCOL.md) |

短摘要只用于辨认版本。下载文件请核对[完整 SHA-256 清单](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/SHA256SUMS.txt)。主分支文档会持续更新。要复核发布时的文件清单和字节，请用[该版附带的源码 ZIP](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.3-beta/LilithBridge-source-0.5.3-beta-cn36-c07095aa.zip)，不要拿当前分支的文档去校验旧包。

## 资料目录和存储

新装通常使用游戏目录下的 `LilithBridgeData`。插件会先看进程环境变量 `LILITH_BRIDGE_DATA_DIR`，再看插件旁的 `LilithBridge.data-dir.txt`。没有这两项时，默认路径为 `%APPDATA%\LilithAI`。标记文件里的相对路径以游戏根目录解析。遇到损坏标记时请先核对启动环境，切勿凭同名文件夹合并两份资料。[路径解析](../src/LilithBridge/DataPaths.cs)

下表中的路径都相对于**实际资料目录**。对应功能没有写入过内容时，文件可能尚未出现。

| 想查什么 | 存储位置 | 记录的含义 |
| --- | --- | --- |
| 当时发生了什么 | `sessions/experiences-v1/` | [经历归档](../src/LilithBridge/MemoryStore.Experiences.cs)保留可追溯的事件。查一句旧话要同时核对说话人、来源和更正 |
| 生成了什么、显示到哪里 | `sessions/generated-public-v1/` | [生成回答与回执](../src/LilithBridge/MemoryStore.GeneratedReplies.cs)允许比较原文和已确认显示的范围，不能据此认定玩家读过全文 |
| 她后来怎样理解 | `v4-b1-continuity-v2.sqlite3` | [B1 存储](../src/LilithBridge/MemoryStore.B1.Storage.cs)管理版本与来源。旧的 `v4-b1-continuity-v1.json` 可能仍在，不应按文件时间任选其一覆盖 |
| 反思在什么地方停下 | `v4-reflection-window.json`、`v4-reflection-notes.json`、`v4-reflection-lessons.json` | 进度、笔记和经验分别记录。先看[恢复逻辑](../src/LilithBridge/MemoryStore.ReflectionRecovery.cs)，避免手改未完成的工作 |
| 独处后留下了什么 | `v4-self-draft-v1.json`、`v4-private-threads-v1.json` | 一个暂存位置与多张可重访的私人纸条。保存、匹配、实际打开各有条件 |
| 哪一版稿子 | `encounters/drafts/`、`encounters/ledger.json` | [稿件版本和登记](../src/LilithBridge/R4ContinuityExtensions.cs)可以关联具体原稿。登记不等于已读 |
| 哪个程序、哪件成果 | `工作台/工具/`、`工作台/底稿/`、`工作台/结果/` | [文件管理](../src/LilithBridge/CellFiles.cs)区分工具、另存和交付。玩家在工作台查看的是结果 |

排障尽量先取版本、阶段、错误码和是否有对应记录。**这些文件可能含私人对话、作品或凭据**，请勿整包上传。备份时先退出游戏、舞台和其他使用同一目录的进程，备份完整资料目录。只复制插件 DLL 或单个数据库文件无法还原全部状态。

## 沿一次请求定位

### 为什么旧话没出现

先看[近期历史的选择](../src/LilithBridge/DeepSeekClient.SourceBodies.cs)，再看[词面检索](../src/LilithBridge/MemoryStore.Experiences.cs)和[语义检索](../src/LilithBridge/BridgeController.SemanticRecall.cs)。窗口前移、没有命中、权限不符、版本失效、篇幅不足，都可能让一段真实存在的经历留在本地。候选列表里有它，也要核对[最终选择](../src/LilithBridge/MemoryStore.MaterialSelection.cs)。

可选的 [Python 检索进程](../optional/semantic-worker/semantic_worker.py)将具体经历与抽象材料分开处理。白化和 CSLS 用于校准相似度，DPP 选择有差异的候选，跨材料关联还可以提供间接线索。它们影响候选顺序，不替模型决定是否提起某件事。工作进程不可用时，先区分「语义查询没返回」和「整段历史都读不到」。

### 为什么模型提到了某个说法

[措辞查找](../src/LilithBridge/WordingSources.cs)只在这次能核对的范围内查字面片段。请区分人物底稿、玩家输入、她自己写的选项和历史引用。查到相同字词可以帮助定位材料，无法单凭这项结果认定动机。[私下试写](../src/LilithBridge/DeepSeekClient.AnotherTake.cs)与[用两次原话重读](../src/LilithBridge/MemoryStore.B1.AnotherReading.cs)的输入、时机和结果也各不相同。

### 为什么她说做了，工作台却没有

先核对[工具调用结果](../src/LilithBridge/CellSession.cs)，再查是否只存了底稿、是否交付到「结果」，或是否另走了稿页。程序执行、保存文件、打开舞台和交给玩家是分开的动作。若有文件但画面打不开，可沿[舞台客户端](../src/LilithBridge/LilithStageClient.cs)与[宿主入口](../src/LilithStageHost/Program.cs)核对版本。独立试算页只接收明确传入的材料，普通舞台页面与它不共用整套接口。

### 为什么没有玩家输入仍有请求

[辅助记忆筛选](../src/LilithBridge/NaturalMemory.cs)、[反思调度](../src/LilithBridge/MemoryStore.ReflectionScheduling.cs)、[独处和主动行为](../src/LilithBridge/BridgeController.Participation.cs)、[异步制作](../src/LilithBridge/LilithCraftWorker.cs)有各自的入口。观察费用时应区分本机定时检查、已经发出的请求、重试和成功写入。只数聊天气泡会漏掉静默任务，只数检查次数又会高估请求量。

## 开发者怎样验证

用 PowerShell 7.2 或更新版本，从仓库根目录运行。前三项需要按[构建说明](../BUILD.md)产出的插件和同目录依赖。每条命令单独启动进程，使用隔离测试数据。安装器测试另需一份与构建匹配的 `Mono.Cecil.dll`，把示例路径换成本机文件。

```powershell
pwsh -NoProfile -File tests/Test-SelectedReply.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-MemoryOnRequest.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-QuietDraft.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-InstallerDownloads.ps1 -CecilPath '<安装器构建目录>/setup/Mono.Cecil.dll'
```

| 用例 | 主要检查 |
| --- | --- |
| [SelectedReply](../tests/Test-SelectedReply.ps1) | 多条候选回答、点选或附件、版本过期时能否准确找到所选问答 |
| [MemoryOnRequest](../tests/Test-MemoryOnRequest.ps1) | 普通归档、明确记忆请求、请求内容和重复处理 |
| [QuietDraft](../tests/Test-QuietDraft.ps1) | 草稿交接、原稿版本、另存、方法复用与重复延期 |
| [InstallerDownloads](../tests/Test-InstallerDownloads.ps1) | 资源映射、允许的跳转、缓存完整性、取消和切源策略 |

这些用例能验证程序在给定输入下的行为。它们无法衡量模型在一周后是否会主动想起一件事，也不能证明每个网络环境都能下载完整资源。`v0.5.3-beta` 的安装验收使用隔离的 Mono 游戏目录和本地检索资源，覆盖新装、从 `.35` 升级、交接、回退和部分故障恢复。没有在这轮验收中启动玩家的真实游戏或完整下载所有大型资源。详见[构建记录](../CANDIDATE-VALIDATION.md)与[网络抽查](../INSTALL-CHAIN.zh-CN.md)。

[回到首页](../README.md) · [源码导航](../ARCHITECTURE.md#源码导航) · [反馈时怎样脱敏](../FEEDBACK.zh-CN.md)
