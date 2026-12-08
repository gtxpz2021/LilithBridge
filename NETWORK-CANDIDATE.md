# LilithBridge v0.5.0-beta · `ed5e9ec7`

面向官方游戏 **1.2.1 · Windows x64**（Beta 预览发布）。  
相对上一个正式版 **`v0.4.6`（`dc655013`）**，**`v0.5.0-beta` 是一次跨越 Meta³ 认知保真（Wave F1–F3）与快慢双回路具身系统（Wave 1–3 / R1–R4）的大版本演进**：聊天原生传图/拖放文件、持久化纸条与原版小组件联动、去模板语感校准、独立桌角小房间（`LilithRoom/`）与零依赖 `.NET Framework 4.8` 断网微舞台浮窗、后台异步手作工坊、云端只读联网查证、原版选项框轻剧场，以及零空转顺风车式的安静小生活全部一次性落地。

> [!IMPORTANT]
> **怎么安装、怎么升级（首次安装与老玩家无损覆盖通用）**
> - **已装 `v0.4.1+` 语音包的老玩家极速升级**：**无需重新下载 2.9 GB 的 `VoicePack` 分卷！** 只需下载约 56 MB 的 **`LilithBridge-Setup-0.5.0-beta-cn31-ed5e9ec7.exe`** 双击运行。向导保留既有模型环境，更新 `LilithBridge.dll` 并自动部署零依赖 `.NET Framework 4.8` 版微舞台宿主机 `LilithBridgeData\stage-runtime\`。本版语音脚本与 `v0.4.5` / `v0.4.6` 相同。
> - **首次安装本地语音（直接复用 `v1` 通用语音包，免重复传包）**：点击下载通用分卷 [**`LilithBridge-VoicePack-v1.zip.001`**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001)（1.81 GiB）与 [**`LilithBridge-VoicePack-v1.zip.002`**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002)（1.09 GiB），跟本页下载的 `LilithBridge-Setup-0.5.0-beta-cn31-ed5e9ec7.exe` 放在**同一个文件夹里**直接运行即可——向导会在内存里跨分卷流式直装。语音脚本与 `v0.4.5/v0.4.6` 相同，**不用装压缩软件、不用手动解压合并**。
> - **绝对保留存档**：覆盖升级保留原有的 `LilithBridgeData`（含 `%APPDATA%\LilithAI`）、`config.json`、记忆库、笔记、`B1` SQLite、DeepSeek Key、ChatGPT 登录态与游戏原生存档。动手前请先**正常退出游戏**。没写完的一轮反思不会挡住安装；下一回打开游戏时，能正常收尾的会自己收尾，收不了的放下。

---

## 一、从 `v0.4.6` 到 `v0.5.0-beta` 的完整改动全貌

### 1. 桌角小房间（`LilithRoom/`）、自定尺寸断网微舞台与顺手打开入口
- **只属于莉莉丝的本地文件夹**：`LilithBridgeData\LilithRoom\`（含 `creations/`、`notes/`、`clippings/`、`drafts/`）。你可以往里放便签或丢图片（`.png/.jpg/.webp/.gif`），她留意到变动后会自己查看甚至直接看清图片内容。
- **三种顺手打开小房间的方式**：
  1. **一句话自然语言**：直接跟莉莉丝说“打开你的小房间/文件夹”，她会调用 `lilith_room(action="open_folder")` 直接帮你弹开文件夹；
  2. **浮窗小按钮**：点击桌角微舞台标题栏右上角「**房间**」按钮；
  3. **零消耗快捷指令**：在游戏内输入框直接敲 `/room`（或 `/房间`）回车秒开，不消耗任何 token。
- **零依赖 `.NET Framework 4.8` 进程外微舞台（`LilithStageHost.exe`）**：直接复用 Windows 自带 Edge WebView2（无需额外安装 `.NET 6 Desktop Runtime`），7 层断网气闸，Windows Job Object 强托管随游戏退出零残留，无窗闲置 300 秒自动退出。
- **自主定尺寸 + 独立离屏自检 + 自由把玩**：莉莉丝可自由决定 `240×180` 至 `960×760` 画布尺寸并自动避让屏幕工作区；后台离屏自检独占隐形 `PreviewForm`，绝不干扰或抢占你屏幕上正在玩的浮窗；玩家可拖标题栏移动、拖边框缩放、切换置顶（`●`/`○`）或双击还原默认尺寸；页面内点击通过 `window.lilithStage.emit` / `resize` 实时回传给莉莉丝。

### 2. 快慢双回路后台异步工坊（`LilithCraftWorker`）与静态工具腰带
- 主对话门面收敛为干净的会话级静态工具腰带（`lilith_room` 五合一：`inspect / note / present / craft / open_folder`，清退长期零调用僵尸工具）。
- 当她起意做互动小游戏、桌角小夜灯或手绘 SVG 时，主对话 2–3 秒照常开口不卡输入框；后台工匠台（单次上限提升至 8192 tokens）异步完成起草、离屏真实像素截帧、JS 报错捕获与 0–2 轮视觉自愈，做好后再避开高专注与浮窗活跃期自然递到你面前。

### 3. 云端只读联网查证（`web_forage`）与多服务商兼容
- DeepSeek 官方接口默认采用 `deepseek-flash` + 服务端原生 `deepseek_web_search` / `deepseek_read_url` 只读气闸（零本地权限、绝不污染长期用户画像）；内置本地当天日期锚点与零检索自动重试机制，未真正触发检索时诚实降级而不硬编。
- OpenAI API / ChatGPT 登录用户的后台工坊自动沿用各自配置模型，不再受限于 DeepSeek 模型名。

### 4. 原版选项框轻剧场、单槽短伏笔、空间感与零空转安静小生活
- **`present_choices`**：极低频（默认冷却 6 轮 / 360 秒）弹出原版风格选项框，支持悬停划掉改字等小恶作剧；点击干净入库，按回车可直接掀桌跳过。
- **`schedule_ambush` & `stage_act`**：单槽短延时小伏笔（开口即焚，绝不催回复）；桌角探头与可精确一键还原的单图标轻拨，高专注状态自动避让。
- **零空转安静小生活（`IdleLifeDirector`）**：主通道搭乘既有 `B1` 回看顺风车（0 额外轮询；与手动手工共享 30 分钟冷却防重复制作，空闲自发手作安静放兜里绝不半途抢话）；辅通道严控真人在场（AFK > 10 分钟零请求，安静共处 ≥ 45 分钟、每 6 小时至多 1 次）。
- 所有具身能力均可在 `config.json` 的 `embodied.*` 段独立开关，老配置 100% 平滑兼容。

### 5. 多模态聊天传图、文件拖放、持久化纸条与原版小组件联动（Meta³ Wave F1–F3）
- **原生图片 / 文件附件与直接拖放**：聊天框支持直接拖放本地图片/小文本文件、支持 `Win+Shift+S` 剪贴板截图直接粘贴（DIB 解码）与无字直接发图，并带记忆卫生隔离防止附件原文污染长期记忆。
- **工作台交接与原版小组件桥接**：新增 `WorkingDeskHandoff` 桌面交接上下文与 `NativeWidgetBridge`（识别原版番茄钟专注期、只读感知备忘录与点心状态），同步刷新 `SharedActivity` 陪伴感知。
- **持久化 AI 纸条与原版纸条箱同步**：反思折出的短纸条（`optional_paper` / `revises_unread_paper`）持久化并与原版 `NoteInbox` 同步（180 秒防抖，避免重复刷屏）。
- **克制、真实的记忆与余韵**：统一精简只读回看门面 `review_context`、真实 `SelfPosition` 立场对照、B1 语义几何偶发火花召回（`latent_spark_candidate`）以及 R4 余韵节奏（Afterbeat），清理前台冗余上下文税。

### 6. 语感涌现校准、输入手感、KV 缓存与安装器升级
- **语感与手感打磨**：校准高/低/关三档思考涌现，根除“不是……而是……”模板否定对比句与采访式追问收尾；修复回车键误触/透传（Enter anti-bleed）并放缓日常动作节奏。
- **KV 缓存显著提效**：截屏工具 `capture_current_screen` 在同轮多跳间保持静态声明字节级不变、对齐主动唤醒前缀，实测二跳工具调用 KV 缓存命中率稳定在 **94.5%–97.7%**，大幅节省长对话与工具调用开销。
- **细节与安装器**：消除未建档公开发言收据重复抛 `FileNotFoundException` 的日志噪音；安装器（`.31`）新增 `StageRuntimeProvisioning`，自动校验并原子部署 `stage-runtime/`。

---

## 二、发行文件说明

- **`LilithBridge-Setup-0.5.0-beta-cn31-ed5e9ec7.exe`**：单文件一键安装／升级程序（含插件与 `net48` 微舞台运行环境；纯文字聊天或已装过 `v0.4.1+` 语音包的老玩家**只下这一个即可**）。
- **可选通用本地语音分卷包（复用 `VoicePack-v1`，模型权重未变）**：[**`LilithBridge-VoicePack-v1.zip.001`**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001) · [**`LilithBridge-VoicePack-v1.zip.002`**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002) · [**`VOICEPACK-SHA256SUMS.txt`**](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)（共约 2.9 GB；首次装语音时与本版 `Setup.exe` 放同一文件夹即可免解压直装，老用户无需重下）。
- **`LilithBridge-installer-0.5.0-beta-cn31-ed5e9ec7.zip`**：供旧版安装器在线检测与协议交接的更新包。
- **`LilithBridge-source-0.5.0-beta-cn31-ed5e9ec7.zip`**：清洁 MIT 开源源码包（不含模型权重、私密配置及非 MIT 语料）。
- **`AGENTS.md`**：供玩家侧 AI 助手直接读取的排障、调优与 Vibecoding 二创手册。

详细安装与常见问题见 [安装与使用指南](https://github.com/gtxpz2021/LilithBridge/blob/main/NORMAL-USE.zh-CN.md)，升级兼容与回退说明见 [升级与回退边界](https://github.com/gtxpz2021/LilithBridge/blob/main/UPGRADE-COMPATIBILITY.zh-CN.md)，遇到问题请附脱敏日志提交至 [问题反馈指南](https://github.com/gtxpz2021/LilithBridge/blob/main/FEEDBACK.zh-CN.md)。

---

## 三、技术校验记录（开发者／进阶参考）

<details>
<summary>点击展开本候选校验明细（相对 <code>v0.4.6 / dc655013</code>）</summary>

- **产品 DLL**：`0.5.0-beta`（SHA-256 `ed5e9ec7ef97c0c2875f2ff7783431f6f173f720b8de5565b37641e869d38f04`）
- **微舞台宿主机**：`LilithStageHost.exe`（`.NET Framework 4.8 · x64` + `Microsoft.Web.WebView2 1.0.2903.40`，含独立离屏 `PreviewForm` 防劫持与标题栏「房间」按钮，位于 `LilithBridgeData\stage-runtime\`，游戏进程内零 WebView2 引用）
- **`Verify-All.ps1 -IncludeSemanticAB` 全绿**：Release 0 错误（含 `LilithBridge.csproj` 与 `LilithStageHost.csproj`）、`eval.dll` 134 项、`FreezeCarryTests` 262 项、`DedupVerify`、`PerfBench`、`test_optional_recall_fixture` 3 项、静态清洁检查、语义几何单测 13 项、黄金对照基准（`5E15F27A...`）、真实 BGE 探针。
- **`BugFixTests` 全绿（290/290）**：在既有 267 项之上新增 `R1.1–R4.7` 具身双回路回归（含 `net48` 独立离屏 `PreviewForm` `640×480` 截帧与 3 秒闲置退出、`lilith_room(open_folder)` 与真实 `folder_path` 暴露、手工防重冷却及 KV 缓存静态工具声明验证）。
- **安装器**：`.31`（`0.1.5.31-v0.5.0-beta.1`，`installer_schema: 18`），新增 `StageRuntimeProvisioning` 校验部署 `stage-runtime/`。语音 worker 哈希仍为 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`。
- **已知 Beta 边界**：本候选完成静态身份核对、全量单元测试与本机插件实机验证，单文件安装器 UI 未在全新裸机跑过实装验收；非 Windows 10/11 或未带系统 Edge WebView2 运行时的机器会自动降级为纯文件房间模式而不影响聊天。

</details>
