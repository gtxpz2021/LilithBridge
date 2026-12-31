# LilithBridge 架构入门

**一段话离开聊天窗口以后，还能怎样参与下一次相处？**

你们给旧书店画了一张招牌。她提议画一摞书，你说「周六再改」。隔了几天，你又提到店里的猫每到四点就在门口等。她再翻到招牌时，有机会把猫也画进去吗？

程序要帮忙找回当初的意思，得能区分一版稿子、一段说到半截的话、一条后来写下的猜想。它还得允许她换个想法，或是今天只陪你聊聊猫。下面用这个虚构的例子走一遍。

本文对应 [v0.5.4-beta · 后来，你又说了一句](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.4-beta)，适用于 Windows x64 上的 Steam Mono 版。想直接体验可以看[玩家指南](NORMAL-USE.zh-CN.md)。想改代码可以从[源码导航](#源码导航)开始。

[一次对话](#一次对话) · [旧话与新的理解](#旧话与新的理解) · [沿原话翻页](#从一句原话往后翻) · [记忆管理](#聊天和本地记忆管理) · [独处和下一次见面](#独处和下一次见面) · [从底稿到作品](#从底稿到作品) · [运行位置与费用](#运行位置与费用) · [源码导航](#源码导航)

## 一次对话

`BridgeController` 负责把游戏事件、对话请求和实际显示串起来。`MemoryStore` 负责保存经历，在权限和篇幅允许的范围内挑选材料。两者都按职责拆成多个 C# `partial` 文件。

```mermaid
flowchart TD
    A["文字、听写、点选或指向作品"] --> B["确定输入来源与类型"]
    B -->|"普通对话"| C["组装近期对话和获准的材料"]
    H[("本机经历、笔记与作品")] --> C
    C --> D["当前对话模型"]
    D --> E["气泡、表情与可选语音"]
    D --> J["安静结束或只做动作"]
    B -->|"保留格式的管理输入"| K["本地操作与状态栏回执"]
    K -->|"按权限更新记录"| H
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

比如她刚说完「画一摞书」，你便打断了她。此时可以同时存在一份较长的生成原文和一条较短的聊天记录。紧接着下一轮可以承接一段没说完的话。短期承接结束以后，符合条件的原稿仍可能通过专门的回看路径找到。两种记录用途不同。

这一段的实现分布在 [输入来源](src/LilithBridge/UtteranceAttribution.cs)、[交付](src/LilithBridge/BridgeController.Delivery.cs)、[生成原文归档](src/LilithBridge/MemoryStore.GeneratedReplies.cs) 和 [回看时如何表述显示范围](src/LilithBridge/GeneratedReplyMaterial.cs)。

### 没有气泡时

[安静结束](src/LilithBridge/QuietDecision.cs)要求本轮响应有效，且当前请求允许这个选择。她也可以从当前姿势的菜单里挑一个[直接动作](src/LilithBridge/ActionExecutor.Quiet.cs)。执行前再核对姿势、服装和可用动作，不强行换姿势，也不为动作单发一次模型请求。空响应、传输失败和已取消的请求另行处理。玩家再次发来相同的字，通常仍是两次来话。

[原生选项](src/LilithBridge/LilithChoiceDirector.cs)等实际按钮挂上后才确认对应关系。菜单改写过，就按当时的标签回传。关闭、超时、旧菜单被替换，都不能当成玩家同意了其中一句。

## 旧话与新的理解

对话窗口有长度限制。本地存储的跨度可以更长，但每次发送给模型的只是当轮选中的一部分。**存下来、找得到、送进请求、用在回答里，是四件不同的事。**

### 能想起哪一段

1. **近期对话**　[近期窗口](src/LilithBridge/DeepSeekClient.SourceBodies.cs)可以按锚点分步前移。游戏原生台词有[单独的供给规则](src/LilithBridge/MemoryStore.NativeDialogueSupply.cs)。[历史投影](src/LilithBridge/HistoryProjection.cs)把分段显示的内容整理成可读的轮次。相对稳定的角色设定与本轮变化的材料分开组织，具体缓存效果取决于模型服务。
2. **关联线索**　[词面检索](src/LilithBridge/MemoryStore.Experiences.cs)能找书店的名字和提到「周六」的那一回。可选的 [BGE 工作进程](optional/semantic-worker/semantic_worker.py)还可以按意思找相关经历。它分别处理对话经历 `X_exp` 与可牵起相关经历的抽象材料 `X_abs`，再做邻域校准和多样性筛选。详情见[技术附录](docs/TECHNICAL-NOTES.md)。
3. **挑选与核对**　[材料选择](src/LilithBridge/MemoryStore.MaterialSelection.cs)受相关性、当前讨论范围、资料许可与可用篇幅限制。回看时还要核对来源、版本和后来的更正。旧话被找到了，也可能没有进入这一轮。
4. **继续翻阅**　现有线索太短时，模型可以按需用 `review_context` 查原话、问答或稿页，也可以用 `revisit_thought` 追溯一条想法的来处。工具返回的范围由这次请求和当前权限共同决定。只得到一条线索时，不能当作已经读过整篇。

### 从一句原话往后翻

你问「还记得我为什么总去书店吗」，又补了一句「四点钟去的那家」。这两次输入怎样一起起作用？

```mermaid
flowchart LR
    A["刚才的问题和新补充"] --> B["本轮候选"]
    B --> C["核对来源、权限、版本、篇幅"]
    C --> D["实际送达的原话"]
    D --> E["当时的一问一答"]
    E --> F["往后翻到补充或改口"]
    D --> G["曾引用这句话的笔记"]
    G --> H["笔记中的另一处原话"]
    F -.-> I["由模型决定怎样回应"]
    H -.-> I
```

1. **先找到当时那一回。** [补充线索](src/LilithBridge/MemoryStore.FollowUpCues.cs)从连续、可核对的玩家发言中取词。她中间自己的猜测不能冒充你给的提示。两次普通陈述也可能触发[临时联想](src/LilithBridge/MemoryStore.ReadTogether.cs)，不会因此给两句话写入永久关系。
2. **尽量把前后说全。** [逻辑发言](src/LilithBridge/LogicalDialogue.cs)按来源归并一轮里分开显示的气泡。[连读](src/LilithBridge/MemoryStore.ReadThrough.cs)和[问答顺序](src/LilithBridge/MemoryStore.ReplySequence.cs)在剩余篇幅里补足原问、已显示的回答或后面的解释。有缺口时保留缺口。找到了生成稿，还要核对显示凭据。
3. **让她选下一页。** [本轮短号](src/LilithBridge/DialogueRequest.VisibleArchive.cs)只对应实际送出的可读部分。她可以向前后翻、挑原话中的一段找相关经历，或者沿[自己曾经引用的出处](src/LilithBridge/MemoryStore.CitationTrail.cs)查到另一段话。语义相近、同时进入请求、被她主动写进同一篇笔记，各自代表不同的关系。
4. **查到具体目标才能多走一步。** 在适用的普通对话中，常规查阅有两次机会。第二次已返回可继续打开的搜索结果或上场对话位置等明确目标时，才可能再定向读一次。每次仍检查编号、可读范围和剩余额度。独处任务另有约束。[工具处理](src/LilithBridge/DeepSeekClient.Tools.cs) · [回看限制](src/LilithBridge/ReviewContext.cs)

**事后能知道她当时看过什么吗？** [供给记录](src/LilithBridge/AnswerSupply.cs)和[回答依据](src/LilithBridge/AnswerEvidence.cs)区分自动带入的原话和后来查阅的材料。符合条件时可以补列最多两份有完整来源的记录。历史缺证据时不补造。材料送到只证明它曾进入请求，无法证明某个词因它而生。

### 聊天和本地记忆管理

「别再提醒我来看这件作品」仍是一句对话。她可以结合上文理解这次谢绝。程序不会据此收起同名记忆，也没有取消任何预约。说「帮我记一下」或「刚才说错了」同样会留下获准归档的对话。她可以在聊天里理解、回看和改口。系统不会在回复后再派一个模型把这句话转为保存、更正或停止使用的操作。

想确定地管理记录时，直接单独输入一行。下列名称和紧接的中英文冒号是保留格式。选项文字、附件手势、多行台词不执行这些本地命令。旧版「别提」「忘掉」「把……改成……」等说法现在走普通对话。已有记录沿用原先保存的关系。

| 目的 | 单行示例 | 范围 |
|---|---|---|
| 记录 | `记住：小屋的门是蓝色的。` | 正文按原文记录，也可用 `请记住：` |
| 标明哪次发言有误 | `更正原话：“门朝南。”→“门朝北。”` | 唯一完整旧句，保留当时原文。只写出台词或保存失败时，不会在读档时补造更正 |
| 修订一条记忆 | `更正记忆：“小屋的门是蓝色的。”→“小屋的门是绿色的。”` | 需要唯一匹配。文字、标点均有意义 |
| 收起或删除 | `收起记忆：门朝南。`、`删除记忆：门朝南。` | 完整匹配的同文记录一起处理。删除还会处理与其绑定的派生内容，请留意操作回执 |
| 批量收起 | `收起包含：门朝南` | 仅按字面片段。没有批量删除命令 |
| 限制某话题、只看一次或解除限制 | `限制提及：旧车站`、`本次回顾：旧车站`、`允许提及：旧车站` | 名称要相同。本次回顾发起正常对话，材料仍受其他权限约束。限制也会影响同名私稿的读取 |
| 管理保留的判断 | `收起判断：完整原文` | 也可使用撤回判断、删除判断，目标可用 `b1:版本号` |
| 写入个人资料 | `档案称呼：小禾`、`档案偏好：靛蓝`、`档案习惯：午后散步` | 需先启用个人资料记录，每项保留一个值 |

[本地操作](src/LilithBridge/MemoryStore.UserOperations.cs)在程序状态栏报告结果。保留玩家输入的原始凭据，按事件身份把管理输入排除在普通聊天和后续整理之外。普通聊天仍可能花费模型额度。角色说「记下了」无法证明记录已写入。旧档里已保存的[更正关系](src/LilithBridge/NaturalMemory.cs)继续生效。

按需翻查历史时，普通档案搜索按事件编号跳过正在提问的这条输入。之前说过的相同句子仍可找到。回归见 [命令识别](tests/Test-ExplicitMemory.ps1)、[状态回执](tests/Test-MemoryReceipt.ps1)、[旧档回读](tests/Test-RetainedMemory.ps1)和[检索翻页](tests/Test-ArchiveOwnership.ps1)。

### 可以改口，也可以保留两种读法

**经历**保存当时说了什么。**B1** 是项目里对一套带出处的理解记录的简称。后台可以在回顾交流后形成一条理解，也能修订它、给它补上适用条件，或把一条已不常用的想法收起来。理解的变化不会反过来改写当时的对话。反思笔记、经验和关系理解也有各自的来源与适用范围。

[近似原话对照](src/LilithBridge/MemoryStore.AlternateWording.cs)在已有名额内，给独立命中且文字有差别的另一句留一次机会。两次说法如何理解仍取决于当时的上下文。普通回顾里已经带回一段独立旧话、整包也放得下时，保留这段和最近的对答。中断后只按原来的引用恢复，重新查权并核对当时那一份材料，无法确定时放弃该答复。见 [Test-RecoverySpark](tests/Test-RecoverySpark.ps1)。

[同一次打开里的新想法](src/LilithBridge/MemoryStore.RecentReflection.cs)按编号等待下一次普通来话。只选已经写入且仍然可用的内容，入选过的会去重，未完成的反思不会拖住这次输入。成功交付后不再为这次机会重复添加。重开游戏后，仍可按常规档案规则查找。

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
| 想稍后接着做，或等下一次对话再看的一件事 | [多条独处打算](src/LilithBridge/PrivateLines.cs)各自保留来源和版本，和下一次交谈的提示分开 | [主动行为调度](src/LilithBridge/BridgeController.Participation.cs)结合在场、专注、冷却、来源与制作进度判断机会 |
| 想等到某个场合再翻的一页 | [私人纸条](src/LilithBridge/MemoryStore.FutureThreads.cs)可以分别保存、修订和收起 | [选页](src/LilithBridge/BridgeController.FutureThreads.cs)在普通话题匹配且可以查阅时，可能只提示「有一页可翻」。模型可选 `my_pages` 再取内容 |
| 某一版文字、程序或图 | 原稿以独立版本保存。需要时可以把它和一张纸条关联 | 下次先核对那一版是否仍可用。可以只看原稿，也可以以它为基础继续做 |

[待递出的纸条](src/LilithBridge/PendingNoteReview.cs)可以逐张暂缓、恢复或撤下。暂停续稿、变更预约、收起一条记忆各有自己的处理路径。多留一张纸条不会额外设一个后台闹钟。没有进展的原样延期会等待新的互动，只有改字而反复重约时会拉长间隔。开场失败也有重试限制。其他独立任务仍可能运行。

这里有一个实际取舍。即使她留了纸条，下次也可能只看到翻页的机会，然后选择不翻。这样做保留了沉默和改主意的余地，代价是无法保证一次暗示就能接上旧话。

## 从底稿到作品

**舞台、试算环境和交付给玩家的作品**分别由不同组件管理。

- **稿页**　从输入框右侧的「⋯ → 历史记录与稿页 → 稿页」可以找她交来的文字或互动作品。选择「聊选段」会把你指的内容带回输入框。是否打开过稿页与是否在聊天中讨论过它分别记录。
- **工作台**　「⋯ → 工作台 · 看结果」可以查看交付的文件，放大图片后点一处再选「聊这里」。[文件管理](src/LilithBridge/CellFiles.cs)把底稿和结果分开。另存一份草稿并不会自动弹窗。
- **舞台**　游戏里的 [LilithStageClient](src/LilithBridge/LilithStageClient.cs) 与独立的 [LilithStageHost](src/LilithStageHost/Program.cs) 通信。共同画桌保存各自图层，双人游戏按实际动作推进。收到一张 [游戏信笺](src/LilithBridge/MemoryStore.PlayAgain.cs) 后，可以回到当时的一手再试，不必把整局重开。
- **程序**　[试算环境](src/LilithStageHost/StageForm.Cell.cs)在独立页面的 Web Worker 中运行 JavaScript。程序取得本次交给它的输入，不能直接遍历房间或联网。运行有时限，成功、失败和输出会返回调用方。画面展示另受[舞台资源规则](src/LilithBridge/StageAirlockPolicy.cs)限制，联网查证走单独的能力。

### 怎样接上具体的那一版

- [稿件与谈话](src/LilithBridge/EditionConversation.cs)按版次关联。只有标题或保存回执时不能据此读取交谈。打开获准的正文后，才可能追到写这版时的对话，以及后来哪次指了这一页、有没有补话。[同题续作](src/LilithBridge/QuietEditionChanges.cs)要核对据以修改的版本。保存、打开、赞成和共同定稿是不同的事。
- [试晒](src/LilithBridge/CellSunTrial.cs)从未定影的纸上取副本。试片可以继续分支，原纸照常计时。工作台也能取出[两小节曲谱](src/LilithBridge/TwoBars.html)的程序模板重新改写。
- [合玩页](src/LilithBridge/JointSheet.js)通过[舞台宿主](src/LilithStageHost/StageForm.Cards.cs)把格子附在信笺上，保存的是点击那一刻。取回时核对作品和版次。[私下试过的尺寸](src/LilithBridge/LilithRoomSandbox.PresentationSize.cs)可以在同版、没有另定尺寸时沿用，试用进度不会跟着窗口大小一起转交。

### 她能复用自己想出来的办法吗

假设她上次写过一个小程序，对照两个版本的招牌文案，找出改动过的词。这次她想用同一个办法，对照两段刚翻到的旧话。

1. [试用与留存](src/LilithBridge/CellSession.cs)可以为成功跑过的程序保留用法，关联具体的程序版本，必要时也关联一份指定的原稿。
2. 再次使用时，[输入核对](src/LilithBridge/CellKeptReading.cs)会检查程序和原稿，并要求她在本轮重新选择符合用途的回看材料。不会顺手把上一次的玩家原话、参数和结果全带过来。
3. 当次运行得到新的结果。她可以读它、改程序、另存作品，也可能就此放下。只有实际运行的回执能说明这次用了那个办法。

[程序目录](src/LilithBridge/CellCatalogue.cs)仍先按整串查名称和用法。一次给了几个空格分开的词，还能在同一页看到最多三条部分命中的自留程序。目录不含旧参数或源码。主动翻开完整旧答后再查目录，可以核对当时一同交出的文件。无法仅凭交付记录判定后来谁读过、认可或参与创作。

她主动翻开自己夹了用法的那一页，也可能已经找到了新材料的目录。若这份方法恰好要本轮输入和一篇已定位的笔记，仍可[展开所选的原件](src/LilithBridge/CellReading.cs)。展开只对本轮已送达目录中的原版有效，不能另搜一次。改版、收起或撤权均须重查。这个入口仍须遵守本轮的查询范围。仅在已经送达的目录里选择原件时，简式调用可沿用当初查目录的问题，仍须给出此次可用的原件短号。新查询不会借用上一次的问题。

[稿件往来](src/LilithBridge/R4ContinuityExtensions.cs)把拟名、建议、保存、递交与打开分别记录。仅凭这些动作无法认定共同定稿。最近打开的提示、来稿和目录遵守本轮提及范围。核对题名不拆正文，旧附件编号也不能代替当前许可。

这是一个具体的延续途径。另有实验开关 `session_read_methods.enabled`，默认关闭。它与上面的程序复用路径分开。

## 运行位置与费用

| 工作 | 在哪里发生 | 何时可能产生额外请求 |
| --- | --- | --- |
| 对话、回看、反思与制作 | 由当前提供方和各类任务设置决定 | 使用云端时，实际发送的内容可能包含获准的历史、记忆、作品片段或按需取得的截图。私下试写、后台整理和制作都可能调用模型 |
| 本机对话试用 | [Qwen3.5 9B](src/LilithBridge/LocalInference.cs) 需另有运行文件和权重，发行包未提供 | 缺包时点选会保留当前服务。切换成功后对话与启用的后台任务共用本机模型，关闭联网查证。失败不会自动切回云端 |
| 语义检索 | 可选本机 Python 进程与 BGE | 本机检索本身不调用聊天服务。选入上下文的片段仍可能随云端请求发送 |
| 听写与播报 | 可选 SenseVoice 与 Qwen3-TTS 语音包 | 音频在本机处理。确认发送的听写文本遵循普通对话的发送规则 |

主对话和后台请求分别受设置约束。普通聊天不再触发事后记忆提取。工具往返可能使一轮对话包含多次请求。日整理没有返回有效结果时保留原来的重试间隔，不再根据关键词编写梦境。关闭某条路径不代表其他任务也停止。换回云端后，仍获准使用的本机历史也可能再次进入请求。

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
