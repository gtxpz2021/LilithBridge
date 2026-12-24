# LilithBridge 架构入门

**一段话离开聊天窗口以后，还能怎样参与下一次相处？**

假设你们给一家旧书店画了张招牌。你说「周六再改」，她刚答到一半，你就打断了她。过了几天，你只问「那盏灯，换成暖色怎么样？」

要接上这句话，程序得能找回当时的原话，分清她说到哪里，找到那一版图，还得容许她今天有不同的看法。这几件事各有自己的记录，能单独核对。她也可以把旧事放在一边，只接眼前这一句。

本文对应 [v0.5.3-beta · 留到下次见面](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.3-beta)，适用于 Windows x64 上的 Steam Mono 版。想直接体验可以看[玩家指南](NORMAL-USE.zh-CN.md)。想改代码可以从[源码导航](#源码导航)开始。

[一次对话](#一次对话) · [旧话与新的理解](#旧话与新的理解) · [独处和下一次见面](#独处和下一次见面) · [从底稿到作品](#从底稿到作品) · [运行位置与费用](#运行位置与费用) · [源码导航](#源码导航)

## 一次对话

`BridgeController` 负责把游戏事件、对话请求和实际显示串起来。`MemoryStore` 负责保存经历，在权限和篇幅允许的范围内挑选材料。两者都按职责拆成多个 C# `partial` 文件。

```mermaid
flowchart TD
    A["文字、听写、点选或指向作品"] --> B["确定本轮输入与来源"]
    B --> C["组装近期对话和获准的材料"]
    H[("本机经历、笔记与作品")] --> C
    C --> D["当前对话模型"]
    D --> E["气泡、表情与可选语音"]
    E -->|"记录实际显示的部分"| H
    D -.->|"按需查阅或制作"| F["工具检查权限与版本"]
    F -->|"返回实际结果"| D
    H -.-> G["空闲时回顾或续写"]
    G -.->|"另存理解、纸条或底稿"| H
```

实线画出一次交互，虚线表示可选工作。一次请求可以直接得到回答，也可能经过几次工具调用。后台任务有各自的触发条件，图中的回路没有固定执行频率。

### 谁说的，谁看到了

| 时刻 | 记录能说明什么 | 不能据此推断什么 |
| --- | --- | --- |
| 你发出一句话 | 有来源标记时，能分辨直接提交、点选她写好的选项、收起选项后另写、只递交附件等情况 | 直接提交无法区分亲手输入、听写或粘贴。旧记录缺标记时保留未知 |
| 模型生成回答 | 符合归档条件的公开回答可以保留生成原文，另附显示记录 | 生成文本不等于已经展示，也不包含模型的隐藏推理 |
| 气泡显示到一半被打断 | 助手对话历史按实际显示的文字记账。回看时可按原先的轮次归并气泡 | 没有显示凭据的后半句不能冒充双方聊过的内容。已显示也无法证明玩家读过 |
| 她说「我把图留好了」 | 对话记录能证明她说过这句话 | 是否保存成功要看工具回执、作品版本和实际文件 |

因此，招牌的例子里可以同时存在一份较长的生成原文和一条较短的聊天记录。紧接着下一轮可以承接一段没说完的话。短期承接结束以后，符合条件的原稿仍可能通过专门的回看路径找到。两种记录用途不同。

这一段的实现分布在 [输入来源](src/LilithBridge/UtteranceAttribution.cs)、[交付](src/LilithBridge/BridgeController.Delivery.cs)、[生成原文归档](src/LilithBridge/MemoryStore.GeneratedReplies.cs) 和 [回看时如何表述显示范围](src/LilithBridge/GeneratedReplyMaterial.cs)。

## 旧话与新的理解

对话窗口有长度限制。本地存储的跨度可以更长，但每次发送给模型的只是当轮选中的一部分。**存下来、找得到、送进请求、用在回答里，是四件不同的事。**

### 能想起哪一段

1. **近期对话**　[近期窗口](src/LilithBridge/DeepSeekClient.SourceBodies.cs)可以按锚点分步前移。游戏原生台词有[单独的供给规则](src/LilithBridge/MemoryStore.NativeDialogueSupply.cs)。[历史投影](src/LilithBridge/HistoryProjection.cs)把分段显示的内容整理成可读的轮次。相对稳定的角色设定与本轮变化的材料分开组织，具体缓存效果取决于模型服务。
2. **关联线索**　[词面检索](src/LilithBridge/MemoryStore.Experiences.cs)能找书店的名字和提到「周六」的那一回。可选的 [BGE 工作进程](optional/semantic-worker/semantic_worker.py)还可以按意思找相关经历。它分别处理对话经历 `X_exp` 与可牵起相关经历的抽象材料 `X_abs`，再做邻域校准和多样性筛选。详情见[技术附录](docs/TECHNICAL-NOTES.md)。
3. **挑选与核对**　[材料选择](src/LilithBridge/MemoryStore.MaterialSelection.cs)受相关性、当前讨论范围、资料许可与可用篇幅限制。回看时还要核对来源、版本和后来的更正。旧话被找到了，也可能没有进入这一轮。
4. **继续翻阅**　现有线索太短时，模型可以按需用 `review_context` 查原话、问答或稿页，也可以用 `revisit_thought` 追溯一条想法的来处。工具返回的范围由这次请求和当前权限共同决定。只得到一条线索时，不能当作已经读过整篇。

当你说「那盏灯」时，直接从工作台指出图中的位置，可以减少它与另一幅夜景混淆的机会。即使有语义检索，程序也不能凭这三个字认定你指的是哪盏灯。

### 可以改口，也可以保留两种读法

**经历**保存当时说了什么。**B1** 是项目里对一套带出处的理解记录的简称。后台可以在回顾交流后形成一条理解，也能修订它、给它补上适用条件，或把一条已不常用的想法收起来。理解的变化不会反过来改写当时的对话。反思笔记、经验和关系理解也有各自的来源与适用范围。

「周六再改」可能是一个约定，也可能只是那天想先休息。系统留出了几种重新考虑的机会。

| 想核对的问题 | 实际做法 | 边界 |
| --- | --- | --- |
| 这句话当时出现在哪里 | [措辞来源](src/LilithBridge/WordingSources.cs)可以在本轮实际可核对的材料、角色底稿和选入的笔记里找相同片段 | 字面重合无法证明生成原因。没找到也不能证明从未见过 |
| 如果今天再回答一次 | [私下试写](src/LilithBridge/DeepSeekClient.AnotherTake.cs)可以只取当年的一句话，不附旧答、其余历史或检索材料，也可暂不附角色底稿 | 有条件且限次，可能多一次模型请求。试写本身不会作为新气泡发给玩家 |
| 之前的理解会不会先入为主 | [后台重读](src/LilithBridge/MemoryStore.B1.AnotherReading.cs)可以用先前的理解找到两次相关谈话，再暂时放下原来的解释，重读两回原话 | 两种读法共享来源。新的理解不自动胜出，也不算第二份独立证据 |
| 我下次还想核对什么 | [留给下一次回答的问题](src/LilithBridge/AnswerQuestion.cs)可以在后续回看时连同当时的话一起取回 | 留下问题不会强制下一轮公开追问 |

这些机制能让她检查收到过什么、比较不同回答。它们都不能直接解释模型生成某句话的全部原因。

## 独处和下一次见面

游戏开着、你没有说话时，回顾、制作和主动开口仍是不同的决定。比如，她可以独自改完招牌，把底稿收起来，等下次再决定要不要给你看。

| 想留下什么 | 如何保存 | 以后怎样再出现 |
| --- | --- | --- |
| 想稍后接着做，或等下一次对话再看的一件事 | [暂存草稿](src/LilithBridge/R4ContinuityExtensions.cs)使用一个位置，区分独处与下次交谈 | [主动行为调度](src/LilithBridge/BridgeController.Participation.cs)结合在场、专注、冷却、来源与制作进度判断机会 |
| 想等到某个场合再翻的一页 | [私人纸条](src/LilithBridge/MemoryStore.FutureThreads.cs)可以分别保存、修订和收起 | [选页](src/LilithBridge/BridgeController.FutureThreads.cs)在普通话题匹配且可以查阅时，可能只提示「有一页可翻」。模型可选 `my_pages` 再取内容 |
| 某一版文字、程序或图 | 原稿以独立版本保存。需要时可以把它和一张纸条关联 | 下次先核对那一版是否仍可用。可以只看原稿，也可以以它为基础继续做 |

从暂存草稿转为长期纸条时，先确认写入成功再腾出原来的位置。多留一张纸条不会额外设一个后台闹钟。没有进展的原样延期会等待新的互动，只有改字而反复重约时会拉长间隔。开场失败也有重试限制。其他独立任务仍可能运行。

这里有一个实际取舍。即使她留了纸条，下次也可能只看到翻页的机会，然后选择不翻。这样做保留了沉默和改主意的余地，代价是无法保证一次暗示就能接上旧话。

## 从底稿到作品

**舞台、试算环境和交付给玩家的作品**分别由不同组件管理。

- **稿页**　从输入框右侧的「⋯ → 历史记录与稿页 → 稿页」可以找她交来的文字或互动作品。选择「聊选段」会把你指的内容带回输入框。是否打开过稿页与是否在聊天中讨论过它分别记录。
- **工作台**　「⋯ → 工作台 · 看结果」可以查看交付的文件，放大图片后点一处再选「聊这里」。[文件管理](src/LilithBridge/CellFiles.cs)把底稿和结果分开。另存一份草稿并不会自动弹窗。
- **舞台**　游戏里的 [LilithStageClient](src/LilithBridge/LilithStageClient.cs) 与独立的 [LilithStageHost](src/LilithStageHost/Program.cs) 通信。共同画桌保存各自图层，双人游戏按实际动作推进。收到一张 [游戏信笺](src/LilithBridge/MemoryStore.PlayAgain.cs) 后，可以回到当时的一手再试，不必把整局重开。
- **程序**　[试算环境](src/LilithStageHost/StageForm.Cell.cs)在独立页面的 Web Worker 中运行 JavaScript。程序取得本次交给它的输入，不能直接遍历房间或联网。运行有时限，成功、失败和输出会返回调用方。画面展示另受[舞台资源规则](src/LilithBridge/StageAirlockPolicy.cs)限制，联网查证走单独的能力。

### 她能复用自己想出来的办法吗

假设她上次写过一个小程序，对照两个版本的招牌文案，找出改动过的词。这次她想用同一个办法，对照两段刚翻到的旧话。

1. [试用与留存](src/LilithBridge/CellSession.cs)可以为成功跑过的程序保留用法，关联具体的程序版本，必要时也关联一份指定的原稿。
2. 再次使用时，[输入核对](src/LilithBridge/CellKeptReading.cs)会检查程序和原稿，并要求她在本轮重新选择符合用途的回看材料。不会顺手把上一次的玩家原话、参数和结果全带过来。
3. 当次运行得到新的结果。她可以读它、改程序、另存作品，也可能就此放下。只有实际运行的回执能说明这次用了那个办法。

这是一个具体的延续途径。另有实验开关 `session_read_methods.enabled`，默认关闭。它与上面的程序复用路径分开。

## 运行位置与费用

| 工作 | 在哪里发生 | 何时可能产生额外请求 |
| --- | --- | --- |
| 对话、回看、反思与制作 | 由当前提供方和各类任务设置决定 | 使用云端时，实际发送的内容可能包含获准的历史、记忆、作品片段或按需取得的截图。私下试写、后台整理和制作都可能调用模型 |
| 本机对话试用 | [Qwen3.5 9B](src/LilithBridge/LocalInference.cs) 需另有运行文件和权重，发行包未提供 | 缺包时点选会保留当前服务。切换成功后对话与启用的后台任务共用本机模型，关闭联网查证。失败不会自动切回云端 |
| 语义检索 | 可选本机 Python 进程与 BGE | 本机检索本身不调用聊天服务。选入上下文的片段仍可能随云端请求发送 |
| 听写与播报 | 可选 SenseVoice 与 Qwen3-TTS 语音包 | 音频在本机处理。确认发送的听写文本遵循普通对话的发送规则 |

主对话和后台请求分别受设置约束。普通对话结束后，[辅助记忆判断](src/LilithBridge/NaturalMemory.cs)会先做本地筛选，减少无事可做时的额外请求。关闭某条路径不代表其他任务也停止。换回云端后，仍获准使用的本机历史也可能再次进入请求。

看屏、理解保存和按需回看可在「模型与资料 → 对话过程」核对。旧配置的首次迁移有例外，详见[玩家指南](NORMAL-USE.zh-CN.md)。诊断时应分辨**记录保存在本机**与**本次允许发给谁**。不要公开资料目录、密钥、完整提示词或玩家原话。

## 源码导航

| 想追踪的问题 | 从这里读起 |
| --- | --- |
| 游戏怎样接入插件 | [入口](src/LilithBridge/Plugin.cs) → [游戏事件](src/LilithBridge/NativeHooks.cs) → [控制器](src/LilithBridge/BridgeController.cs) |
| 回车、输入法与中断 | [回车判定](src/LilithBridge/SubmitEnterGate.cs) · [请求归属](src/LilithBridge/DialogueRequest.cs) · [气泡](src/LilithBridge/NativeBubblePresenter.cs) |
| 模型看到了哪些材料 | [上下文构建](src/LilithBridge/ContextBuilder.cs) · [请求发送许可](src/LilithBridge/RequestSendPermission.cs) · [回看](src/LilithBridge/ReviewContext.cs) |
| 一条理解如何变动 | [事后回顾](src/LilithBridge/MemoryStore.B1.Reconsideration.cs) · [反思流程](src/LilithBridge/MemoryStore.B1.ReflectionFlow.cs) · [存储](src/LilithBridge/MemoryStore.B1.Storage.cs) |
| 稿页、圈图和双人活动 | [历史与稿页](src/LilithBridge/NativeHistoryWindow.cs) · [结果与圈选](src/LilithBridge/NativeHistoryWindow.Files.cs) · [共同回合](src/LilithBridge/BridgeController.SharedTurn.cs) · [画桌](src/LilithStageHost/StageForm.Atelier.cs) |
| 运行小程序和复用做法 | [工具定义](src/LilithBridge/LilithCode.cs) · [材料输入](src/LilithBridge/CellReading.cs) · [复用](src/LilithBridge/CellKeptReading.cs) |
| 怎样构建、安装或排查 | [构建说明](BUILD.md) · [安装器](docs/INSTALLER-WIZARD.md) · [技术附录与测试入口](docs/TECHNICAL-NOTES.md) · [反馈指南](FEEDBACK.zh-CN.md) |

[首页](README.md) · [本机依赖](DEPENDENCIES.md) · [升级和回退](UPGRADE-COMPATIBILITY.zh-CN.md) · [许可与来源](LICENSE-STATUS.md)
