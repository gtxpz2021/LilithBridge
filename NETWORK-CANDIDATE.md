# LilithBridge v0.5.0-beta · `d866948c`

面向官方游戏 **1.2.1 · Windows x64**（Beta 预览发布）。  
在 `v0.4.6` 的内在底色、思考档位与反思恢复之上，**`v0.5.0-beta` 首次引入「快慢双回路具身系统」：莉莉丝拥有了独立的桌角小房间（`LilithRoom/`）、零外链断网微舞台浮窗、后台异步手作工坊、官方云端只读联网查证、原版选项框轻剧场，以及零空转顺风车式的安静小生活。**

> [!IMPORTANT]
> **怎么安装、怎么升级（首次安装与老玩家无损覆盖通用）**
> - **已装 `v0.4.1+` 语音包的老玩家极速升级**：**无需重新下载 2.9 GB 的 `VoicePack` 分卷！** 只需下载约 56 MB 的 **`LilithBridge-Setup-0.5.0-beta-cn31-d866948c.exe`** 双击运行。向导保留既有模型环境，更新 `LilithBridge.dll` 并自动部署零依赖 `.NET Framework 4.8` 版微舞台宿主机 `LilithBridgeData\stage-runtime\`。本版语音脚本与 `v0.4.5` / `v0.4.6` 相同。
> - **首次安装本地语音（SenseVoice 听写 + 48kHz 莉莉丝原声）**：把通用分卷 **`LilithBridge-VoicePack-v1.zip.001`** 与 **`.002`** 跟 `Setup.exe` 放在**同一个文件夹里**直接运行即可——向导会在内存里跨分卷流式直装，**不用装压缩软件、不用手动解压合并、不占双倍磁盘空间**。
> - **绝对保留存档**：覆盖升级保留原有的 `LilithBridgeData`（含 `%APPDATA%\LilithAI`）、`config.json`、记忆库、笔记、`B1` SQLite、DeepSeek Key、ChatGPT 登录态与游戏原生存档。动手前请先**正常退出游戏**。没写完的一轮反思不会挡住安装；下一回打开游戏时，能正常收尾的会自己收尾，收不了的放下。

---

## 一、这一版新增与改进了什么？

### 1. 桌角小房间（`LilithRoom/`）与自定尺寸的断网微舞台浮窗
- 莉莉丝现在拥有一个只属于她的本地文件夹 `LilithBridgeData\LilithRoom\`（含 `creations/`、`notes/`、`clippings/`、`drafts/`）。你可以直接编辑里面的文件，或者丢一张图片（`.png/.jpg/.webp/.gif`）进去，她留意到变动后会自己查看。
- 独立进程 **`LilithStageHost.exe`**（`.NET Framework 4.8` + 系统自带 Edge WebView2，无需额外安装 `.NET 6 Desktop Runtime`，闲置 300 秒自动退出，游戏退出由 Windows Job Object 强托管零残留）在 7 层断网气闸里渲染她亲手做的单文件 HTML/SVG 互动小玩意与小画。
- **她可以自己决定窗口尺寸与互动方式**：支持 `240×180` 至 `960×760` 自由构图并随屏幕工作区自动避让；页面内点击会通过 `window.lilithStage.emit` 实时回传给莉莉丝（也支持受限 `window.lilithStage.resize`），同时玩家自己可以自由拖标题栏移动、拖边框缩放、切换置顶或双击还原默认尺寸。

### 2. 快慢双回路后台异步工坊（`LilithCraftWorker`）
- 主对话门面收敛为干净的会话级静态工具腰带（`lilith_room` 四合一折叠 `inspect / note / present / craft`，清退长期零调用工具）。
- 当她起意做小游戏或手绘 SVG 时，主对话 2–3 秒照常和你说话不卡输入框；后台工匠台异步完成起草、离屏真实像素截帧、JS 报错检测与 0–2 轮视觉自愈，做好后再避开高专注期自然递到你面前。

### 3. 云端只读联网查证（`web_forage`）与多服务商兼容
- DeepSeek 官方接口默认使用 `deepseek-flash` + 服务端原生 `deepseek_web_search` / `deepseek_read_url` 只读气闸（零本地权限、绝不污染长期用户画像）；新增当天日期锚点与零检索自动重试机制，未真正触发检索时诚实降级而不硬编。
- OpenAI API / ChatGPT 登录用户的后台工坊自动沿用各自配置模型，不再受限于 DeepSeek 模型名。

### 4. 原版选项框轻剧场、单槽短伏笔、空间感与安静小生活
- **`present_choices`**：极低频（默认冷却 6 轮 / 360 秒）弹出原版风格选项框，支持悬停划掉改字等小恶作剧；点击干净入库，按回车可直接掀桌跳过。
- **`schedule_ambush` & `stage_act`**：单槽短延时小伏笔（开口即焚，绝不催回复）；桌角探头与可精确一键还原的单图标轻拨，高专注自动避让。
- **零空转安静小生活（`IdleLifeDirector`）**：主通道搭乘既有 `B1` 回看顺风车（0 额外轮询），辅通道严格门控真人在场（AFK > 10 分钟零请求，安静共处 ≥ 45 分钟、每 6 小时至多 1 次）。
- 所有具身能力均可在 `config.json` 的 `embodied.*` 段独立开关，升级与老配置 100% 兼容。

### 5. KV 缓存稳定与实机体验修复
- 截屏工具 `capture_current_screen` 在同轮多跳间保持静态工具声明不变，主动唤醒对齐系统前缀，避免无谓的 KV 缓存击穿；
- 修复 `lilith_room(inspect)` 传子目录名（如 `creations`）被拒、修复工匠台 4096 token 截断上限（提升至 8192）、消除未建档公开发言收据重复抛 `FileNotFoundException` 的日志噪音。

---

## 二、发行文件说明

- **`LilithBridge-Setup-0.5.0-beta-cn31-d866948c.exe`**：单文件一键安装／升级程序（含插件与 `net48` 微舞台运行环境；纯文字聊天或已装过 `v0.4.1+` 语音包的老玩家**只下这一个即可**）。
- **`LilithBridge-VoicePack-v1.zip.001` / `.002` + `VOICEPACK-SHA256SUMS.txt`**：可选本地双向语音分卷整合包（共约 2.9 GB，与 `v0.4.1` 分卷完全通用；首次安装语音时与 `Setup.exe` 放同一文件夹即可免解压直装）。
- **`LilithBridge-installer-0.5.0-beta-cn31-d866948c.zip`**：供旧版安装器在线检测与协议交接的更新包。
- **`LilithBridge-source-0.5.0-beta-cn31-d866948c.zip`**：清洁 MIT 开源源码包（不含模型权重、私密配置及非 MIT 语料）。
- **`AGENTS.md`**：供玩家侧 AI 助手直接读取的排障、调优与 Vibecoding 二创手册。

详细安装与常见问题见 [安装与使用指南](NORMAL-USE.zh-CN.md)，升级兼容与回退说明见 [升级与回退边界](UPGRADE-COMPATIBILITY.zh-CN.md)，遇到问题请附脱敏日志提交至 [问题反馈指南](FEEDBACK.zh-CN.md)。

---

## 三、技术校验记录（开发者／进阶参考）

<details>
<summary>点击展开本候选校验明细（相对 <code>v0.4.6 / dc655013</code>）</summary>

- **产品 DLL**：`0.5.0-beta`（SHA-256 `d866948c8311e017c29fff1d5482472719c2fb96e85c7f4c37376ec93485a9ae`）
- **微舞台宿主机**：`LilithStageHost.exe`（`.NET Framework 4.8 · x64` + `Microsoft.Web.WebView2 1.0.2903.40`，位于 `LilithBridgeData\stage-runtime\`，游戏进程内零 WebView2 引用）
- **`Verify-All.ps1 -IncludeSemanticAB` 全绿**：Release 0 错误（含 `LilithBridge.csproj` 与 `LilithStageHost.csproj`）、`eval.dll` 134 项、`FreezeCarryTests` 262 项、`DedupVerify`、`PerfBench`、`test_optional_recall_fixture` 3 项、静态清洁检查、语义几何单测 13 项、黄金对照基准（`5E15F27A...`）、真实 BGE 探针。
- **`BugFixTests` 全绿（288/288）**：在既有 267 项之上新增 `R1.1–R4.5` 具身双回路与 `net48` 实机离屏截帧回归（含 `640×480` 自定义尺寸截帧、JS 报错捕获与 3 秒闲置自动退出）。
- **安装器**：`.31`（`0.1.5.31-v0.5.0-beta.1`，`installer_schema: 18`），新增 `StageRuntimeProvisioning` 校验部署 `stage-runtime/`。语音 worker 哈希仍为 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`。
- **已知 Beta 边界**：本候选完成静态身份核对、全量单元测试与本机插件实机验证，单文件安装器 UI 未在全新裸机跑过实装验收；非 Windows 10/11 或未带系统 Edge WebView2 运行时的机器会自动降级为纯文件房间模式而不影响聊天。

</details>
