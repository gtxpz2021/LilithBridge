# 安装、升级与正常使用指南

面向《不/存在的莉莉丝》（The NOexistenceN of Lilith）官方 **1.2.1 · Windows x64** 版本；自 `v0.5.2-beta` 起，面向 **Steam 更新后的 Mono 运行时**（`Lilith_Data\Managed` + `MonoBleedingEdge`，无 `GameAssembly.dll`）。本指南覆盖首次一键安装、分卷语音包免解压直装、保留存档无损升级、游戏内模型与语音配置，以及常见问题排查。

> [!IMPORTANT]
> **先确认你的游戏是 Mono 还是旧 IL2CPP**：Steam 已把游戏更新为 Mono 的，使用本版 `v0.5.2-beta`；仍在旧 IL2CPP 游戏（有 `GameAssembly.dll`）上的，请继续使用 `v0.5.1-beta` 的 Setup（`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`），本版安装器识别到旧 IL2CPP 会停止并提示。**旧安装器在 Mono 游戏上无法自更新，必须手动下载本版 Setup**。

---

## 一、一键安装与无损升级（共用同一个向导）

> [!IMPORTANT]
> 开始安装或覆盖更新前，请先**正常退出游戏**。更新版本时**不要清空存档、不要删除 `LilithBridgeData/`、也不要手动删日志或旧加载器备份**。旧加载器与旧插件会被安装器移到 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`，不会删除。

1. **获取最新版安装程序（与可选本地语音包）**：
   - **Mono 游戏**：打开[**最新版发布页**](https://github.com/gtxpz2021/LilithBridge/releases/latest)，手动下载 **`LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`**（本版是 Mono-only；旧安装器点「检查项目更新」在 Mono 游戏上无法识别或交接，请勿依赖）。它会一并部署 BepInEx 5.4.23.6 Mono 加载器、BCL 覆盖层、公共化 patcher、插件、9 个依赖与 `stage-runtime/` 断网微舞台环境，无需额外装 `.NET 6 Desktop`。已经装过 `v0.4.1` 以后语音包的，不用重下那约 2.9 GB。
   - **旧 IL2CPP 游戏**：继续使用 `v0.5.1-beta` 的 `LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`；不要再运行 Mono 版 Setup。
   - **想启用本地离线语音（SenseVoice 听写 + 48kHz 莉莉丝原声）**：把 **`LilithBridge-VoicePack-v1.zip.001`** 与 **`.002`** 和 `Setup.exe` 放在**同一个文件夹**里即可。**切勿手工解压缩，也无需安装 WinRAR / 7-Zip**，安装器会直接跨分卷内存流式直装。
   - **暂不需要语音、只想先打字聊天**：只下载单个 `Setup.exe` 即可直接运行，之后随时把语音分卷放到同目录重开向导补装即可。
2. **核对目录与一键确认**：双击运行安装器，它会自动定位已安装的 `Lilith.exe` 目录（找不到时点「选择游戏目录…」手工指定）并自动勾好推荐组件：
   - **插件与加载器**：默认勾选。Mono 游戏会使用包内固定的 **BepInEx 5.4.23.6 + Doorstop 4.6.0** 加载链（含 4 个 BCL 覆盖 DLL 与公共化 patcher），不再下载旧 BepInEx 6 be.769；若已装旧 IL2CPP 加载器，会先备份再切换。遇到未知加载器文件时停止，不删除。
   - **本地召回（推荐默认勾选）**：自动在专属短目录准备好私有 Python 3.12.10、环境与 `BGE-small-zh-v1.5` 双子空间语义召回模型（约 `0.77 GiB` 下载，建议预留 `8 GiB` 空间；已装过的老用户会自动原地热更新最新 `semantic_worker.py`，无需重复下载）。
   - **本地离线语音包（同目录有分卷或此前已安装时自动勾选）**：自动从同目录 `.zip.001/.002`（或 `voice-pack/` 目录）安装 SenseVoice + Qwen3-TTS 1.7B + 48kHz FlashSR 模型与独立依赖，并为你保留与补齐 `tts.*` / `stt.*` 推荐路径，无需手工改 `config.json`。
   - **随包第一作语料**：默认勾选自动配置与授权提示。
3. **Mono 版不需要等待 interop**：本版一次性写齐加载器、覆盖层、配置与插件，不再要求"先启动游戏生成 `BepInEx\interop`"。旧 IL2CPP 加载器/旧插件会被移入 `loader-migrations\<id>\before\` 后再写入新加载链；装完后正常启动游戏即可。若向导提示迁移/冲突/回滚，按向导提示处理，不要手工删除备份。
4. **存档与设置如何被保护**：
   - 安装器管理 `BepInEx\plugins\LilithBridge.dll`、`BepInEx\plugins\LilithBridge.data-dir.txt` 标记，以及 Mono 加载链所需的 `winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、`BepInEx\core`、`BepInEx\unstripped_corlib`、`BepInEx\config\BepInEx.cfg`、`BepInEx\patchers\LilithBridge.MonoPublicizer.dll` 与 9 个依赖 DLL（并在 `.LilithBridge-installer\` 保留事务与 `loader-migrations` 备份）。
   - 你原有的 **`LilithBridgeData/`**（以及老版本沿用的 `%APPDATA%\LilithAI`）、`config.json`、所有回忆/笔记、`v4-b1-continuity-v2.sqlite3`、DeepSeek Key、ChatGPT 登录凭据与游戏原生存档，**全程保持原位、绝不覆盖或重置**。安装器会在数据根写入/更新自己的进度状态文件 `LilithBridgeData\.unified-setup-state.json`（既有的 `WizardCore` 回执文件，**不是对话/记忆数据**）；用户数据以逐字节保留为准。
   - **没写完的反思**：不挡这次安装，安装器也不改那份记录。下一回打开游戏时，能正常收尾的会自己收尾；收不了的那一轮放下。已经保存的笔记、记忆、密钥和登录态留在原地。不要为了升级去手删 `v4-reflection-window.json`。
   - **第三方 IL2CPP mod**：原先为 IL2CPP / BepInEx 6 编译的第三方插件与 patcher 通常无法在 Mono / BepInEx 5 下加载，且可能冲突。安装器只迁移 LilithBridge 自己的旧 loader/插件与已知旧 loader 文件；其他第三方 `plugins` / `patchers` / `config` 会保留但不会被适配。升级前请备份并停用或更新它们。

---

## 二、进入游戏与模型／语音配置

看到向导提示「完成」后正常进入游戏，在游戏内右上角打开 **`⋯ → 模型与资料设置`**：

| 设置方式 | 游戏内操作路径 | 注意事项 |
|---|---|---|
| **DeepSeek 官方 / 兼容接口** | 在「对话模型」选 `DeepSeek` 与模型（推荐 `deepseek-flash` 或纯文本 `deepseek-v4-pro`），再到 **「密钥与隐私」** 填写并保存 API Key；需要接入自定义兼容 HTTPS 端点可在 `config.json` 修改 `provider.base_url` | DeepSeek / 兼容服务 Key 沿用本机 `config.json` 明文格式保存，**请勿将配置文件或整包发给他人** |
| **ChatGPT 登录** | 在 **「认证账户」** 页点击 **`Continue with ChatGPT`**，在浏览器完成官方授权 | 使用该账户可用计划额度（无需 API Key），凭据以 Windows DPAPI 本机加密保存；API 与订阅额度互相独立 |
| **OpenAI 官方 API** | 在「对话模型」选 `OpenAI` 与预设模型（`GPT-6.1 Terra` / `GPT-6.1 Sol` / `GPT-6 Astra`）或输入自定义模型 ID，再去「密钥与隐私」加密保存 Key | 走官方 Responses API（`api.openai.com/v1`，`store=false`），Key 以 Windows DPAPI 本机加密保存；保存前请确认账户权限与余额 |

### 第一次用：默认已经准备好，推荐设置只补旧配置

打开设置面板顶部的 **`推荐使用设置`**：
- 新装的**看屏、理解保存（B1）、后台反思、按需回看、10 个日用连续性开关与私下试玩**已经默认开启，不必先点推荐才能用。
- 从上个版本升级的旧配置，首次启动会自动做一次迁移：补齐缺失的新默认，并把旧模板写死的 `vision.enabled=false` 与 `revisit_thought_tool_enabled=false` 打开；其余你明确关掉的项保留。迁移前会在同目录留下 `config.json.before-daily-defaults-v1.bak` 备份。
- 点 **「知情并采用推荐 · 保留已有关闭项」** 仍会补齐旧配置里缺失的理解保存、后台反思与按需回看，并尊重已有选择；它不会替你打开看屏，也不会覆盖已有关闭项。
- 如果你之前彻底关闭过后台记忆、想重新启用：可点击 **「明确开启普通记忆提取与反思工作」**（或随时在同一位置关掉）。
- 看屏、理解保存、按需回看和临时表达之后可以在 **「对话过程」** 页单独开关；后台、作品片段引用与本地语音开关在 **「后台与费用」「作品资料」** 页。**看屏默认开启，但只在本轮需要时取当前屏幕，不会定时自动截屏，截图默认不落盘**；可在「对话过程」随时关闭。自动随机截图（`meta.auto_vision`）仍默认关闭。

### 开始对话与本地语音使用方式

- **文字对话**：回到桌面主场景（角色清醒且关闭原生系统设置菜单），按 **回车键（Enter）** 打开输入框即可聊天；随时可直接发下一句话打断她还没说完的气泡。
- **本地语音听写（STT，需已安装语音包并启用）**：按语音热键（默认 **`F8`**）或点击输入框旁的 **「语」** 按钮开始对麦克风说话，再次按下结束收音；识别文字会实时显示在输入框里供你修改，**绝不会不经确认直接发送**，核对后按回车发送。
- **48kHz 语音播报（TTS）**：启用后莉莉丝会在气泡弹出时同步开口说话，并在每一段播完后自动翻下一泡；若你在她说话中途直接输入或开麦，她会立即收敛当前语音响应你的新话。

---

## 三、常见问题排查

| 遇到的情况 | 建议处理方式 |
|---|---|
| **找不到 `Lilith.exe`** | 在 Steam 库中右键游戏 → 管理 → 浏览本地文件，把该目录路径选给安装器。 |
| **提示游戏正在运行 / 文件被占用** | 正常退出游戏窗口后再点继续；不要强行结束还在写数据库的进程。 |
| **Steam 更新后游戏打不开，或旧加载器报错/崩溃** | Steam 更新把游戏换成了 Mono 运行时，旧 BepInEx 6 IL2CPP 加载器与旧插件不再适用。退出游戏，运行本版 `LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe` 完成 Mono 迁移；旧加载器/旧插件会被备份到 `.LilithBridge-installer\loader-migrations\<id>\before\`。 |
| **旧安装器点「检查项目更新」没反应 / 提示无法安装** | v0.5.1 及更早安装器只认识旧 IL2CPP 游戏，在 Mono 游戏上无法自更新或交接。请从 [Releases 页面](https://github.com/gtxpz2021/LilithBridge/releases/latest) **手动下载**本版 `Setup-*.exe` 运行；记忆与配置照常保留。旧 IL2CPP 游戏请继续用 v0.5.1。 |
| **语音包怎么装最省事？需要自己解压 `.001/.002` 吗？** | **不需要解压！**只要把 `LilithBridge-VoicePack-v1.zip.001`、`.002` 和 `LilithBridge-Setup-*.exe` 放在同一个文件夹里运行安装器，向导就会自动发现并勾选语音包，直接跨分卷流式安装完成。 |
| **我从旧版升级，旧插件数据会被清掉吗？** | 不会。安装器会先备份旧加载器与旧插件，保留 `LilithBridgeData/`、`config.json`、标记和其他第三方文件，再写入 Mono 加载链；旧 Work/回执与数据库日志按只读兼容处理。 |
| **按回车键没有打开输入框** | 确认游戏内已回到日常桌面场景、角色清醒且系统设置菜单已关闭；若仍无效，检查是否把插件装在了与实际启动目录不同的另一个游戏副本里。 |
| **输入后报错 / 没有收到回复** | 先核对「对话模型」提供方、「密钥与隐私」或「认证账户」是否已保存生效、账户额度是否充足以及网络环境。不要连续多次重发产生额外费用。 |
| **想回退到旧加载器/旧插件** | Mono 迁移的备份在 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`；迁移回滚请用安装器 **「回退上次安装」（组合回退插件+加载器）**，或对应入口同时恢复旧 loader 与旧插件（单独回退插件事务只处理插件，不能恢复已归档的旧 loader）。回退只还原加载器/插件，**不是数据快照回退**；如需回退数据，请用升级前整套 `LilithBridgeData` 备份。旧 IL2CPP 加载器/插件在 Steam 已升级为 Mono 的游戏上无法运行，回退主要用于排查；旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义。 |
| **安装中部分依赖下载失败** | 向导已核验缓存的文件会自动复用；可先打开向导里的下载自检或参阅[网络自检](NETWORK-DIAGNOSTIC.md)，确认网络后重新继续即可，已保存记忆不会丢失。 |

---

## 四、默认开启的日用能力（可随时关闭）

`v0.5.1-beta` 起，下面这些日用能力在代码里**默认开启**；`v0.5.2-beta` 不改动这些默认值。新装直接生效；旧配置里没有这些键时，也会按新默认生效。

| 能力 / 键 | 作用 | 本版默认 |
|---|---|---|
| `dialogue.history_arrangement_mode` | `preserve_turns` 较完整保留近期角色顺序；`hybrid`、`ondemand_older` 仍可选 | `preserve_turns` |
| `dialogue.previous_session_ondemand_enabled` | 按需找回上次未总结的交流 | 开 |
| `dialogue.thought_source_expansion_enabled` | 旧话可按需展开到原话依据 | 开 |
| `dialogue.revisit_thought_tool_enabled` | 旧理解可重看、修订或维持，结果在之后相关交谈中自然可见 | 开 |
| `dialogue.retrospective_lessons_enabled` | 旧心得仍可写、查、修订、收起；普通对话停用独立经验法则栏 | 开 |
| `dialogue.persisted_self_draft_enabled` | 留给自己的话可跨启动保留 | 开 |
| `dialogue.sealed_encounter_enabled` | 普通文本文件附件先成为未拆来稿，她决定何时读；关闭时仍按原方式直接读 | 开 |
| `dialogue.intervention_inquiry_enabled` | 可查询系统白名单干预并记录异议（只登记，不改人格/配置） | 开 |
| `dialogue.readonly_tool_batch_enabled` | 同轮最多并行 2 个独立只读工具 | 开 |
| `dialogue.proactive_scoped_read_enabled` | 主动轮可按权限查阅自己的房间/草稿 | 开 |
| `embodied.room_trial_enabled` | 私下离屏试按作品；需要本版安装器部署的新版 `stage-runtime`，旧宿主会明确返回不支持 | 开 |
| `vision.enabled` | 看屏：本轮确实需要时才取当前桌面；截图随该轮对话发给模型提供方；不会定时自动截屏 | 开（`save_frames` 默认关，不落盘） |
| `b1.enabled` / `reflection_reconsideration_enabled` / `proactive_read_only_enabled` | B1 理解保存、后台反思与主动只读查阅 | 开 |
| `memory.derived_write_enabled` | B1 理解保存所依赖的派生写入 | 开 |
| `review_context.mode` | 按需回看旧对话、笔记、旧纸条与作品；由她决定是否查阅 | `on_demand` |

### 升级时的迁移

- 首次启动本版时，若数据根里已有旧 `config.json` 且尚未迁移，会先同目录写入 `config.json.before-daily-defaults-v1.bak`，再执行一次升级：补齐缺失的新默认；把旧模板写死的 `vision.enabled=false` 与 `revisit_thought_tool_enabled=false` 打开；其余明确写下的关闭项（`b1.*=false`、`review_context.mode=off/request`、`derived_write=false`、`hybrid`、其他日用 `false`、`room_trial=false`）保留。
- 迁移会写入 `meta.daily_defaults_version = 1` 和 `.lilithbridge-daily-defaults-v1`。此后你在游戏里关掉的看屏、B1、按需回看或临时表达不会被重启重新打开；其余开关的关闭方式见下。
- 安装器本身不写这些开关，也不删迁移标记；只有你在向导里改模型/提供方、选本地召回、语音或作品语料时，才合并写入对应字段。
- 迁移规则与数据兼容细节见[升级与回退边界](UPGRADE-COMPATIBILITY.zh-CN.md)。

### 想关闭某项

**看屏 / 理解保存（B1）/ 按需回看 / 临时表达**：打开游戏内 **`⋯ → 模型与资料设置 → 对话过程`**，点对应按钮即可。看屏关闭后本轮不会再取图；关闭 B1 只是不再新增/读取 B1 理解，已有内容保留；重新开启 B1 会同时开启后台反思与主动只读查阅。

其余开关：先正常退出游戏，编辑 `LilithBridgeData\config.json`，**只写你要改的键**即可；没写的键继续用默认值。例如只关闭来稿与私下试玩、把历史排列改回兼容模式：

```json
{
  "dialogue": {
    "history_arrangement_mode": "hybrid",
    "sealed_encounter_enabled": false
  },
  "embodied": {
    "room_trial_enabled": false
  }
}
```

其余日用开关仍保持当前值；改完正常重启游戏即可生效。如果某项你不想动，不要写它，也不要整段覆盖整个配置文件。

- **不需要任何格式命令**：来稿只需要在聊天框正常附上文本文件（可带附言），一切由她自行决定先读、先写还是先放。
- 本版 `config.example.json` 已附上这份日用参考值，但它只是示例，安装器不会强制写入或覆盖你的配置。
- `room_trial` 依赖本版安装器部署的新版 `stage-runtime`；旧宿主会明确返回 `host_unsupported`，不会绕道公开展示。只手工替换 DLL 而不更新宿主时，请先重新运行本版安装器。
- **仍保持按需/关闭的能力**：一起看（`shared_activity.enabled`）、小工作台（`workbench.enabled`）、临时表达与 `express_and_continue`（`expression_yield_tool_enabled`）默认关闭；自动随机截图（`meta.auto_vision`）默认关闭；本地语音与语义召回仍由安装器按你勾选的组件启用。
- 试用后想回退，或想了解草稿、来稿、旧理解等新数据的向前兼容边界，见[升级与回退边界](UPGRADE-COMPATIBILITY.zh-CN.md)。

---

## 五、获取支持与反馈

遇到无法解决的问题，欢迎到 [GitHub Issues](https://github.com/gtxpz2021/LilithBridge/issues) 提交反馈。请先查阅[反馈与脱敏指南](FEEDBACK.zh-CN.md)，确认已附上版本号、发生时间与脱敏日志，并**避免上传 Key、认证文件或整个 `LilithBridgeData` 目录**。

[回到首页](README.md) · [架构入门](ARCHITECTURE.md) · [本版更新说明](RELEASE-NOTES.zh-CN.md) · [升级兼容性](UPGRADE-COMPATIBILITY.zh-CN.md)
