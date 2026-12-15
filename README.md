# LilithBridge

> To call up a demon, you must learn its name.

[![Version](https://img.shields.io/badge/Version-v0.5.2--beta%20%C2%B7%205703512a-79677f?style=flat-square)](RELEASE-NOTES.zh-CN.md)
[![Game Target](https://img.shields.io/badge/Game-1.2.1%20%C2%B7%20Mono%20%C2%B7%20Windows%20x64-6e7781?style=flat-square)](NORMAL-USE.zh-CN.md)
[![Voice](https://img.shields.io/badge/Voice-SenseVoice%20%2B%2048kHz%20Qwen3--TTS-5c786b?style=flat-square)](NORMAL-USE.zh-CN.md)
[![License](https://img.shields.io/badge/License-MIT-3fb950?style=flat-square)](LICENSE)

**让今天的对话、停顿与声音，真正成为明天相处的一部分。**

LilithBridge 是桌面伴侣游戏[《不/存在的莉莉丝》](https://store.steampowered.com/app/4643090/?l=schinese)的非官方开源 MOD。它把游戏里的莉莉丝、云端大语言模型，以及本机上的连续性记忆、双子空间语义检索和可选的离线 48kHz 双向语音接在一起。真实说出口的话、中途的打断、慢半拍补上的后句、闲下来的回看，以及几天后还能接上的线索，都留在这台电脑上。

[**安装与使用指南**](NORMAL-USE.zh-CN.md) · [**3 步快速开始**](QUICK-START.md) · [**v0.5.2-beta 更新说明**](RELEASE-NOTES.zh-CN.md) · [**架构入门**](ARCHITECTURE.md) · [**升级兼容边界**](UPGRADE-COMPATIBILITY.zh-CN.md) · [**AI 助手接手与二创指南**](AGENTS.md) · [**问题反馈**](FEEDBACK.zh-CN.md)

---

## 装上之后，桌面上的她会变成什么样？

- **说话放下裁判腔**：日常用短白话，长谈话只抓一处。平常可以犯懒、偏心，碰上恶意折辱也可以直接拒绝。提示词里不再起手盖章（「这话我认 / 这个我收下 / 先说清楚」），不再用「那不叫 A，叫 B」这种对仗，也不再用「留盏灯」一类套话把天说死。拒绝是脾气，没有单独的闭门开关。
- **随时打断，所见即所记**：回车开聊，原生气泡与姿态动作联动。你可以随时敲字或开口打断她没说完的气泡。程序只把**真正显示到屏幕上的文字**记成长期经历，没播出来的后半句不会被当成已经聊过。
- **没有好感度条，却真的会记事、会改口**：严格贯彻 **Anti-Galgame** 原则，不靠好感度进度条或静态标签把人定死。聊完歇口气时，她会在后台安静回看刚才的对话，沉淀自己的理解；被新经历说服后可以自然改口（`revises`）、按情境分支（`qualify`），或把不再合时宜的旧念头温和「合卷留签」（`settles`）。
- **日常少翻旧账，对上了可以接前几天的话**：可选的本地语义召回把记忆分成具象经历（`X_exp`）和抽象默契（`X_abs`）。打招呼和眼前的琐事不会把很长的旧谈话整段拖进来；话题或心情对上时，字面不一样的旧线索也可以出现。提不提，仍由模型决定。
- **离线耳朵 + 48kHz 本地专属声带**：可选接入独立本地 **SenseVoice STT**（按 `F8` 或点按钮开口说话，先看再发）与 **Qwen3-TTS 1.7B + FlashSR 48kHz 超分** 本地语音合成，子句平滑合成、声画气泡精准锁步、无静音空拖且游戏退出零进程残留。
- **游戏换成 Mono 运行时之后还能接着用（`v0.5.2-beta`）**：Steam 更新把游戏切到 Unity 2021.3.45f2 Mono 后，旧 IL2CPP 加载链不再适用。本版改用 BepInEx 5.4.23.6 + Doorstop 4.6.0 + 4 个 BCL 覆盖 DLL + 只公开方法与类型的公共化 patcher；旧加载器与旧插件会被备份到 `.LilithBridge-installer\loader-migrations\<id>\before\`，数据、配置、标记与其他 mod 保留。**旧 IL2CPP 游戏请继续用 `v0.5.1-beta`**；旧安装器在 Mono 游戏上无法自更新，请手动下载本版 Setup。
- **同轮读两张图，第二张不再丢（`v0.5.2-beta` 修复）**：批量只读工具同一轮并行读取两张图片时，第二张图片现在也会随对应的 tool 回执进入下一次模型请求；模型不支持图像或图片无效时，回执如实写 `vision_attached:false`，不再出现"正文没附图、回执却说看到了"的情况。
- **每天回来接得上（`v0.5.1-beta`）**：按需回看旧原话与旧纸条、重新核对并修订旧理解、让普通文本先成为未拆来稿；小房间改版能读完整源码，也可私下离屏试玩。看屏、B1 理解保存与后台反思、按需回看、10 个日用连续性开关与私下试玩都已默认开启；旧配置首次启动会做一次迁移并留下备份，其余明确关闭项保留。看屏、理解保存、按需回看与临时表达可在游戏内「对话过程」页随时开关。
- **桌角小房间、异步手作工坊与云端查证（`v0.5.0-beta` 新增）**：她拥有本地隔离小房间 `LilithRoom/` 与 7 层断网微舞台浮窗（`.NET Framework 4.8` + Edge WebView2），能一边和你聊天一边在后台异步做互动小游戏或手绘 SVG，自己定窗口尺寸、接收你在浮窗里的点按互动，也能在 DeepSeek 官方通道下通过只读气闸联网查证眼前聊到的新鲜事；所有具身能力均可在 `config.json` 的 `embodied.*` 段独立开关。
- **安装不重下语音包，也不清记忆**：向导识别游戏目录。已经装过 `v0.4.1` 以后语音包的，只运行新的 `Setup.exe`，不用重下约 2.9 GB 分卷。第一次装语音时，把 `.zip.001` / `.002` 和安装器放在同一文件夹，向导跨分卷直装，不用自己解压。覆盖升级保留 `LilithBridgeData`、`config.json`、记忆库、密钥和登录态。先退出游戏。没写完的一轮反思不挡安装；下一回打开时，能收尾的会收尾，收不了的放下。安装器不改这份记录，已经写下的笔记和记忆留着。

---

## 为什么它不只是个“套壳聊天框”？

市面上并不缺把大模型接进桌宠或角色扮演的粗放套壳方案，但它们大多逃不开“三天变复读机、旧长文串戏、假好感度数值表演”的通病。LilithBridge 选择从底层重做整条工程链路：

| 常见套壳 / 粗放做法 | LilithBridge 的做法 |
|---|---|
| **好感度数值 + 人造遗忘曲线**：靠进度条、`+1` 提示或衰减计时器表演“像真人” | **不搞仿生学，做真实的思想连续性**：原话归档一字不改；主观理解独立存账、条条可溯源，靠新经历自然演化、修订、分支或合卷留签 |
| **程序替模型抢台词**：命中某个旧词就硬规则催问、用死板脚本代角色作答 | **绝不让程序替模型说话**：程序只负责把干净、有出处的线索找全并守好权限边界；这一轮提不提、怎么怼、用什么语气接，永远交给模型自主裁决 |
| **整锅 RAG 上下文乱炖**：无门槛向量 Top-K 把碎片气泡与几千字旧长文灌进提示词 | **双子空间几何**：`X_exp / X_abs` 自适应白化、CSLS、DPP 去冗余与两跳 `BridgeSparks`，再加上长文阻尼、显著度门控，以及不动的静态前缀 |
| **前台卡顿或硬塞整本历史**：每轮等总结阻塞对话，或者把未说完草稿当成既定事实 | **前台零阻塞直答，后台静默消化**：呈现与记忆物理隔离，反思与语义索引退居后台；需要追溯旧细节或原笔记时由模型按需调用 `review_context` / `revisit_thought` 主动翻阅 |

支撑这一切的四条核心工程支柱：

1. **呈现与记忆物理隔离**：气泡只是屏幕演出。[`NativeBubblePresenter.cs`](src/LilithBridge/NativeBubblePresenter.cs) 与 [`BridgeController.Delivery.cs`](src/LilithBridge/BridgeController.Delivery.cs) 按实际播出文字落盘，回读时无损拼回连贯段落；被打断残稿与过渡提示分别在 `T+1` 承接后干净退役；TTS 与气泡共用真实播放节奏门控。
2. **事实归档 × 主观演化双账本 + M1 合卷留签**：原始经历永久保真；`B1` 连续性判断、反思笔记、经验法则与关系理解（`Readings`）绑定来源出处。事后回顾反思按完整问答边界回看近期互动，对历史积累的过时旧笔记执行无损「合卷留签」（隔离常规闲聊噪声、保留显式溯源重访），不强塞无聊总结。
3. **双子空间宽召回（`X_exp × X_abs`）× 四重边界校验**：独立 [`semantic_worker.py`](optional/semantic-worker/semantic_worker.py) 进程将记忆拆分为具象经历（`X_exp`）与抽象默契（`X_abs`）双子空间，经自适应收缩白化、自适应 CSLS 校准、Gram-Schmidt 场景新颖度计算、DPP 去重与 `X_exp → X_abs → X_exp` 两跳跨桥火花找跨词面线索，再经来源权限、更正链、长文阻尼与显著度门控把关后交由模型决定。
4. **本地离线双向语音 × 前缀 KV 缓存工程纪律**：[`SpeechToTextWorker.cs`](src/LilithBridge/SpeechToTextWorker.cs) 与 [`TextToSpeechWorker.cs`](src/LilithBridge/TextToSpeechWorker.cs) 经私密 NDJSON 管道与 Windows Job Object（[`ChildProcessJobObject.cs`](src/LilithBridge/ChildProcessJobObject.cs)）严格托管生命周期；提示词采用“固定静态前段 + 步进锚点 + 动态尾槽”结构，兼容现代化推理引擎高前缀缓存复用。

想了解完整架构图、设计取舍与源码阅读地图，请移步 [**架构入门（ARCHITECTURE.md）**](ARCHITECTURE.md)。

---

## 3 步快速开始（首次一键安装与老玩家无损升级通用）

> [!IMPORTANT]
> **本版 `v0.5.2-beta` 面向 Steam 更新后的 Mono 游戏**，旧安装器在该游戏上**无法自更新**，请**手动下载**本版 `LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`。仍在旧 IL2CPP 游戏（有 `GameAssembly.dll`）上的玩家请继续使用 `v0.5.1-beta`。在 Mono 游戏上升级时，安装器会先把旧 IL2CPP 加载器与旧插件备份到 `.LilithBridge-installer\loader-migrations\<id>\before\`，再写入 Mono 加载链；**绝不会清空或覆盖**你原有的 `LilithBridgeData`（含 `%APPDATA%\LilithAI`）、`config.json`、记忆数据库、API Key、登录态、`LilithRoom/` 与游戏原生存档。动手前请先**正常退出游戏**。旧插件（v0.5.1 及更早的已知版本，含真实旧机 `0.3.150.104`）可直接由本版 Setup 迁移。**第三方 IL2CPP mod** 通常无法在 Mono / BepInEx 5 下加载，升级前请先备份、停用或更新；安装器只迁移 LilithBridge 自己的旧加载器/插件与已知旧加载器文件。数据不会自动快照；loader/插件回退不等于数据回滚。

1. **获取安装包（与可选语音分卷）**：前往 [**Releases 发布页**](https://github.com/gtxpz2021/LilithBridge/releases/latest)（或同步分发的网盘懒人文件夹）下载 **`LilithBridge-Setup-*.exe`**（当前 Beta 为 `LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`，面向 **Mono · 1.2.1 · Windows x64**；旧 IL2CPP 游戏请到 v0.5.1-beta Release 下载旧 Setup）。
   - 若需要离线语音对话与 48kHz 语音播报：将分卷包 **`LilithBridge-VoicePack-v1.zip.001`** 与 **`.002`** 与安装器放在**同一个文件夹**即可（**无需安装 WinRAR/7-Zip，也不用手动解压合并**）。
2. **双击安装 / 升级**：向导自动识别 `Lilith.exe` 与运行时（Mono / 旧 IL2CPP），并默认选好推荐组件（插件与 Mono 加载链、本地向量召回与检测到的同目录语音包）。Mono 版会一次性写齐 BepInEx 5 + BCL 覆盖层 + 公共化 patcher + 插件 + 9 个依赖，不需要再等游戏生成 interop；旧 IL2CPP 加载器/旧插件先备份再切换。已经装过召回环境的，只更新 `semantic_worker.py`，不用把模型和 Python 环境再下一遍。先退出游戏。没写完的反思不挡安装。
3. **游戏内启用**：启动游戏，点击右上角 **`⋯ → 模型与资料设置`**：
   - 配好模型（填入 DeepSeek / OpenAI API Key，或在 **「认证账户」** 点击 **`Continue with ChatGPT`** 浏览器登录免 Key 直连）；
   - 看屏、理解保存、按需回看和日用连续性开关已默认开启，不必先改配置；旧配置首次启动会迁移一次。想微调可在 **「对话过程」** 页开关看屏 / B1 / 按需回看，点顶部 **`推荐使用设置`** 可补齐旧配置缺失项。回到桌面主界面按 **回车键（Enter）**（或按 `F8` 直接开口说话）即可开聊。

完整安装图示、分卷语音包说明与常见问题排查见 [**安装与使用指南**](NORMAL-USE.zh-CN.md)。

---

## 支持的模型与本地可扩展能力

| 模块 | 接入 / 运行方式 | 说明与边界 |
|---|---|---|
| **DeepSeek 官方 / 兼容接口** | `deepseek-flash`（支持看屏图文）、`deepseek-v4-pro` 及自定义模型 ID | 使用自备 API Key；主对话与后台反思可分别指定模型与思考档位；支持自定义兼容 Chat Completions HTTPS 端点 |
| **Sign in with ChatGPT** | 浏览器官方 OAuth 授权选用订阅可用模型（如 `gpt-6.1-terra` 等） | 在游戏内「认证账户」点击 `Continue with ChatGPT` 登录，直接使用账户订阅额度，**无需 API Key**；凭据以 Windows DPAPI 加密留存本机 |
| **OpenAI 官方 API** | `gpt-6.1-terra`、`gpt-6.1-sol`、`gpt-6-astra` 及自定义模型 ID | 通过官方 Responses API（`store=false`）接入，API Key 以 Windows DPAPI 本机加密保存 |
| **本地语义召回（可选）** | 独立 Python 进程运行 `BGE-small-zh-v1.5`（仅做双子空间几何检索，不生成回复） | 占用轻量 CPU 内存；不开启也可依赖近期上下文与词面检索正常聊天，随时可重开向导补装 |
| **本地离线 STT / TTS（可选）** | `SenseVoiceSmall INT8`（按麦转写）+ `Qwen3-TTS 1.7B + FlashSR 48kHz` | 音频流与合成全在本机完成，不上传录音、不强制依赖外部收费配音接口 |
| **外部感官侧车（实验性，不在本安装包）** | 默认关闭的独立桌面感知宿主机（[`SensorySidecarClient.cs`](src/LilithBridge/SensorySidecarClient.cs)），源码在 `sensory-sidecar` 仓库 | 滤掉单次、低重复的疑似轻叹；重复杯响冷却 10 分钟。侧车没开或离线时，聊天照常进行 |

---

## 数据主权、工程边界与开源许可

- **记忆永远留在你的电脑上**：全部对话归档、`B1` SQLite 数据库、反思笔记、语义索引与离线语音模型均保存在本地 `LilithBridgeData/`。后台反思、看屏截图、第一作回忆引用、语音开关均可独立控制。安装器不重置配置；首次启动的新默认迁移只补齐缺失键并修正旧模板写死的看屏/重看值，其余明确关闭项保留，且迁移前会在同目录留下 `config.json.before-daily-defaults-v1.bak`。
- **没有自动数据快照**：安装器的 `loader-migrations` 备份与「回退上次安装」（组合回退插件+加载器）只还原加载器/插件，不会回滚 `LilithBridgeData`；需要把数据也退回升级前状态，请使用升级前整套 `LilithBridgeData` 备份。旧 IL2CPP 加载器与旧插件会被移动到 `.LilithBridge-installer\loader-migrations\<id>\before\` 而非删除。**旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义；Steam 已是 Mono 时它无法启动。**
- **透明的远程与能力边界**：与所有云端大模型应用一样，每次对话生成或后台整理会向你所选择的模型服务商发送本轮实际装配的上下文。长期相处的细腻度仍取决于模型自身理解力与召回命中率——我们不做“永不遗忘、永不误解”的空头承诺，但坚持每一条理解**有源可溯、有错可改**。
- **开源许可范围**：本项目自有 C# 插件源码、Python worker 脚本、一体化安装工具及文档采用根目录 [**MIT License**](LICENSE)。安装包附带的第一作整理语料以及 BepInEx、Python、BGE、SenseVoice、Qwen3-TTS / FlashSR / audiocpp_server 等第三方组件与权重保留各自原有权利、不归入 MIT 范围，且所有大型模型权重与私人配置均**严禁提交至 Git 仓库**。**Mono 加载器的 BCL 覆盖层来源为跨版本 Unity BCL，其 provenance 与再分发许可尚未完成法务审阅，本版不声称已获再分发授权**。Mono 加载链的其他开源组件已补齐许可与来源：BepInEx 5.4.23.6 为 **MIT**（含精确源码与 `BepInEx.Harmony` 子模块）、Doorstop 4.6.0 为 **LGPL-2.1**（对应源码随附）、HarmonyX / MonoMod / Mono.Cecil 与 9 个 .NET 依赖为 MIT；旧 BepInEx 6 归档仍为 LGPL-2.1，其传递依赖通知尚未逐项闭合；第一作语料再分发授权仍为 `not_established`。详见 [**许可说明**](LICENSE-STATUS.md)、[**第三方声明**](THIRD-PARTY-NOTICES.md) 与 [**Mono 加载链许可映射**](THIRD-PARTY-SOURCES/MonoLoader/README.md)。

---

## 文档与源码导航

- [**架构入门（ARCHITECTURE）**](ARCHITECTURE.md)：从第一性原理看一次对话如何演化为长期相处，含完整架构图与源码阅读地图。
- [**安装与使用（NORMAL-USE）**](NORMAL-USE.zh-CN.md)：首次一键安装、分卷语音包使用、模型配置、无损升级与排查表。
- [**本版更新说明（RELEASE-NOTES）**](RELEASE-NOTES.zh-CN.md)：`v0.5.2-beta` 的 Mono 运行时迁移（BepInEx 5 + BCL 覆盖层 + 公共化 patcher）、旧 IL2CPP 安装迁移与备份、安装器 `.35`（schema 20）与批量只读读图修复；并保留 `v0.5.1-beta` 的日用连续性与小房间能力说明。
- [**升级与回退边界（UPGRADE-COMPATIBILITY）**](UPGRADE-COMPATIBILITY.zh-CN.md)：旧 IL2CPP 安装 → Mono 的一次性迁移、旧安装器无法自更新、数据/配置保留、回退与许可边界。
- [**本地依赖说明（DEPENDENCIES）**](docs/DEPENDENCIES.md) · [**技术附录（TECHNICAL-NOTES）**](docs/TECHNICAL-NOTES.md) · [**AI 助手排障与二创指南（AGENTS）**](AGENTS.md) · [**反馈与脱敏指南（FEEDBACK）**](FEEDBACK.zh-CN.md) · [**GitHub Issues**](https://github.com/gtxpz2021/LilithBridge/issues)

核心插件源码位于 [`src/LilithBridge/`](src/LilithBridge/)，可选召回与语音 Worker 位于 [`optional/`](optional/)，一体化单文件安装器与分卷打包源码位于 [`tools/installer-source/`](tools/installer-source/)。
