# 安装、升级与正常使用指南

适用于《不/存在的莉莉丝》官方 V4.1 Steam Mono 版（Unity 2021.3.45f2，Windows x64）。游戏目录应有 `Lilith_Data\Managed` 与 `MonoBleedingEdge`，没有 `GameAssembly.dll`。

> [!IMPORTANT]
> 仍在旧 IL2CPP 游戏上（有 `GameAssembly.dll`）请继续用 `v0.5.1-beta` 的 `LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`。Steam 已更新到 Mono 时，v0.5.1 及更早的安装器无法自更新，请手动下载下面的 Mono 安装器。

---

## 一、一键安装与升级

1. **正常退出游戏和舞台**。升级前备份 `LilithBridgeData/` 或实际使用的数据目录（早期版本可能沿用 `%APPDATA%\LilithAI`）。不要删除日志、旧加载器或迁移备份。
2. 从 [v0.5.3-beta 发布页](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.3-beta) 下载 **`LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe`**。只打字聊天就下载这一个文件。首次装本地语音时，把 `LilithBridge-VoicePack-v1.zip.001` 和 `LilithBridge-VoicePack-v1.zip.002` 放到安装器旁，无需解压。已有可用的 v0.4.1+ 语音包可以复用。
3. **确认游戏位置**。如果自动定位有误，点「更换位置…」选包含 `Lilith.exe` 的目录。新装默认进游戏后设置服务，无需先填 API Key。升级默认沿用原来的服务、凭据与已有可选组件开关。
4. 核对摘要后点**安装或更新**。完成后直接关闭向导，从 Steam 启动游戏。Mono 加载链随包提供，无需先运行游戏生成 interop。

### 什么时候需要展开「更多选项」

- **本地记忆检索**使用私有 Python 和 `BGE-small-zh-v1.5`。首次补齐资源可能下载约 0.75 GiB，建议预留 8 GiB 磁盘空间。带宽有限时可先取消这一项，以后重开安装器补装。
- **本地语音**包括 SenseVoice 听写和本地播报。向导能识别同目录的分卷。升级时如果原先关着语音，想用时请手动勾选。
- **第一作资料库**的模型读取权限由你决定。安装器不会自动授权。勾选允许读取后，相关片段可能发给所用的对话服务。
- **网络与离线资源**可指定离线资源目录。安装器先检查本地和缓存，缺少的检索依赖优先从清华、上海交大或 ModelScope 下载，失败时切换到对应官方源。每个文件都要通过大小和 SHA-256 校验。[查看来源和重试规则](INSTALL-CHAIN.zh-CN.md)

### 升级会改动什么

安装器部署插件、舞台与 BepInEx 5.4.23.6 + Doorstop 4.6.0 加载链。由旧 IL2CPP 切换时，识别出的旧加载器及插件会先移到 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`。遇到无法确认的加载器文件请按提示排查。原有 IL2CPP 第三方 mod 可能无法在 Mono 上加载，请先备份并停用或更新。

记忆、笔记、密钥、登录态与游戏原生存档留在原处。向导会保存安装状态，按所选项目合并必要配置。未写完的反思不必手工处理。加载器备份不包含个人数据，回退前请查阅[升级兼容说明](UPGRADE-COMPATIBILITY.zh-CN.md)。

---

## 二、进入游戏与模型／语音配置

首次进入游戏，在右上角打开 **`⋯ → 模型与资料设置`** 并选择服务。原服务可用时无需重新配置。

| 设置方式 | 游戏内操作路径 | 注意事项 |
|---|---|---|
| **DeepSeek 官方 / 兼容接口** | 在「对话模型」选 `DeepSeek` 与模型（推荐 `deepseek-flash` 或纯文本 `deepseek-v4-pro`），再到 **「密钥与隐私」** 填写并保存 API Key；需要接入自定义兼容 HTTPS 端点可在 `config.json` 修改 `provider.base_url` | DeepSeek / 兼容服务 Key 沿用本机 `config.json` 明文格式保存，**请勿将配置文件或整包发给他人** |
| **ChatGPT 登录** | 在 **「认证账户」** 页点击 **`Continue with ChatGPT`**，在浏览器完成官方授权 | 使用该账户可用计划额度（无需 API Key），凭据以 Windows DPAPI 本机加密保存；API 与订阅额度互相独立 |
| **OpenAI 官方 API** | 在「对话模型」选 `OpenAI` 与预设模型（`GPT-6.1 Terra` / `GPT-6.1 Sol` / `GPT-6 Astra`）或输入自定义模型 ID，再去「密钥与隐私」加密保存 Key | 走官方 Responses API（`api.openai.com/v1`，`store=false`），Key 以 Windows DPAPI 本机加密保存；保存前请确认账户权限与余额 |

### 第一次用与旧配置补齐

新装可以直接使用默认设置。旧配置需要补齐时，在设置面板顶部打开 **`推荐使用设置`**。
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
| **提示游戏正在运行 / 文件被占用** | 正常退出游戏与舞台，等文件写入完成再继续。 |
| **Steam 更新后游戏打不开，或旧加载器报错/崩溃** | Steam 更新把游戏换成了 Mono 运行时，旧 BepInEx 6 IL2CPP 加载器与旧插件不再适用。退出游戏，运行本版 `LilithBridge-Setup-0.5.3-beta-cn36-c07095aa.exe` 完成 Mono 迁移；旧加载器/旧插件会被备份到 `.LilithBridge-installer\loader-migrations\<id>\before\`。 |
| **旧安装器点「检查项目更新」没反应 / 提示无法安装** | v0.5.1 及更早安装器只认识旧 IL2CPP 游戏，在 Mono 游戏上无法自更新或交接。请从 [Releases 页面](https://github.com/gtxpz2021/LilithBridge/releases/latest) **手动下载**本版 `Setup-*.exe` 运行；记忆与配置照常保留。旧 IL2CPP 游戏请继续用 v0.5.1。 |
| **语音分卷要手动解压吗？** | 两卷放在安装器旁即可。需要补装时，在「更多选项」中选中本地语音。 |
| **原有数据会被清掉吗？** | 升级保留日常数据。迁移备份只覆盖加载器和插件，想保留可恢复的旧数据，请提前备份整个数据目录。 |
| **按回车键没有打开输入框** | 确认游戏内已回到日常桌面场景、角色清醒且系统设置菜单已关闭；若仍无效，检查是否把插件装在了与实际启动目录不同的另一个游戏副本里。 |
| **输入后报错 / 没有收到回复** | 先核对「对话模型」提供方、「密钥与隐私」或「认证账户」是否已保存生效、账户额度是否充足以及网络环境。不要连续多次重发产生额外费用。 |
| **想回退到旧加载器/旧插件** | Mono 迁移的备份在 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`；迁移回滚请用安装器 **「回退上次安装」（组合回退插件+加载器）**，或对应入口同时恢复旧 loader 与旧插件（单独回退插件事务只处理插件，不能恢复已归档的旧 loader）。回退只还原加载器/插件，**不是数据快照回退**；如需回退数据，请用升级前整套 `LilithBridgeData` 备份。旧 IL2CPP 加载器/插件在 Steam 已升级为 Mono 的游戏上无法运行，回退主要用于排查；旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义。 |
| **部分依赖下载失败** | 保留缓存并重新运行安装器。已验证的文件会复用，服务器支持时可从中断处继续。也可在「更多选项」指定离线资源目录。详见[网络自检](NETWORK-DIAGNOSTIC.md)。 |

---

## 四、默认开启的日用能力（可随时关闭）

以下是新装时的日用默认值。旧配置的迁移与保留规则见表后说明。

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
- 安装器不写入或删除日用迁移标记。设置服务或可选组件时，只合并相关配置。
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

## 安装中断后怎样继续

| 看到的情况 | 接下来怎么做 |
| --- | --- |
| 等待退出 | 正常退出游戏和单独打开的舞台，回到向导点「继续安装」。 |
| 缺少离线资源或网络中断 | 在「更多选项」选择补齐后的资源目录或允许联网。也可取消加装本地检索和语音，先完成主体安装。已校验的文件可以复用。 |
| 剩余空间不足 | 按提示核对相应盘符。游戏、模型、下载缓存与私有运行环境可能位于不同的盘。 |
| 配置已被其他程序改动 | 点「重新读取设置」，复核组件和当前服务后再继续。需要换服务时重新填写密钥。 |
| 已显示插件就绪，后续步骤未完成 | 可以重试或取消加装有问题的可选组件。需要恢复插件时，展开「更多选项」，核对回退清单后再确认。 |
| 上一次安装被意外中断 | 使用「更多选项」里的「中断恢复」。若提示文件已被改动，请先保留备份和当前资料，再按[反馈指南](FEEDBACK.zh-CN.md)提供检查代码。 |

遇到安装失败请保留原来的资料目录和安装备份。反馈时请勿上传密钥、登录凭据、完整配置、聊天或记忆文件。
