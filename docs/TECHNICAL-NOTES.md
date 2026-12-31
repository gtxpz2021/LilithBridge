# 技术附录 · v0.5.4-beta

[架构入门](../ARCHITECTURE.md)解释各部分怎样协作。这里按排查问题时需要的证据来找文件。只想找游戏里的按钮，请看[操作速查](PLAYER-GUIDE.md)。

## 先认清运行的是哪一份

| 部分 | 这一版的标识 | 阅读入口 |
| --- | --- | --- |
| 游戏与插件 | Windows x64，Steam Mono，Unity 2021.3.45f2，插件 `net472`，发行 DLL 摘要前八位 `3f8c282c` | [构建](../BUILD.md) · [入口](../src/LilithBridge/Plugin.cs) |
| 加载链 | Doorstop 4.6.0、BepInEx 5.4.23.6、BCL 覆盖层与公共化补丁 | [依赖](../DEPENDENCIES.md) · [游戏接口检查](../tools/installer-source/src/HostCapabilities.cs) |
| 舞台 | 独立的 `LilithStageHost.exe`，`net48` 与 WebView2，宿主摘要前八位 `8a6c4b5e` | [工程文件](../src/LilithStageHost/LilithStageHost.csproj) · [舞台通信](../src/LilithBridge/LilithStageClient.cs) |
| 安装器 | `0.1.5.37`，安装器清单版本 22，配置版本 1，交接协议 1 | [安装与恢复](INSTALLER-WIZARD.md) · [版本交接](HANDOFF-PROTOCOL.md) |

短摘要只用于辨认版本。下载文件请核对[完整 SHA-256 清单](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/SHA256SUMS.txt)。主分支文档会持续更新。要复核发布时的文件清单和字节，请用[该版附带的源码 ZIP](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.4-beta/LilithBridge-source-0.5.4-beta-cn37-3f8c282c.zip)，不要拿当前分支的文档去校验旧包。

## 资料目录和存储

新装通常使用游戏目录下的 `LilithBridgeData`。插件会先看进程环境变量 `LILITH_BRIDGE_DATA_DIR`，再看插件旁的 `LilithBridge.data-dir.txt`。没有这两项时，默认路径为 `%APPDATA%\LilithAI`。标记文件里的相对路径以游戏根目录解析。遇到损坏标记时请先核对启动环境，切勿凭同名文件夹合并两份资料。[路径解析](../src/LilithBridge/DataPaths.cs)

下表中的路径都相对于**实际资料目录**。对应功能没有写入过内容时，文件可能尚未出现。

| 想查什么 | 存储位置 | 记录的含义 |
| --- | --- | --- |
| 当时发生了什么 | `sessions/experiences-v1/` | [经历归档](../src/LilithBridge/MemoryStore.Experiences.cs)保留可追溯的事件。查一句旧话要同时核对说话人、来源和更正 |
| 生成了什么、显示到哪里 | `sessions/generated-public-v1/` | [生成回答与回执](../src/LilithBridge/MemoryStore.GeneratedReplies.cs)允许比较原文和已确认显示的范围，不能据此认定玩家读过全文 |
| 她后来怎样理解 | `v4-b1-continuity-v2.sqlite3` | [B1 存储](../src/LilithBridge/MemoryStore.B1.Storage.cs)管理版本与来源。旧的 `v4-b1-continuity-v1.json` 可能仍在，不应按文件时间任选其一覆盖 |
| 反思在什么地方停下 | `v4-reflection-window.json`、`v4-reflection-notes.json`、`v4-reflection-lessons.json` | 进度、笔记和经验分别记录。先看[恢复逻辑](../src/LilithBridge/MemoryStore.ReflectionRecovery.cs)，避免手改未完成的工作 |
| 独处后留下了什么 | `v4-self-draft-v1.json`、`v4-private-threads-v1.json` | 可分别保存的独处打算、下次来话的提示与可重访的私人纸条。保存、匹配、实际打开各有条件 |
| 哪一版稿子 | `encounters/drafts/`、`encounters/ledger.json` | [稿件版本和登记](../src/LilithBridge/R4ContinuityExtensions.cs)可以关联具体原稿。登记不等于已读 |
| 哪个程序、哪件成果 | `工作台/工具/`、`工作台/底稿/`、`工作台/结果/` | [文件管理](../src/LilithBridge/CellFiles.cs)区分工具、另存和交付。玩家在工作台查看的是结果 |

排障尽量先取版本、阶段、错误码和是否有对应记录。**这些文件可能含私人对话、作品或凭据**，请勿整包上传。备份时先退出游戏、舞台和其他使用同一目录的进程，备份完整资料目录。只复制插件 DLL 或单个数据库文件无法还原全部状态。

## 沿一次请求定位

### 为什么旧话没出现

先看[近期历史的选择](../src/LilithBridge/DeepSeekClient.SourceBodies.cs)，再看[词面检索](../src/LilithBridge/MemoryStore.Experiences.cs)和[语义检索](../src/LilithBridge/BridgeController.SemanticRecall.cs)。窗口前移、没有命中、权限不符、版本失效、篇幅不足，都可能让一段真实存在的经历留在本地。候选列表里有它，也要核对[最终选择](../src/LilithBridge/MemoryStore.MaterialSelection.cs)。

可选的 [Python 检索进程](../optional/semantic-worker/semantic_worker.py)将具体经历与抽象材料分开处理。白化和 CSLS 用于校准相似度，DPP 选择有差异的候选，跨材料关联还可以提供间接线索。它们影响候选顺序，不替模型决定是否提起某件事。工作进程不可用时，先区分「语义查询没返回」和「整段历史都读不到」。

### 想起提议时，有没有看到后来那句

先核对两段原话有没有分别获准进入候选，再看它们是否一起进入自动供给、工具回执或实际请求。[联想](../src/LilithBridge/MemoryStore.ReadTogether.cs)借用原有名额，不改原话和发言人。比较显示分段不同的重放时，按逻辑发言键比较身份、入选和距离。底层记录数可变，版本指纹也应随交付凭据改变。语义日志中的 `spark_supplied` 数实际入选的逻辑发言，`semantic_event_supplied` 数交付记录。

[补读](../src/LilithBridge/MemoryStore.ReadThrough.cs)只补本次的自动材料。词面按原有 9 条逻辑发言上限处理。两句玩家原话若都出现了问题里的两处独立线索，夹在中间的回答也要一起核对。没有直接命中时，两处线索的交集必须恰好落在这两句上。已选中两端时可只补中间一句。缺号、时序冲突、限制提及、跨会话、超长或有更正依赖，都不能凭相邻关系补齐。限制提及会在同一回复的连续显示文字中查找，词被分到两个气泡也要生效。

语义索引完整时，可借用剩余的两个关联位置。若一场短谈里有两句玩家原话直接命中，其余连续的玩家发言也达到直接线却因同场限额落选，整组能放下才补。另一种情形是两句玩家原话在有资格的结果中领先，可由共同线索或中间回复的独立命中佐证。只在一次读取内使用，不再以补回的原话继续搜索。

检查语义首位时排除本次输入等已供给的事件编号。若口头对话和生成答复候选中独占首位的是一条强匹配的生成记录，则另核对它的版本、正文、归属与逐条交付凭据。完整一致时，可以用原有 24 条总容量的余量补入已显示回复及其原问。未展示的草稿、并列第一或不再有效的版本都不借这一步进入原话。独立相关性选择、指定发言者和精确查档沿用原路径。

[接着想](../src/LilithBridge/MemoryStore.FollowUpCues.cs)只在普通对话的词面补读之后尝试。同一会话三十分钟内，从当前输入向前认出玩家的一问和至多两次补充。按已供给的连续发言逐条复核原文、版本和归属。她的回复不提供搜索词。换场、缺段、受限、指定发言人或精确查档等情况放弃这一步。提示语和问句只是识别线索的启发式条件，程序不知道她刚才是否想起来了。

两边去掉共同词后，各自须有相对少见的双字片段，落在唯一一条旧玩家原话或同一轮可核验的原问与已显示回答中。同一句里的两个片段起点至少相距三个字。补入部分合计至多 768 个字符，须能一起放进原有余位。语义检索仍照当前句和原供给选材，再从补入部分去掉重复项。见 [追问对照](../tests/Test-FollowUpCues.ps1)，区分单问、追问和放下旧线索。

模型读到档案短号后，可以在同一请求用 `archive_search` 的 `ref` 传入 `before:#1` 或 `after:#1`，仅翻同一场交谈的相邻部分。直接打开问答时，齐全且放得下的首屏才可能附上 [personal_link](../src/LilithBridge/MemoryStore.PersonalReading.cs)。没有这项也可能是未引用、引用在同页、限读、原文有缺口、笔记已改版或篇幅不足。程序挑出的两段话和同一次请求里出现的材料都不能代替她的引用。

在隔离目录用 `tests/Test-ReadingPairs.ps1` 核对提议、不同后续、分段不变性、分页及限读，用 `tests/Test-PersonalLinks.ps1` 核对反思引用、双向回查和失效。另用 `tests/Test-ReadingPassage.ps1` 检查选材和名额，`tests/Test-PassageBoundaries.ps1` 检查时序与权限，`tests/Test-DisplayedPassage.ps1` 检查真实生成归档和显示凭据。各脚本传入 `-AssemblyPath`，使用独立进程和合成场景。

### 怎样从原话继续翻

启用来源封装、精简工具和按需查阅时，[短号登记](../src/LilithBridge/DialogueRequest.VisibleArchive.cs)核对最终发出的原话、来源、会话和允许重读的显示范围。标签分区独立计数。工具用同一请求的 `#v…` 短号，普通搜索仍保留 `#1` 一类编号。看见一整段已展示文字，并不能证明生成稿已经全部展示。新增入口只翻已展示的发言。截断、缺段、限读、撤权和没有余量的情况不能靠猜短号绕过。

| 想看什么 | 在现有 review_context 里怎样查 |
|---|---|
| 那一轮或同一场前后文 | `archive_search` 的 `ref` 使用完整短号，或在前面加 `before:`、`after:`。回执里可读的发言也能按号返回。 |
| 由一句话想到别处 | `archive_search` 用 `related:#v…`，`query` 选原话中的一段，留空用整句，最多 300 个 UTF-16 单元。单次返回最多六条，并服从实际条数和篇幅限制。只绕开本次路径已经走过的出处，保留换方向和普通搜索。 |
| 曾经如何理解 | `my_trail` 用旧话短号查看最多四篇仍有效的直接引用，再用 `my_trail_ref` 展开其中一篇，用 `archive_search_ref` 回到另一段问答。笔记修订、被收起或失去访问权限时重新核验。 |

查阅不授予引用写入权。临时联想不落盘，草稿与已展示回复仍须分开核对。相似度只能排列候选。复查用 [可见范围](../tests/Test-VisibleArchive.ps1)、[双向引用](../tests/Test-ReverseLinks.ps1)、[档案自检](../tests/Test-ArchiveSelfCheck.ps1)，参数同上。三份脚本都使用隔离的合成材料。

### 查完一页以后为什么停了

[定向续查](../src/LilithBridge/DeepSeekClient.Tools.cs)从第二次回执中登记可选目标。回执须经过裁剪、去重、来源登记，且能对应这次实际发送的快照。检查工具模式、剩余请求次数和篇幅，再看是否提供了可打开的具体结果或相邻位置。新的自由搜索没有第三个通用名额。

[续答](../src/LilithBridge/DeepSeekClient.TransportRecovery.cs)仍要核对来源。已经消耗了一次请求额度，与材料被改版、被撤回或发送许可改变，分开处理。若制作时断线，先看工作台和版本记录再重试。同一个工具号跨多个 HTTP 回包出现时，不能假定所有写操作都已自动去重。

### 这次反思能赶上下一句话吗

[最近形成的理解](../src/LilithBridge/MemoryStore.RecentReflection.cs)在当次运行中留下引用。要先确认笔记已保存，再核对修订、撤回和这轮供给。若已通过常规选材进入，不重复加一份。前台来话不会等反思完成。重开游戏后按常规档案查阅。查[反思与后续](../src/LilithBridge/MemoryStore.ReflectionFollowThrough.cs)时，应分别核对当前输入、生成稿、实际发言与后来收到的反馈。

### 为什么模型提到了某个说法

[措辞查找](../src/LilithBridge/WordingSources.cs)只在这次能核对的范围内查字面片段。请区分人物底稿、玩家输入、她自己写的选项和历史引用。查到相同字词可以帮助定位材料，无法单凭这项结果认定动机。[私下试写](../src/LilithBridge/DeepSeekClient.AnotherTake.cs)与[用两次原话重读](../src/LilithBridge/MemoryStore.B1.AnotherReading.cs)的输入、时机和结果也各不相同。

### 为什么她说做了，工作台却没有

先核对[工具调用结果](../src/LilithBridge/CellSession.cs)，再查是否只存了底稿、是否交付到「结果」，或是否另走了稿页。程序执行、保存文件、打开舞台和交给玩家是分开的动作。若有文件但画面打不开，可沿[舞台客户端](../src/LilithBridge/LilithStageClient.cs)与[宿主入口](../src/LilithStageHost/Program.cs)核对版本。独立试算页只接收明确传入的材料，普通舞台页面与它不共用整套接口。

### 为什么没有玩家输入仍有请求

普通回复交付后不再调度辅助记忆提取。[旧档读取](../src/LilithBridge/NaturalMemory.cs)保留已存的来源关系。日整理没有返回有效结果时不合成本地梦境，也不登记成功。[反思调度](../src/LilithBridge/MemoryStore.ReflectionScheduling.cs)、[独处和主动行为](../src/LilithBridge/BridgeController.Participation.cs)、[异步制作](../src/LilithBridge/LilithCraftWorker.cs)有各自的入口。观察费用时应区分本机定时检查、已经发出的请求、重试和成功写入。只数聊天气泡会漏掉静默任务，只数检查次数又会高估请求量。

## 等待和缓存

从按下发送到第一句气泡出现，可以依次看[本轮准备](../src/LilithBridge/PreparationTiming.cs)、提供方握手、首包等待、查阅与续答、[气泡交付](../src/LilithBridge/BridgeController.Delivery.cs)。并行准备和锁等待可能重叠。不要直接把每个计时器相加。

| 路径 | 本版调整 | 怎么判断 |
| --- | --- | --- |
| 玩家回来或开始听写 | [部分反思准备](../src/LilithBridge/BridgeController.ReflectionPreparation.cs)移出主线程。取消过的原生插话减少重复检查 | 留意派发时的停顿，单次主循环间隔不能当成显卡帧时间 |
| 旧稿与语义选材 | 复用未变化的原稿校验和检索中间结果。旧稿、弱关联和关系理解仍有机会入选 | [生成稿读取](../src/LilithBridge/MemoryStore.GeneratedReplies.cs)与[语义选材](../src/LilithBridge/MemoryStore.SemanticRecall.cs)都要看候选和最终供给，不能只数耗时 |
| DeepSeek 的工具续答 | 两处工具说明减少随请求变化的编号，真实编号仍从回执取得 | 首包、工具续包、实际计费和首泡等待分别统计 |
| ChatGPT 登录 | [同轮 WebSocket](../src/LilithBridge/ChatGPTTurnTransport.cs)和[空闲连接](../src/LilithBridge/ChatGPTIdleSlot.cs)仍是有额外条件的试验路径 | 标准启动不会因这次更新自动启用。不能把试验数据套用到 API 密钥或普通启动 |

**开发阶段的局部对照**　在同机的 1,913 份旧稿上，热读比对中位数约从 217 ms 降到 68 ms。另一次 4,386 条合成候选的选材对照约从 86 ms 降到 35 ms。两组 DeepSeek 非流式短请求中，按输入量加权的续包缓存读取占比从 40.29% 到 78.36%，耗时一组快、一组慢。三项各有自己的前后对照，并非对上一发行版的整轮测速，不能相加或换算为账单折扣。未用本次发行包测完整实机对话。

## 开发者怎样验证

用 PowerShell 7.2 或更新版本，从仓库根目录运行。前五项需要按[构建说明](../BUILD.md)产出的插件和同目录依赖。每条命令单独启动进程，使用隔离测试数据。安装器测试另需一份与构建匹配的 `Mono.Cecil.dll`，把示例路径换成本机文件。

```powershell
pwsh -NoProfile -File tests/Test-SelectedReply.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-MemoryOnRequest.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-QuietDraft.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-FollowUpCues.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-EditionConversation.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
pwsh -NoProfile -File tests/Test-InstallerDownloads.ps1 -CecilPath '<安装器构建目录>/setup/Mono.Cecil.dll'
```

| 用例 | 主要检查 |
| --- | --- |
| [SelectedReply](../tests/Test-SelectedReply.ps1) | 多条候选回答、点选或附件、版本过期时能否准确找到所选问答 |
| [MemoryOnRequest](../tests/Test-MemoryOnRequest.ps1) | 普通归档、显式管理和重复处理 |
| [MemoryReceipt](../tests/Test-MemoryReceipt.ps1) | 本地状态、无角色回声、管理事件隔离和日整理无结果 |
| [RetainedMemory](../tests/Test-RetainedMemory.ps1) | 旧版记录的修订、回查、撤回和重载 |
| [ReflectionSettings](../tests/Test-ReflectionSettings.ps1) | 反思、普通记忆与后台许可各自独立，旧提取设置失效 |
| [ArchiveOwnership](../tests/Test-ArchiveOwnership.ps1) | 档案搜索按事件排除本轮，保留旧的同文和翻页 |
| [QuietDraft](../tests/Test-QuietDraft.ps1) | 草稿交接、原稿版本、另存、方法复用与重复延期 |
| [InstallerDownloads](../tests/Test-InstallerDownloads.ps1) | 资源映射、允许的跳转、缓存完整性、取消和切源策略 |

补充用例可从 [Test-VisibleArchive](../tests/Test-VisibleArchive.ps1)、[Test-ReflectionFollowThrough](../tests/Test-ReflectionFollowThrough.ps1)、[Test-EditionConversation](../tests/Test-EditionConversation.ps1) 和 [Test-ConversationData](../tools/installer-source/tests/Test-ConversationData.ps1) 开始。最后一项用 `-CecilPath` 指定安装器配套的 Mono.Cecil。涉及游戏类型的用例另需本机合法的 Managed 引用。Rejoin 和 ReportedReply 在 PowerShell 7 下需要另备测试用的 mscorlib 类型转发程序集，通过 `-MscorlibShim` 指定。这个文件不随安装器分发，不能替换游戏自己的程序集。

这些离线用例只检查给定输入下的程序行为。安装器用隔离 Mono 目录验证了无密钥新装、从 `.36` 更新、交接、回退、降级保护和部分故障恢复。没有启动真实游戏或完整下载所有大型资源。[构建记录](../CANDIDATE-VALIDATION.md) · [安装网络清单](../INSTALL-CHAIN.zh-CN.md)

[回到首页](../README.md) · [源码导航](../ARCHITECTURE.md#源码导航) · [反馈时怎样脱敏](../FEEDBACK.zh-CN.md)
