# LilithBridge v0.5.1-beta · `3cc476c9`

面向官方游戏 **1.2.1 · Windows x64**（Beta 预览发布 · 2026-12-14）。

上一版 `v0.5.0-beta` 把桌角小房间、断网微舞台、后台异步工坊、联网查证、图文附件和纸条都搬进了日常。真正天天开着游戏相处之后，最容易让人出戏的往往不是少了一个大系统，而是细碎的断档：昨天没聊完的话今天接不上，拖进去的一篇长文字在三千多字处被悄悄截断，或者正聊着天突然被拦下，提示「资料来源已变更」。

`v0.5.1-beta` 是在 `v0.5.0-beta` 的底座上补齐**日常连续性**的一版 Beta，同时集中修掉几处在日常里会突然打断相处的小故障。本版不另起新系统，重心放在两件事：一是让她能按需翻回旧原话、旧纸条与旧判断，也能按自己的节奏决定何时拆读你交来的文字、完整查看并改版小房间里的作品；二是清理掉配置刷新误阻断、长文本截断、主动触碰误触发和新数据根首轮被拒等问题。

这一次，默认体验也往前挪了一步：**10 个日用连续性开关、小房间私下试玩，以及看屏、B1 理解保存与后台反思、按需回看都已默认开启**，不需要再手改 `config.json`。看屏、理解保存与按需回看可以在游戏内「对话过程」页随时开关；旧配置在首次启动时会做一次迁移，并留下 `config.json.before-daily-defaults-v1.bak` 备份。

边界和此前一样摊在明面上：她由模型驱动，不会自动记住一切。翻不翻旧话、要不要改口、什么时候读你递过去的文章，仍由模型自己判断。

> [!IMPORTANT]
> **安装与升级说明（首次安装与老玩家覆盖升级通用）**
> - **先正常退出游戏**：覆盖升级会保留原有的 `LilithBridgeData/`（含 `%APPDATA%\LilithAI`）、`config.json`、记忆库、笔记、`B1` 数据库、DeepSeek Key、ChatGPT 登录态、游戏原生存档、`LilithRoom/` 作品与 `encounters/` 来稿。后台若有一轮反思尚未写完，不会挡住安装；安装器不改写这份记录，下一回打开游戏时能收尾的会自行收尾，收不了的那一轮放下即可。
> - **已装 `v0.4.1+` 语音包的老玩家**：**无需重新下载约 2.9 GB 的语音分卷**，只需下载并运行本版 **`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`**。本版语音脚本未改动，继续复用 `VoicePack-v1`。
> - **首次安装本地离线语音**：下载复用的 `v0.4.1` 通用分卷 **[`LilithBridge-VoicePack-v1.zip.001`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001)**、**[`LilithBridge-VoicePack-v1.zip.002`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002)**（校验清单见 **[`VOICEPACK-SHA256SUMS.txt`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)**），与本版 `Setup.exe` 放在**同一个文件夹里**直接运行即可。安装器会跨分卷流式直装，不用解压，也不用手动合并。
> - **默认能力、迁移与旧安装器**：看屏、B1 理解保存与后台反思、按需回看、10 个 `dialogue` 日用连续性与 `embodied.room_trial_enabled` 都已默认开启。旧配置首次启动会补齐缺失项，并把旧模板写死的 `vision.enabled=false`、`revisit_thought_tool_enabled=false` 打开；其余明确写下的关闭项保留。安装器不写这些开关。旧安装器（schema 17/18）点「检查项目更新」会下载本版并交接给 `.34` 新安装器；也可以直接下载本版 `Setup.exe`。
> - **断网微舞台宿主自动部署**：安装器会自动将新版 `.NET Framework 4.8` 宿主 `LilithStageHost.exe` 与 WebView2 运行库部署到 `LilithBridgeData\stage-runtime\`，不要求另装 `.NET 6 Desktop Runtime`。缺少 Edge WebView2 运行时的机器会自动降级为纯文件房间模式，不影响聊天。
> - **关于签名与回退**：`Setup.exe` 未签名，运行可能出现「未知发布者」提示。安装向导底部的「回退上次插件」仅回退 DLL，**不是数据快照回退**；本版新写入的来稿、草稿与隐私纸条等数据，旧版未必识别，如需退回旧版请同时配合升级前的 `LilithBridgeData` 备份。旧版未完成反思与回执、数据库日志、转移锁、`Purpose` / `RevisitContext` / `Source` 对象信封与空 `Window` 的显式重访 Work 现在都能被新安装器只读接受；非空的 `PendingIntents` / `ImportedTransfers` 仍会要求先复核，不会被静默丢弃。

---

## 一、这一版改了什么

### 1. 每天回来，能把昨天的话接上

此前跨重启或隔天再聊时，如果上一段对话还没来得及收进长期总结，或者她只凭二手概括记得某件事，聊起细节就容易飘。这一版补齐了按需回看与修订旧理解的通路，让昨天没说完的话今天有处可寻，同时避免每轮把旧账整锅倒进上下文。

* **旧原话与旧纸条按需回看**：`review_context` 新增旧纸条只读分支（`papers`），需要核对过去说过的原话或旧纸条时再翻，不强塞进日常闲聊。按需回看现在默认开启。
* **跨重启找回未总结交流**：她可以按需翻回上一段交流里尚未进入长期总结的内容（`previous_session_ondemand_enabled`）。
* **从概括回到原话，再决定改不改口**：她能在需要时顺着概括展开原话依据（`thought_source_expansion_enabled`，部分路径不依赖额外模型调用）；配合 `revisit_thought_tool_enabled`，可以回头核对旧判断，选择修订、维持或收起，结果在后续相关聊天中自然体现。若当前没有合格目标，系统会明确返回无合格目标回执，不再把整轮对话弄坏。
* **历史排列与心得减噪**：`history_arrangement_mode` 默认改为 `preserve_turns`，较完整地保留近期对话中不同角色的发言顺序；原有的 `hybrid` 兼容模式与 `ondemand_older` 较旧内容按需查阅模式仍然可用。旧心得依然可写、可查、可修订、可收起（`retrospective_lessons_enabled`），普通闲聊停用独立的「经验法则」栏，只在相关且回执匹配时出现，减少生硬复读。
* **留给自己的话、异议登记与只读并发**：支持跨启动留一句只给自己的话（`persisted_self_draft_enabled`）；支持主动开口前按权限查阅自己的小房间与草稿（`proactive_scoped_read_enabled`），不会伪造玩家输入；同一轮最多并行执行 2 个独立只读工具（`readonly_tool_batch_enabled`，第 3 个明确返回未执行）；也可查询程序在表达、历史、召回与心得上的白名单干预并登记异议（`intervention_inquiry_enabled`，只登记意见，不会自动改动人格或配置）。
* **底层可靠性细节**：修复保存进度失败时把已写出正文吞掉的问题；流内限流错误改为正确归类，不再漏出原始报错或归成未知；系统故障与 `local_fallback` 兜底气泡不再被误记成莉莉丝本人说过的话；同源笔记与同源心得不再重复占位或重复计权；`settles`（收起旧理解）在可读视图里有了明确标识；`ondemand_older` 不再声称发送了实际未发送的旧历史；人格文件缺失或为空时不再静默丢失默认人格。

### 2. 你交来的文字，可以先放好，等她决定什么时候读

如果你不想把长段文字一股脑塞进当轮对话，这一版加入了「来稿先后权」，并且**默认开启**。

* **先见标题与状态，正文暂不入请求**：普通文本文件附件连同附言交上来时，会先存成一份未拆稿件。她先看到标题、编号和状态，正文在真正拆读前不会进入模型请求。
* **拆不拆由她自己拿主意**：她可以先写草稿再决定拆读，也可以暂放或搁置；重启后能如实认出已存草稿，写入失败会如实返回，来源撤回或失效时相关草稿会被清理。
* **自然聊天即可，不用背命令**：日常只需要照常说话、拖入文本文件，**不需要输入任何格式命令**。图片附件不会被强行转成来稿。
* **想关就关**：如果你更习惯原来的直接阅读方式，把 `dialogue.sealed_encounter_enabled` 改回 `false`，文本文件就继续按老方式直接读取。

### 3. 小房间里的作品：看完整、再改版，也可以私下先试

在 `v0.5.0-beta` 已经落地的小房间与微舞台基础上，这一版补齐了她回看、改版和私下试按自己作品的链路。

* **改版不再只看到开头**：此前改版与修复提示词会把现有源码截到 6,000 或 9,000 字，导致 `<script>` 写在中后段的 14,000+ 字作品在改版时看不到逻辑和结尾。现在 `lilith_room(action="inspect")` 可读取当前磁盘上最多 24,000 字的完整源码（文件上限 256KB），改版会读入现有全文；修复提示保留开头与 4,000 字结尾，并明示中间有省略。
* **把「看首帧」和「看结局」说清楚**：`preview` 只截取真实渲染首帧 PNG，不包含后续互动。本版在预览回执与完工提示中明确写出了这条边界，提醒若要了解完整内容应调用 `inspect` 读取全文。
* **私下离屏试按（`trial`）**：在独立离屏实例里用真实 Chromium 鼠标输入（点击、双击、拖动、等待）试按自己的作品，与预览、公开展示彼此隔离，不开放任意脚本、不连外网、不碰桌面，试按状态不会带进公开 `present`。此功能现在**默认开启**；它需要本版安装器部署的新版 `StageHost`，旧版宿主会明确返回 `host_unsupported`，不会悄悄回退到公开展示。
* **队列不覆盖，玩家改动优先**：对话通道与后台通道的完工通知各自改为有界队列（每通道上限 8），连续做几件作品或产生冲突副本时不再只保留最后一条，同路径非冲突修订仍正常折叠。玩家在外部修改过的作品不会被覆盖，冲突副本会保留，写盘取消时不会假装完工。

### 4. 日常聊天、长文本与几处打断相处的故障修复

这一组改动不需要手动开新开关，升级后直接生效。

* **修复「资料来源已变更」的误阻断**：此前后台约每秒刷新一次配置，即使内容没变也会发布新对象；来源校验在检查窗口结束后做引用比对，只要撞上一次无意义刷新就会误判成来源变更并拒发回复。现在配置内容、人格、凭据、绑定与数据根未变化时会复用原对象，不再误触发；**来源校验本身并未取消**，真实的来源撤回与变更仍按原安全策略保护。
* **长文本上限提到 256KB，不再在 3,200 字处截断**：文本附件与来稿读取上限由 64KB 提升至 **256KB**，超出时明确拒绝并提示，不再静默截断。`.txt` / `.md` / `.markdown` 不再因为单行太长被误判为压缩数据；代码与配置类文件保留原有启发式检查，密钥与乱码检查改为全文扫描。
* **主动触碰 `after_intimate` 校准**：落在「打开输入框」点击或手势前后约 1.5 秒内的触碰、以及已被真实聊天覆盖的旧触碰，不再被反复触发；游戏原生对被触碰的反应行不再被算作「已经聊过」，仍留出她补一句的余地。提示里明确时间到了也不必强行开口，说不说由她决定。日常约束同步覆盖主动轮，后台注释任务不再误带日常对话提示。
* **新数据根首轮发送与召回回退**：修复新装或新数据根发送第一条普通消息时，因 B1 建库前后权限戳不一致被误拒的问题；补充资料或可选召回失败（如来源权限、B1 不可用或取消）时，尽量回退并交付已生成好的原回复，不再整轮丢弃（致命传输错误、超时与上游服务失败仍按原策略取消）。
* **回车与焦点小修**：Enter 拦截改为只在游戏窗口或明确获取的无激活浮窗拥有前台时生效，处理了鼠标虚拟键、外部点击、悬停、前台切换与钩子二次检查。真实 QQ、浏览器、透明或非激活窗、IME 与 `Shift+Enter` 组合尚未逐项实机验收。
* **关于危机兜底**：按作者决定，本版没有新增危机兜底，现有安全优先处理与兜底逻辑保持原样。

### 5. 看屏、理解保存与按需回看：默认开启，也可以关

前几版把这些能力当成需要手动开启的选项，结果不少功能明明做了，却安静地躺在配置里。这一版把它们放回日用位置：

* **看屏默认开启，但不偷看**：只有当前这一轮确实需要看当前屏幕时才会取一次图，截图随该轮请求发给当前模型提供方；不会定时自动截屏，`vision.save_frames` 默认关闭（截图不落在本机）。前台是密码管理器、银行等敏感窗口时仍会拒绝取图。游戏内「对话过程」页有独立开关，随时可关。
* **B1 理解保存默认开启**：`b1.enabled`、后台反思 `reflection_reconsideration_enabled`、主动只读查阅 `proactive_read_only_enabled` 与它所依赖的 `memory.derived_write_enabled` 默认打开。B1 负责把整理出的理解存进本地数据库，并在之后相关交谈里自然出现；不想用可在「对话过程」关掉，已有理解、笔记和记忆不会删。
* **按需回看默认开启**：`review_context.mode = on_demand`，由她决定是否需要回看旧对话、旧笔记、旧纸条或作品。仍保留 `request`（本轮授权）和 `off` 模式；游戏内开关打开时用 `on_demand`，关闭时写 `off`。
* **旧配置的迁移口径**：首次启动时补齐上述缺失键，并把旧版 `config.example.json` 写死的 `vision.enabled=false` 与 `revisit_thought_tool_enabled=false` 打开。其余明确写下的关闭项——包括 `b1.*=false`、`review_context.mode=off/request`、`derived_write=false`、`history_arrangement_mode=hybrid`、其他日用开关 `false`、`room_trial=false`——保持原样。迁移原因写在 `meta.daily_defaults_version = 1`，并留下 `config.json.before-daily-defaults-v1.bak`；之后在游戏内关掉看屏/B1/按需回看，不会因为重启被重新打开。
* **推荐使用设置仍保留**：它现在主要用来给旧配置补齐缺失的理解保存、按需回看和日用键，同时尊重已有选择；它不会替你打开看屏，也不会覆盖已有关闭项。

### 6. 安装器 `.34` 与升级兼容

本版使用的新 `.34` 安装器，除了替换插件载荷，也把升级时要守的边界一并处理了：

* 安装器版本为 `0.1.5.34-v0.5.1-beta.2`（`installer_schema: 19` / `min_installer_schema: 19`），与 `v0.5.1-beta / 3cc476c9` 对齐；对 v0.4.0–v0.5.0-beta、社区热修 `.32` 与上一份 `.33` 的已知持久化结构保留兼容识别，不因未完成的反思回执、未合并数据库日志或转移锁挡住升级。
* **旧安装器会交给新安装器**：v0.4.1–v0.5.0、`.32`、`.33` 的安装器 schema 为 18，它们自带的兼容白名单不认识新目标哈希。本版把最低 schema 提到 19；旧安装器点「检查项目更新」时会下载本版更新包并自动交接给 `.34` 安装器，避免用旧门槛误拦真实数据。v0.4.0 的旧更新检查只接受 prerelease，因此本版 Release 请保持 prerelease 标记；直接下载新版 `Setup.exe` 不受影响。
* **旧 Work 与回执**：新安装器接受 v0.4.0–v0.5.0 的 Work/回执形状，包括真实旧 Work 中的 `Source` 对象信封（`reflection_generated_public_v1` 等）、显式重访的空 `Window`、`Purpose`、`RevisitContext` 与 `DeferOrdinary`；未完成的一轮反思不再挡安装。非空 `PendingIntents` / `ImportedTransfers` 仍要求先复核，不会被静默丢弃。
* 自动部署新版 `stage-runtime`（5 个主要文件与清单，约 938 KB），不向 `BepInEx\plugins\` 放入 WebView2 DLL；保留语音随包文件构建期校验、TTS worker 哈希校验、非标程序集/加载器诊断与中文错误说明。
* **升级不会重置你的 `config.json`**：安装器不会改动日用开关或覆盖你已有的选择；只有你在向导里新选本地召回、语音、作品语料或修改模型/提供方时，才会合并写入对应字段。新默认的补齐与旧模板值修正在游戏首次启动时完成，迁移前会留 `.before-daily-defaults-v1.bak` 备份。
* **打包阶段多一道核对**：单文件安装包已通过内嵌载荷与安装清单身份校验（产品 DLL `3cc476c9…`、ZIP 校验通过），正式资产再按最终产物生成 `SHA256SUMS.txt`；安装向导的完整 GUI 流程、全新裸机安装、完整语音分卷安装与第三方 Mod 全流程，本轮仍未做验收。安装程序目前也尚未签名。

---

## 二、默认开启的日用能力与本版迁移

这次最重要的默认值变化是：**10 个 `dialogue` 开关、`embodied.room_trial_enabled`、看屏、B1 理解保存与后台反思、按需回看**在代码里默认开启。新装用户，以及配置里还没有这些键的老用户，装好进游戏就能用，不用再合并一段 JSON。

| 能力 / 开关 | 作用 | 本版默认 |
| --- | --- | --- |
| `dialogue.history_arrangement_mode` | 历史排列：`preserve_turns` 保留近期角色顺序；`hybrid` 与 `ondemand_older` 仍可选 | `preserve_turns` |
| `dialogue.previous_session_ondemand_enabled` | 按需找回上一段尚未总结的交流 | 开 |
| `dialogue.thought_source_expansion_enabled` | 从旧概括展开到原话依据 | 开 |
| `dialogue.revisit_thought_tool_enabled` | 重看、修订或维持旧理解，结果后续自然可见 | 开 |
| `dialogue.retrospective_lessons_enabled` | 心得可写、可查、可修订；普通闲聊停用独立经验法则栏 | 开 |
| `dialogue.persisted_self_draft_enabled` | 留一句只给自己的话，并跨启动保留 | 开 |
| `dialogue.sealed_encounter_enabled` | 普通文本文件附件先成为未拆来稿，由她决定何时读 | 开 |
| `dialogue.intervention_inquiry_enabled` | 查询程序白名单干预并登记异议（不自动改配置） | 开 |
| `dialogue.readonly_tool_batch_enabled` | 单轮最多并行执行 2 个独立只读工具 | 开 |
| `dialogue.proactive_scoped_read_enabled` | 主动轮按权限查阅自己的小房间与草稿 | 开 |
| `embodied.room_trial_enabled` | 私下离屏试按小房间作品（需新版 `StageHost`） | 开 |
| `vision.enabled` | 看屏：本轮需要时才取当前屏幕，随该轮请求发给模型提供方；不自动定时截屏 | 开（`save_frames` 默认关） |
| `b1.enabled` / `reflection_reconsideration_enabled` / `proactive_read_only_enabled` | B1 理解保存、后台反思与主动只读查阅 | 开 |
| `memory.derived_write_enabled` | B1 理解保存所依赖的派生写入 | 开 |
| `review_context.mode` | 按需回看旧对话、笔记、旧纸条与作品 | `on_demand` |

**几点需要说清楚：**

1. **不用改配置就能体验。** 默认值已经生效；随包的 `config.example.json` 也同步为这份日用参考值。
2. **旧配置只做一次迁移。** 首次启动时补齐缺失键，并把旧模板写死的 `vision.enabled=false` 与 `revisit_thought_tool_enabled=false` 改为开启；其余明确写下的 `false` / `off` / `request` / `hybrid` 继续有效，例如 `b1.*=false`、`review_context.mode=off`、`derived_write=false`、其他日用开关 `false`、`room_trial=false`。迁移前会在同目录留下 `config.json.before-daily-defaults-v1.bak`，迁移后写 `meta.daily_defaults_version = 1` 与 `.lilithbridge-daily-defaults-v1`；之后再手动关掉看屏/B1/按需回看，也不会被重启重新打开。
3. **游戏内「对话过程」页可开关看屏 / 理解保存（B1）/ 按需回看 / 临时表达。** 关掉 B1 只停用新的理解保存与读取，已有理解、笔记、记忆不会删；重新开启 B1 会同时开启后台反思与主动只读查阅。
4. **想关其他项**：先正常退出游戏，编辑 `LilithBridgeData\config.json`，把对应项改为 `false`（历史排列改为 `hybrid` 或 `ondemand_older`），再启动游戏即可。`room_trial_enabled` 需要本版安装器部署的新版宿主；旧宿主会明确返回不支持。
5. **影响范围**：这些能力会让模型多出按需查阅、来稿、草稿、旧理解、旧记录与当前屏幕相关的工具面，可能增加工具往返、上下文用量和接口费用。看屏只在本轮需要时取图，截图默认不落盘；前台是敏感窗口时拒绝取图。
6. **其余能力保持按需**：一起看、小工作台、临时表达与 `express_and_continue` 默认关闭，自动随机截图（`meta.auto_vision`）也仍关闭；本地语音与语义召回继续由安装器按你勾选的组件启用。完整说明见 [安装与使用指南](NORMAL-USE.zh-CN.md)。

---

## 三、发行文件说明

本版发行资产：

* **[`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.1-beta/LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe)**：单文件一键安装／升级程序（含插件与 `.NET Framework 4.8` 微舞台宿主；纯文字聊天或已装过 `v0.4.1+` 语音包的老玩家只下载这一个即可）。
* **[`LilithBridge-installer-0.5.1-beta-cn34-3cc476c9.zip`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.1-beta/LilithBridge-installer-0.5.1-beta-cn34-3cc476c9.zip)**：供旧版安装器在线检测与协议交接的更新包。
* **[`LilithBridge-source-0.5.1-beta-cn34-3cc476c9.zip`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.1-beta/LilithBridge-source-0.5.1-beta-cn34-3cc476c9.zip)**：清洁源码包（不含模型权重、私密配置及非 MIT 语料）。
* **[`AGENTS.md`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.1-beta/AGENTS.md)**：供玩家侧 AI 助手读取的排障、调优与二创参考手册。
* **[`SHA256SUMS.txt`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.1-beta/SHA256SUMS.txt)**：本版安装器、压缩包与 `AGENTS.md` 的校验和清单（由打包脚本按最终产物生成并附于页尾）。
* **可选本地离线语音分卷包（复用 `v0.4.1` 通用 `VoicePack-v1`）**：**[`LilithBridge-VoicePack-v1.zip.001`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001)** · **[`LilithBridge-VoicePack-v1.zip.002`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002)** · **[`VOICEPACK-SHA256SUMS.txt`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)**（共约 2.9 GB；首次装语音时与本版 `Setup.exe` 放在同一文件夹免解压直装，老玩家无需重下）。

> 许可边界说明：项目自有源码、Python worker、安装工具与文档采用根目录 MIT 许可；随包第一作整理语料以及第三方模型与组件保留各自原有权利，其中原作整理语料许可状态为 `not_established; non-MIT`，不归入 MIT 范围。

---

## 四、技术校验记录（开发者／进阶参考）

<details>
<summary>点击展开构建、回归测试与已知边界</summary>

### 1. 最终产物

- **产品 DLL：** `LilithBridge.dll`，版本 `0.5.1-beta`（AssemblyVersion/FileVersion `0.5.1.0`）
- **SHA-256：** `3cc476c9cde5f5b8c7cdf108177eed84dcde7d670706842e8c57b0bc61c1170a`
- **文件大小：** 5,518,848 B
- **PDB：** `LilithBridge.pdb`，999,560 B（`246f9491…`）；`LilithBridge.deps.json` 与候选一致（`4acc6df9…`）
- **StageHost：** `LilithStageHost.exe`，`.NET Framework 4.8 · x64`
- **StageHost SHA-256：** `4DEC00B0A0213C3950AD771B9490E63B7F85F6C6A94BDB8592D7FB04B07A8EF2`（152,576 B）；`stage-runtime/` 共 5 个主要文件加清单，约 938 KB
- 安装器与发行压缩包的 SHA-256 以随包 `SHA256SUMS.txt` 为准；安装器身份、内嵌载荷与整包清单在打包阶段校验。

### 2. 最终产物测试结果

**构建：** `LilithBridge.dll` 0 错误 / 10 个既有警告；`LilithStageHost.exe` 0 错误 / 1 个警告。

**主要回归套件：**

- 连续性套件：**242/242**（含 20 项 HostFix；0 在线模型调用）。
- 连续性套件（不注入日用配置、直接验证新默认值）：**174/174**。
- BugFix：**513/513**。
- Eval：**132/132**（synthetic seed 口径，`auth=0 http=0`）。
- FreezeCarry：**262/262**。
- WebView2 离屏试玩：**18/18**（含默认开启、显式关闭、旧宿主兼容、真实鼠标输入、隐私隔离、字节校验、闲置回收与只读源文件）。

**`Verify-All -IncludeSemanticAB`：全部通过。**

其中包括：

- `eval.dll`：**134/134**（`tests/eval_data_copy`，817 文件，`auth=0 / http=0`）。
- `FreezeCarryTests`：262 项。
- `DedupVerify`、`PerfBench`（exit 0）。
- Python fixture：3 项。
- 静态清洁检查。
- 语义几何单元测试：13 项。
- Golden A/B：68 records / 36 queries，`all_hard_gates_passed`。
- 真实 BGE 探针：15 queries，`self_angle_pass=true`，model revision `7999e1d3…`。

Eval 的 132 与 134 使用不同数据口径：132 项使用 synthetic seed；134 项使用真实快照数据副本，额外触发两条依赖数据条件的检查。两者使用相同产品代码，均未发生在线认证或 HTTP 请求。发行校验以 `Verify-All` 的 134 项结果为准。

**默认值、迁移与开关覆盖：**

- `R2.1`：空配置读取后，10 个 `dialogue` 默认值、`room_trial_enabled`、看屏、B1 三件套、`memory.derived_write_enabled` 与按需回看均开启，`save_frames` 默认关闭；显式 `false/off` 与 `hybrid` 仍按配置生效；`b1.*` 缺键回退、旧别名 `retrospective_development_enabled`、`meta.review_context_mode` 优先级均被覆盖；`ExpressionYieldToolEnabled` 保持关闭。
- `R2.1b`：旧配置首次 `Refresh` 迁移补齐新默认，强制打开旧模板 `vision`/旧 `revisit`，保留 provider/未知键，写入备份、marker 与 `meta.daily_defaults_version`；旧 `meta.review_context_mode` 保留，`review_context` 对象优先。
- `R2.1c`：显式 B1/review/memory/其他 daily/room/history 选择在迁移后保留；迁移后看屏与重看关闭不会被再次打开，即使 marker 文件被删而 meta 版本仍在。
- `R2.1d`：`SetDailyCapability` 三开关持久化、B1 重新开启时同时打开后台反思与主动只读、review `off/request → on_demand`、无关键保留、刷新后写 marker；并静态锁定「对话过程」页的按钮接线。
- `DW1a/DW1b`：`NormalUseSetup.Recommend` 补齐 B1 enabled/reflection/proactive、派生写入、按需回看、10 个日用开关与 `room_trial_enabled`，同时保留已有的显式关闭、`off`、`hybrid` 选择。
- `R3.1` 与 `R3TrialLab`：`EmbodiedRoomTrialEnabled` 默认开启，显式 `false` 仍隐藏 `trial` 并拒绝其参数；旧宿主 `CC4FA35A` 返回 `host_unsupported`，不回退到 `present`。

### 3. 来源配置竞态验证

同源代码线的独立探针：

- 修复前：1 Hz 配置刷新下，587 次调用出现 11 次误判。
- 修复后：647 次调用，0 次误判。
- 对调用期间 0–45ms 不同偏移位置的单次发布进行了覆盖。
- 未观察到引用重叠和竞态后状态不稳定。

最终 `3cc476c9` 上由 `HostFix.ConfigRefresh.NoOpStable` 与 `HostFix.ConfigRefresh.RealChangePublishes` 两项回归直接覆盖；该独立探针本身未在最终二进制上重新运行。

### 4. 真实窗口验收与离屏验收范围

在同一代码线的前一版热修上，使用真实 DeepSeek Flash 和隔离游戏环境完成了以下真实窗口验收：

- 新数据根第一条普通消息正常发送。
- 4,037 字、11,954 字节的长稿完整拆读，模型能够引用旧 3,200 字截断位置之后的结尾。
- 真实原生触碰后，`after_intimate` 正常生成并交付一条 29 字主动发言。
- 验收前后日用数据 68,107 个文件的清单哈希不变，`config.json` 哈希不变。

**最终 `3cc476c9` 本轮没有再次启动真实游戏窗口。** 最终版本的验证主要由全量离线测试、WebView2 离屏测试、配置竞态探针与安装器兼容探针构成。其他离线验证包括：数据层完整加载 45,269 字 / 135,269 字节内容；300,000 字输入按 256KB 上限明确拒绝；私下试玩的离屏隔离、真实鼠标输入、权限和版本守卫、闲置回收等 18 项检查。4–5 万字真实模型请求的质量与延迟，本轮尚未测试。

### 5. 安装器、兼容与未验收事项

- 安装器 `.34` 已在干净副本完成构建与身份校验；`install-manifest.json`、`release-profile.json` 与兼容绑定均指向 `3cc476c9`，`previous_plugin_hashes` 保留 v0.4.0–v0.5.0-beta、社区热修 `.32`，并补入上一份本地 `.33`（`6281e9c5…`）。旧安装器（schema 17/18）的「检查项目更新」会把本版交给 `.34` 安装器；离线已用旧 `.31`、`.33` 安装器对本版更新包验证 `StagePlugin` 拒绝 → handoff Prepare/Validate → 新安装器 Accept 的路径，旧 Work 真实备份（Source 对象）与显式重访空 Window 的解析也已用 net48 探针复核。正式 Setup 的内嵌载荷、安装清单与整包文件清单，按打包阶段校验结果为准。
- 持久化层：`B1` 数据库、反思 Work/回执、来稿目录、草稿目录、自我纸条与查阅记录均按“安装器只读检查、必要时保留原样”处理，不删除转移锁或数据库日志；未完成反思不挡安装，v0.4.0–v0.5.0 的旧 Work 形状可只读接受。非空 `PendingIntents` / `ImportedTransfers` 仍要求先复核。**未完成从每个历史版本到本版的完整实机升级矩阵**；兼容性为静态审阅 + 安装器身份/载荷校验 + 回归测试 + 离线兼容探针，不是全版本实跑。
- 真实环境尚未覆盖：安装器 GUI 完整流程、完整语音大分卷安装、第三方 Mod 全流程、全新裸机安装、全历史版本实机升级矩阵；真实 QQ、浏览器、非激活窗口、IME、`Shift+Enter` 的逐项输入验证；安装器数字签名；最终 DLL 的真实窗口与 Unity 内三个新按钮的逐项点击验收。
- 小房间与试玩边界：画面截图与源码原文不跨轮自动保留，需要时重新调用 `inspect` 或 `preview`；`[小房间近期查阅]` 提示约 3 个用户轮后自然失效，重启后清空；`trial` 每轮最多 4 次房间调用，`wait` 不超过 2 秒，试玩引用不跨轮，闲置约 90 秒后回收；没有跨重启制作台账，也没有自动评判作品是否有趣的评分机制。
- 安全与许可：未新增危机兜底逻辑，原有安全处理保持不变；项目自有源码、Python worker、安装工具及文档采用 MIT 许可（以 LICENSE 为准）；随包第一作整理语料的许可状态为 `not_established; non-MIT`，不属于 MIT 授权内容；源码包不包含模型权重、私密配置和非 MIT 语料。

</details>

---

## 五、相关文档

- [安装与正常使用指南](NORMAL-USE.zh-CN.md)
- [升级兼容与回退说明](UPGRADE-COMPATIBILITY.zh-CN.md)
- [问题反馈与日志脱敏指南](FEEDBACK.zh-CN.md)

---

这一版做的事情，大多发生在你没有特别留意的时候。

过去的内容能不能找回来，旧的理解能不能经得起重新核对，一件作品到底有没有真正看完，这些事情很难靠一个漂亮的功能按钮解决。我们只能一点一点把它们做得可靠些，再把它们放到默认就顺手的位置上。

当然，Beta 还远没有到可以放心宣布一切完善的程度。如果你升级后没看到文中提到的行为，可以先确认是否用本版安装器更新了 `stage-runtime`，以及旧配置是否已完成首次启动迁移（同目录应会有 `config.json.before-daily-defaults-v1.bak` 与 `.lilithbridge-daily-defaults-v1`）；也可以到「对话过程」查看看屏、理解保存和按需回看的开关状态。

如果遇到问题，欢迎提交反馈。尤其欢迎那些能够明确复现的日常使用问题。它们往往比一长串漂亮的测试数字更能说明接下来应该做什么。
