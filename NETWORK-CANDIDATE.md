# LilithBridge v0.5.2-beta · `5703512a`

面向 **Steam 更新后的《不/存在的莉莉丝》Mono 运行时（Unity 2021.3.45f2 · Windows x64）**。Beta 预览发布 · 2026-12-16。

Steam 上的游戏本体已经完成一次运行时迁移：旧的 Unity IL2CPP 构建换成了 Mono 构建（`Lilith_Data\Managed` 取代了 `GameAssembly.dll` 与 `il2cpp_data`）。旧版 BepInEx 6 IL2CPP 加载器和旧插件在这份新游戏上无法正常启动，因此 `v0.5.2-beta` 首先是一次**运行时迁移版**：把 LilithBridge 接到 Mono 游戏可用的 BepInEx 5 加载链上，并让安装器负责把旧 IL2CPP 安装安全迁到新布局。

与此同时，本版顺手修掉了一个会让她“以为看到了第二张图、其实没看到”的批量只读工具故障：同一轮并行读取两张图片时，第二个只读调用只回传了文字回执，图片没有附进下一次模型请求。

日常功能、默认开启项与 v0.5.1-beta 保持一致；本版不新增日用能力，也不改变默认值。

> [!IMPORTANT]
> **安装与升级说明（先读完再动手）**
> - **本版只面向 Mono 游戏**：Steam 更新后的游戏目录含 `Lilith_Data\Managed\Assembly-CSharp.dll`，没有 `GameAssembly.dll`。**仍在旧 IL2CPP 游戏上的玩家请继续使用 `v0.5.1-beta`**（[`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.1-beta/LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe)）。本版安装器识别到旧 IL2CPP 游戏会明确停止并提示改用 v0.5.1，不会把 Mono 载荷塞进旧游戏。
> - **旧安装器在 Mono 游戏上无法自更新**：v0.5.1 及更早的安装器只认识旧 IL2CPP 游戏，无法识别 Steam 更新后的 Mono 目录，也不会自动交接。请**手动下载**本版 [`LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe) 直接运行；不要依赖旧安装器的「检查项目更新」。
> - **旧插件可以在 Mono 游戏上直接升级**：`v0.4.0`–`v0.5.1-beta` 的已知旧插件（含 `v0.5.1-beta` `3cc476c9…`、`v0.5.0-beta`、社区热修 `.32` / `.33`）、0.5.1 Mono 预发布构建 `3e71a93d…` 以及更早已列入已知哈希的旧版本（含真实旧机 `0.3.150.104`，`2911b569…`）都可以直接运行本版 Setup。安装器会先把旧 IL2CPP 加载器（BepInEx 6 core、`BepInEx\interop`、`unity-libs`、`cache`、`dotnet\`、根目录 `winhttp.dll` / `doorstop_config.ini` / `.doorstop_version` 等）与旧插件**移动到备份目录** `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`，再写入 Mono 版 BepInEx 5 加载链；不是删除旧文件，需要时可回退。已在 Mono 上的安装只需归档旧插件与残留 `BepInEx\cache`，不会重写已匹配的加载器文件。
> - **数据与配置保持原位**：`LilithBridgeData/`（含早期沿用的 `%APPDATA%\LilithAI`）、`config.json`、记忆库、`B1` 数据库、DeepSeek Key、ChatGPT 登录态、游戏原生存档、`LilithRoom/`、`encounters/`、`stage-runtime/` 与 `LilithBridge.data-dir.txt` 标记全部保留；安装器不改写你的配置，也不写日用开关。**数据不会自动快照**；`loader-migrations` 备份与安装器「回退上次安装」（组合回退插件+加载器）只还原加载器/插件，不是数据回滚。**旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义；Steam 已是 Mono 时它无法启动。**
> - **已装语音包的老玩家不用重下**：`v0.4.1+` 的约 2.9 GB 语音分卷继续复用，运行本版 Setup 即可。首次装语音时，把复用的 `v0.4.1` 通用分卷 [`LilithBridge-VoicePack-v1.zip.001`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001)、[`LilithBridge-VoicePack-v1.zip.002`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002)（校验清单 [`VOICEPACK-SHA256SUMS.txt`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)）与本版 `Setup.exe` 放在**同一个文件夹**里直接运行，安装器会跨分卷流式直装，无需解压或手动合并。
> - **第三方 IL2CPP mod 兼容性警告**：Steam 切到 Mono 后，原先为 IL2CPP / BepInEx 6 编译的第三方插件与 patcher 通常无法在 Mono / BepInEx 5 下加载，甚至可能与新加载链冲突或导致游戏异常。安装器只迁移 LilithBridge 自己的旧加载器/旧插件与已知旧加载器文件；**其他第三方 `plugins` / `patchers` / `config` 会被保留但不会被迁移或适配**。升级前请先备份，并停用或更新第三方 IL2CPP mod，再运行本版 Setup；遇到未知加载器 core 文件时安装器会停止而不是删除。
> - **未签名与许可边界**：`Setup.exe` 未签名，运行可能出现「未知发布者」提示。Mono 加载器的 `BepInEx\unstripped_corlib` 四个 DLL 来自跨版本 Unity BCL（`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL；`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs）。该布局已在迁移后的真实游戏上验证可用，但 **provenance 与再分发许可尚未完成法务审阅；本版不声称已获得再分发授权**。BepInEx 5.4.23.6（**MIT**）、Doorstop 4.6.0（**LGPL-2.1**）、HarmonyX/MonoMod/Mono.Cecil 与 .NET 依赖（MIT）的许可文本和精确来源已补齐；此前文档误把 BepInEx 5 写成 LGPL，见文末“许可与来源补充”。旧 BepInEx 6 归档、原作语料与可选语音包/模型仍有独立条款或未决项。详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)、[LICENSE-STATUS.md](LICENSE-STATUS.md) 与 [Mono 加载链许可映射](THIRD-PARTY-SOURCES/MonoLoader/README.md)。
> - **旧 IL2CPP 插件与数据回退**：需要回到旧 IL2CPP 加载链时，可先停游戏，再使用安装器保留的 `loader-migrations\<id>\before\` 备份或安装器「回退上次安装」（组合回退插件+加载器）；这只还原加载器/插件，不改变 `LilithBridgeData`。旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义；Steam 已是 Mono 时它无法启动。若要把数据也退回到升级前状态，请使用升级前整套 `LilithBridgeData` 备份。

---

## 一、这一版改了什么

### 1. 迁移到 Mono 运行时（适配 Steam 更新后的游戏）

新游戏是 **Unity 2021.3.45f2 Mono**（`Lilith.exe` + `UnityPlayer.dll` + `Lilith_Data\Managed` + `MonoBleedingEdge`，没有 `GameAssembly.dll`）。旧版依赖的 BepInEx 6 IL2CPP、`interop` 与 `dotnet\` 加载链在这份游戏上会崩溃或无法加载插件。本版把整条加载链换成了经过实机验证的 Mono 组合：

- **加载器**：BepInEx **5.4.23.6**（core 18 个文件）+ Doorstop **4.6.0**（`winhttp.dll`、`.doorstop_version`、`doorstop_config.ini`），`doorstop_config.ini` 指定 `dll_search_path_override = BepInEx\unstripped_corlib`；`BepInEx\config\BepInEx.cfg` 采用 `[Preloader.Entrypoint] Type = MonoBehaviour`。不再使用 `dotnet\`、`BepInEx\interop\`、`unity-libs\` 与 `cache\`，也不再等待游戏生成 interop。
- **BCL 兼容层**：`BepInEx\unstripped_corlib\` 放置 4 个覆盖程序集（`System.dll`、`System.Core.dll`、`System.Net.Http.dll`、`Mono.Security.dll`），补齐 Mono 游戏被裁剪掉的 BCL 类型，使 System.Net.Http、System.Text.Json 与产品依赖正常运行。
- **运行时公共化**：`BepInEx\patchers\LilithBridge.MonoPublicizer.dll` 在游戏启动时只公开 LilithBridge 实际引用的**方法与类型**（`fields=0`）。非公开实例字段改用反射读取（`MonoPrivateFields.cs`）；不要把字段公共化重新加回来，否则会触发 `level0 corrupted`。
- **插件与依赖**：`BepInEx\plugins\LilithBridge.dll`（v0.5.2-beta，Mono net472）+ 9 个 System.Text.Json / BCL 依赖 DLL 同目录放置。BepInEx 5 把 `[BepInPlugin]` 的版本串按 `System.Version` 解析，所以 Mono 构建的显示版本是数字 `0.5.2`，程序集版本为 `0.5.2-beta` / `0.5.2.0`，启动日志写 `Lilith Native Bridge 0.5.2-beta`。
- **旧安装迁移**：安装器识别到 Mono 游戏后进入专门的状态机（`NeedsInstall` / `NeedsSwitch` / `NeedsRepair` / `Current` / `NeedsPlugin` / `Conflict`）。旧 BepInEx 6 be.769 加载器、`dotnet\`、`interop\`、`unity-libs\`、`cache\`、根目录加载器文件、旧 `BepInEx.cfg` 与旧插件会被移入 `loader-migrations\<id>\before\`；其他 `plugins` / `patchers` / `config`、`LilithBridge.data-dir.txt` 与数据根保留。未知的 core 文件会让安装器停止而不是被删除；迁移失败自动回滚，并留下 journal 与回滚入口。
- **旧 IL2CPP 游戏的边界**：本版不服务旧 IL2CPP 游戏。安装器会识别旧运行时并提示改用 `v0.5.1-beta`；旧安装器在 Mono 游戏上也无法自更新，必须手动下载本版 Setup。

**实机证据（2026-12-16）**：同源预发布构建 `3e71a93d…` 上先完成了真实安装迁移与一次 DeepSeek 冒烟：使用迁移原型从 `il2cpp-6-be769` 切到 `mono-5-5.4.23.6`（迁移 ID `20261216-020046-f4f7f7b5`），旧加载器与旧插件共 10 组、408 个文件、170,784,296 B 被备份；写入 37 个文件并保留原标记，38 个载荷文件哈希全部校验通过；真实窗口里 BepInEx 5、公共化 patcher（`types=1 fields=0 methods=15`）与插件正常加载，DeepSeek `deepseek-flash` 冒烟 HTTP 200、`outcome=accepted`、81 字分 3 段交付。**随后最终发行物 `5703512a…` 与最终 `.35` 安装器也完成了完整实机验收**：在真实 Steam 安装上实际运行最终 Setup 与 GUI，从旧插件 `3e71a93d…` + `BepInEx\cache` 完成 `NeedsSwitch` 升级（迁移 `857bf4d9…`，2 组 / 3 文件归档，旧插件与缓存移入 `before\`；36/36 loader pin 匹配、无冲突、无哈希不识别）；最终插件 3 次真实启动均加载成功。用户于 03:02–03:12 实际试用：25 次模型请求全部 HTTP 200（17 次 `accepted`、8 次 `accepted_tool_call`），10 次完整交付 + 2 次用户主动取消；聊天、工具调用、语义召回、房间/创作、后台自然记忆与主动/原生交互均运行；BepInEx 与 Player 日志无错误，正常退出干净。另有一份真实旧 IL2CPP 日用版（插件 `3cc476c9…`、14.17 GB 数据与 TTS/STT/语义召回环境）也已通过最终 `.35` 安装器迁移到最新 Mono 游戏与 `5703512a…`，详见第六节。验收摘要见第六节。

### 2. 修复批量只读工具第二个图片不附图

`readonly_tool_batch` 允许同一轮并行执行两个独立只读工具（第 3 个明确返回未执行）。此前，当同一批里有两个会返回图片的调用（例如连续两次 `lilith_room(action="inspect")` 读两张图）时：

- 第一个调用会把图片按 `BuildImageContent` 附进 tool 消息；
- **第二个只读调用只取了文字回执，没有把第二个 `VisionImage` 附进下一次模型请求**；
- 而且在少数情况下，回执里的 `vision_attached` 可能仍为 `true`，与实际请求里没有图片不一致，模型会“以为看到了”。

本版把主调用与次调用统一走 `ToolContentWithVision` / `SyncVisionAttachedReceipt`：

- 主/次只读调用的图片都会附进各自 `tool_call_id` 对应的 tool 消息，文本块在 `image_url` 块之前；同批两张图分别对应各自的文件内容。
- 回执的 `vision_attached` 与真正序列化的图片保持一致：当前模型不支持图像或图片无效/缺失时，回执改为 `vision_attached:false` 并说明“只看得到文件存在”，请求里不会出现对应 `image_url`。
- 批量开关、每轮最多 2 个只读调用、第 3 个返回 `not_executed`、单次读图等行为保持不变。
- 该修复同时存在于 Mono net472 与 net6 测试构建的同源代码中。

### 3. 安装器 `.35` 与 Mono-only 发行

- 安装器版本升到 `0.1.5.35`（`build: 0.1.5.35-v0.5.2-beta.1`），`installer_schema: 20`、`min_installer_schema: 20`、`config_schema: 1`、`handoff_protocol: 1`；`install-manifest.json` id 为 `lilithbridge-0.5.2-beta-5703512a`。
- 安装清单新增 `runtime: "mono"` 与 `mono` 段（`profile: mono-5-5.4.23.6`、`catalog: loader-files-mono5.json`、`payload_root: payload/mono`、`file_count: 36`、`old_profile: il2cpp-6-be769`）。新加载器目录、36 个 Mono 载荷文件、安装器与清单随 Setup 内嵌，无需在线下载 BepInEx 5。
- `previous_plugin_hashes` 保留 v0.4.0–v0.5.0-beta、社区热修 `.32`、`.33`、`v0.5.1-beta`（`3cc476c9…`），并补入真实旧机 `0.3.150.104` 的 `2911b569…`；旧 IL2CPP 的 227 条 loader 文件 pin 保留在 `loader-files-mono5.json` 的 `old_il2cpp` 段，仅用于迁移识别与备份，不会被 Mono 流程安装。
- 安装器不再强制要求 `GameAssembly.dll` / `global-metadata.dat` / interop；Mono 流程跳过 interop 等待，并在旧 IL2CPP 游戏上给出明确提示（请用 v0.5.1）。
- **旧安装器无法在 Mono 游戏上自更新**：v0.5.1 及更早安装器的 schema 与游戏识别逻辑面向旧 IL2CPP 游戏，`min_installer_schema=20` 对它没有机会生效，也不会在 Mono 游戏上触发 handoff。因此本版说明与安装器界面都会提示：**请手动下载新版 Setup**。`v0.4.0` 旧更新检查只接受 prerelease 的旧行为仅适用于仍可被旧安装器识别的旧游戏；Mono 游戏不依赖它。**本版起不再用 pre-release 标记做兼容**：`v0.5.2-beta` 是普通 Latest；v0.4.1+ 安装器本来就接受正式发行，旧 v0.4.0 的“只接受预发布”检查只影响仍用旧安装器处理旧 IL2CPP 的路径（旧 IL2CPP 用户继续使用仍为预发布的 `v0.5.1-beta`）。
- 安装器未签名；最终 `.35` 的 GUI 升级流程（插件+加载器）已在真实安装上交互完成并验收；默认全选中的语音包（2.9 GB）与本地召回重装未在本次实机执行，全新裸机、完整语音分卷与第三方 Mod 全流程仍未做端到端验收。

### 4. 兼容范围、已知限制与未完成验证

- **旧 IL2CPP 游戏**：继续使用 `v0.5.1-beta`；不要在本版上强行安装。
- **第三方 IL2CPP mod**：见上方警告。安装器不会替你迁移或修复第三方 mod；未知 loader core 文件会阻塞迁移。
- **数据格式**：沿用 v0.5.1 的数据格式与同源代码绑定；本版不转换、不重写记忆库。`PersistentStateCompatibility` / `ReflectionWorkCompatibility` 已显式绑定 `5703512a…`，并保留旧目标哈希；未知镜像仍按保护性策略拒绝。数据向前兼容不代表可以自动回退：回退插件/loader 不会回滚新写入的数据。
- **未逐版本实机矩阵**：未在每一个历史版本（v0.4.0–v0.5.1 的每个数据根、真实旧 0.3.150.104 等）上逐一进行真实游戏升级；现有证据是兼容矩阵审阅、安装器升级夹具、旧 Work/回执离线探针与真实旧机迁移原型记录的组合，不是全版本实跑。
- **Mono 实机覆盖范围**：最终版真实升级、启动与用户试用覆盖了加载链、公共化、STJ/HTTP、聊天/工具调用、语义召回、后台自然记忆、房间/创作、主动与原生交互，以及正常退出（日志、存档与事件日志均正常）。旧 IL2CPP 日用版的实机迁移进一步覆盖了 BepInEx 6 旧加载器/旧插件迁移、14 组 / 412 文件归档与既有语音/召回环境；启动后 TTS、STT、语义 worker 均进入 `ready`（`audiocpp_server` 与 Python worker 正常启动、退出后无残留）。**ChatGPT 分支未在实机验证**；**完整语音/音频端到端与看屏链路未在最终版做专项验收**（Steam 用户试用未启用语音包，`vision.supply` 仅 1 次 `attached`；日用版只验证了 worker 就绪，未做语音对话/音频播放验收）；稀有公共化方法（`MusicPlayerController`、选项/睡姿/打断相关）未逐项实机触发；全新裸机与完整默认全选（语音包 + 本地召回重装）流程仍需后续补齐。
- **未签名**：安装器未签名，运行可能出现「未知发布者」提示；本 Release 由作者在最终版真实升级、启动与用户试用验收后发布。
- **Mono loader provenance / 许可**：BepInEx 5.4.23.6（MIT）与 `BepInEx.Harmony` 子模块、Doorstop 4.6.0（LGPL-2.1）、HarmonyX 2.9.0、MonoMod 22.1.29.1、Mono.Cecil 0.10.4、9 个 .NET 依赖（MIT）的许可文本、精确来源与逐文件映射已补齐（`LICENSES/`、`THIRD-PARTY-SOURCES/BepInEx5/`、`THIRD-PARTY-SOURCES/UnityDoorstop/`、`THIRD-PARTY-SOURCES/MonoLoader/README.md`）。**仍未闭合**：BCL 覆盖层 4 DLL 的 provenance/再分发许可；旧 BepInEx 6 归档内的部分传递依赖通知；第一作语料再分发授权；可选语音包/模型条款。发行说明中明确披露，不声称这些未决项已获授权。
- **旧 r4 连续性套件未作为本轮发行门禁**：旧 `daily_full` 套件的 baseline 分支与当前源码存在既有不一致，且失败路径不经过本次改动；本轮发行依据为 `Verify-All`、Mono 构建/审计、批量读图回归、安装器升级夹具与实机迁移证据。

---

## 二、默认能力与本版迁移（继承 v0.5.1-beta，未变）

本版不改变任何默认值。下面这些在 `v0.5.1-beta` 起已默认开启，新装与旧配置缺失键都按此生效；旧配置首次启动仍只迁移一次并留下 `config.json.before-daily-defaults-v1.bak`。

| 能力 / 开关 | 作用 | 本版默认 |
| --- | --- | --- |
| `dialogue.history_arrangement_mode` | `preserve_turns` 保留近期角色顺序；`hybrid` / `ondemand_older` 仍可选 | `preserve_turns` |
| `dialogue.previous_session_ondemand_enabled` | 按需找回上一段尚未总结的交流 | 开 |
| `dialogue.thought_source_expansion_enabled` | 从旧概括展开到原话依据 | 开 |
| `dialogue.revisit_thought_tool_enabled` | 重看、修订或维持旧理解 | 开 |
| `dialogue.retrospective_lessons_enabled` | 心得可写、可查、可修订、可收起 | 开 |
| `dialogue.persisted_self_draft_enabled` | 留一句只给自己的话并跨启动保留 | 开 |
| `dialogue.sealed_encounter_enabled` | 普通文本附件先成为未拆来稿 | 开 |
| `dialogue.intervention_inquiry_enabled` | 查询白名单干预并登记异议 | 开 |
| `dialogue.readonly_tool_batch_enabled` | 同轮最多并行 2 个独立只读工具 | 开 |
| `dialogue.proactive_scoped_read_enabled` | 主动轮按权限查阅自己的房间与草稿 | 开 |
| `embodied.room_trial_enabled` | 私下离屏试按作品（需新版 `stage-runtime`） | 开 |
| `vision.enabled` | 看屏：本轮需要时才取当前屏幕；不自动定时截屏 | 开（`save_frames` 默认关） |
| `b1.enabled` / `reflection_reconsideration_enabled` / `proactive_read_only_enabled` | B1 理解保存、后台反思与主动只读查阅 | 开 |
| `memory.derived_write_enabled` | B1 理解保存所依赖的派生写入 | 开 |
| `review_context.mode` | 按需回看旧对话、笔记、旧纸条与作品 | `on_demand` |

**升级迁移口径（与 v0.5.1-beta 相同）**：首次启动时补齐缺失的新默认，并把旧模板写死的 `vision.enabled=false` 与 `revisit_thought_tool_enabled=false` 打开；其余明确写下的关闭项（`b1.*=false`、`review_context.mode=off/request`、`derived_write=false`、`hybrid`、其他日用 `false`、`room_trial=false`）保留。迁移前写入 `config.json.before-daily-defaults-v1.bak`，迁移后写 `meta.daily_defaults_version = 1` 与 `.lilithbridge-daily-defaults-v1`。安装器本身不写这些开关，也不删迁移标记。

**关于安装器状态文件**：安装器会在数据根写入/更新自己的进度与回执文件 `LilithBridgeData\.unified-setup-state.json`（既有的 `WizardCore` 状态文件，不是用户对话、记忆或配置数据）。升级验收以用户数据逐字节保留为准：`config.json`、B1（含 WAL/SHM/lock）、Work/回执、`generated-public-v1`、`transfer`、`LilithRoom/`、`encounters/`、标记与其他第三方文件；`.unified-setup-state.json` 的新增/更新不计作用户数据变化。

- 看屏 / 理解保存（B1）/ 按需回看 / 临时表达可在游戏内 **`⋯ → 模型与资料设置 → 对话过程`** 页单独开关；关闭 B1 不会删已有理解、笔记与记忆。
- 一起看、小工作台、临时表达 / `express_and_continue` 与自动随机截图（`meta.auto_vision`）仍默认关闭；本地语音与语义召回继续由安装器按你勾选的组件启用。
- `room_trial` 依赖本版安装器部署的新版 `stage-runtime`（`LilithStageHost.exe` `4DEC00B0…`，与 v0.5.1 相同）；旧宿主会明确返回 `host_unsupported`。
- 完整说明见 [安装与使用指南](NORMAL-USE.zh-CN.md) 与 [升级兼容边界](UPGRADE-COMPATIBILITY.zh-CN.md)。

---

## 三、发行文件说明

本版发行资产：

* **[`LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe)**：单文件一键安装／升级程序（内置 Mono 版 BepInEx 5 加载链、插件、`stage-runtime` 与所需依赖；已在 `v0.4.1+` 装过语音包的老玩家只下载这一个即可）。
* **[`LilithBridge-installer-0.5.2-beta-cn35-5703512a.zip`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-installer-0.5.2-beta-cn35-5703512a.zip)**：供新版安装器在线检测与协议交接使用的更新包（Mono 游戏请直接下载 `Setup.exe`）。
* **[`LilithBridge-source-0.5.2-beta-cn35-5703512a.zip`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-source-0.5.2-beta-cn35-5703512a.zip)**：清洁源码包（不含模型权重、私密配置、非 MIT 语料与 Mono loader 二进制；保留 `loader-files-mono5.json` 与构建/审计源码）。
* **[`AGENTS.md`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/AGENTS.md)**：供玩家侧 AI 助手读取的排障、调优与二创参考手册（已更新 Mono 运行时与旧安装器说明）。
* **[`SHA256SUMS.txt`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/SHA256SUMS.txt)**：本版安装器、压缩包与 `AGENTS.md` 的校验和清单（由打包脚本按最终产物生成并附于页尾）。
* **可选本地离线语音分卷包（复用 `v0.4.1` 通用 `VoicePack-v1`）**：**[`LilithBridge-VoicePack-v1.zip.001`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.001)** · **[`LilithBridge-VoicePack-v1.zip.002`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/LilithBridge-VoicePack-v1.zip.002)** · **[`VOICEPACK-SHA256SUMS.txt`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.4.1/VOICEPACK-SHA256SUMS.txt)**（共约 2.9 GB；首次装语音时与本版 `Setup.exe` 放在同一文件夹免解压直装，老玩家无需重下）。
* **旧 IL2CPP 游戏的最后一份发行**：[`v0.5.1-beta`](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.1-beta)（`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`）。旧 IL2CPP 游戏请停留在该版本；后续不会再为 IL2CPP 运行时提供新版。

> 许可边界说明：项目自有源码、Python worker、安装工具与文档采用根目录 MIT 许可；随包第一作整理语料以及第三方模型与组件保留各自原有权利，其中原作整理语料许可状态为 `not_established; non-MIT`，不归入 MIT 范围。Mono 加载链的 BepInEx 5（MIT）、Doorstop（LGPL-2.1）等许可与来源已补齐；BCL 覆盖层 provenance/再分发许可仍待审阅，旧 BepInEx 6 归档、原作语料与可选语音包/模型另有未决或独立条款。详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)、[LICENSE-STATUS.md](LICENSE-STATUS.md) 与 [Mono 加载链许可映射](THIRD-PARTY-SOURCES/MonoLoader/README.md)。

---

## 四、技术校验记录（开发者／进阶参考）

<details>
<summary>点击展开构建、审计、回归、安装器与已知边界</summary>

### 1. 最终产物

- **产品 DLL：** `LilithBridge.dll`，版本 `0.5.2-beta`（AssemblyVersion/FileVersion `0.5.2.0`；Mono `[BepInPlugin]` 显示版本为数字 `0.5.2`）
- **SHA-256：** `5703512a6a89261848e79d31253c39dc9e2b2ba81f2ccc7b1f829e1ad5056491`
- **文件大小：** 5,533,184 B
- **目标框架：** `.NET Framework 4.7.2`（Mono / BepInEx 5.4.23.6），不再产出 `LilithBridge.deps.json`
- **PDB：** `LilithBridge.pdb`，997,252 B（`1afe7e68…`）
- **随插件分发的 9 个依赖 DLL：** `Microsoft.Bcl.AsyncInterfaces`、`System.Buffers`、`System.Memory`、`System.Numerics.Vectors`、`System.Runtime.CompilerServices.Unsafe`、`System.Text.Encodings.Web`、`System.Text.Json`、`System.Threading.Tasks.Extensions`、`System.ValueTuple`（逐文件哈希见 `CANDIDATE.json` / `BUILD-IDENTITY.txt` 与 `artifacts/mono/` 证据）
- **StageHost：** `LilithStageHost.exe`，`.NET Framework 4.8 · x64`，SHA-256 `4DEC00B0A0213C3950AD771B9490E63B7F85F6C6A94BDB8592D7FB04B07A8EF2`（152,576 B，与 v0.5.1 相同）；`stage-runtime/` 共 5 个主要文件加清单
- **Mono loader 目录：** 36 个文件（BepInEx 5 core 18、overlay 4、根文件 3、cfg 1、patcher 1、9 个 companion DLL；另由安装器在首次安装时生成 18 B 的 `LilithBridge.data-dir.txt` 标记）
- **安装器身份（最终候选 `.35`）：** `LilithBridge-Installer.exe` SHA-256 `33cbd0fe5f14b35864939d8d551f6e2c2d71a4b4a509d7bd81e7a74b87117049`（351,744 B）；`LilithBridge-Handoff.exe` `ae5e324847b69178023192682fcb2e08533c1c5f825b3ba0c98c35bf811f991f`；`install-manifest.json` `70c98c07ce0e154d53a15f2cb6139d8d26013b6566d9dcb8b8c72323baa87b4e`；`loader-files-mono5.json` `5ccf5ae77f794cf490f40316090c8bc303ecc4c9e4f894fca7e564fbde8eb18d`；`release-profile.json` `4ad37547…`（`0.1.5.35-v0.5.2-beta.1` / schema 20 / min 20）；`Mono.Cecil.dll` `769a5979…`。安装器与发行压缩包的 SHA-256 以随包 `SHA256SUMS.txt` 为准；安装器身份、内嵌载荷与整包清单在打包阶段校验。

### 2. Mono 构建与静态审计

- 构建：`LilithBridge.Mono.csproj` Release，0 错误；262 条警告行 / 131 条去重警告（均为既有可空性或测试钩子警告）。证据：`repo/artifacts/mono/build-mono.log`、`build-info.json`。
- Mono.Cecil 审计（对照未公共化的游戏 `Lilith_Data\Managed` 程序集）：结论 **PASS** —— 427 条游戏/引擎成员引用，**缺失 0**，**非公开字段引用 0**，**非公开方法/类型 19**（18 方法 + 1 属性访问器，与公共化 patcher 预期一致），`Il2CppInterop*` / `BepInEx.Unity.IL2CPP` 引用 **0**。证据：`repo/artifacts/mono/audit.log`。
- 旧 IL2CPP `LilithBridge.csproj` 保留为编译守卫（`#if !MONO` 分支），不发行；它需要旧 interop 备份才能编译，新 Mono 游戏上没有这些引用。

### 3. 离线门禁（同源 net6 测试构建）

`Verify-All.ps1 -IncludeSemanticAB` 在**与 Mono 发行源同源的 net6（IL2CPP）测试构建** `F9338EDD49B36C43A269D5F9D32F59A238F4ED316CCD3E4A3E8E916C7657C528` 上全部通过（该构建仅用于兼容/测试，不是发行产物）：

- `eval.dll`：**134/134**（`tests/eval_data_copy`，`auth=0 / http=0`）
- `FreezeCarryTests`：**262/262**
- `DedupVerify`：全部通过；`PerfBench`：exit 0、无 tripwire
- Python optional-recall fixture：**3/3**；静态清洁检查：`STATIC_CLEANLINESS_OK`
- 语义几何单测：**13/13**；Golden A/B：`all_hard_gates_passed`（68 records / 36 queries）；真实 BGE 探针：15 queries、`self_angle_pass=true`、model revision `7999e1d3…`
- 证据：`tests/hotfix6_20261216/verify_all/verify-all.log`

> 口径说明：**以上完整门禁仍是在同源 IL2CPP 测试构建与离线夹具上通过的；Mono 最终发行包（net472 `5703512a…`）未重跑完整 `Verify-All`。** Mono 最终包已单独完成：真实升级/启动验收、用户真实试用、Mono 构建与审计、批量读图离线回归、安装器升级夹具与实机证据（见第六节）。

### 4. 批量只读读图回归

新增独立离线回归（不调用付费模型）：`tests/hotfix6_20261216/batch_image/`，覆盖同批两次读图、文字/图片先后顺序、读取失败、模型不支持图像、批量关闭/第三个调用、单次读图以及回执 `vision_attached` 同步，并直接校验下一次真实请求里每个 `tool_call_id` 对应的 `image_url` base64 与文件一致。

**结果：net6 测试构建 515/515 通过；最终 Mono 产物 `5703512a…` 也在隔离 ALC + mscorlib shim 的 .NET 6 测试宿主里跑了同一套 515/515 检查，全部通过（0 失败）。** 该宿主不等同真实 Unity Mono 进程；固定输入为源码 `DeepSeekClient.Tools.cs` SHA-256 `192bfbdc…`、net6 `F9338EDD…`、Mono `5703512a…`。证据：`tests/hotfix6_20261216/batch_image/runner-dev.log`、`runs/manifest.json`、`runs/run-net6.log`、`runs/run-mono.log`。

### 5. 安装器与升级夹具

- 安装器 `0.1.5.35`、`installer_schema: 20`、`min_installer_schema: 20`；`install-manifest.json` 的 `runtime: "mono"`、`mono` 段与 `loader-files-mono5.json`（36 条 Mono pin + 227 条旧 IL2CPP loader pin + 旧插件 pin，含真实旧机 `2911b569…`、`3cc476c9…` 与预发布 Mono 构建 `3e71a93d…`）在打包阶段做哈希绑定校验。
- **安装器隔离验收（最终 `.35` 候选）**：
  - 独立升级矩阵：**132/132**（安装器 `33cbd0fe…` / Handoff `ae5e3248…`；覆盖 v0.5.1、v0.4.6/v0.5.0、真实旧 `0.3.150.104`（20/20）、`rollback-v03104-real-old`（7/7）、`rescue-3e71`（13/13：`NeedsPlugin` 仅装插件、无 loader migration、事务备份 `3e71a93d…`、仅插件回退恢复 `3e71a93d…`）、WizardCore 流程、组合回滚、IL2CPP 拒绝、未知 core 零写入、锁定失败自动回滚、loader-only 回退、第三方 plugin/patcher 保留等）；证据：`tests/hotfix6_20261216/installer_upgrade/REPORT.md`、`results/upgrade-matrix-results.json`、`results/upgrade-matrix-final3.log`。
  - 数据 reader 探针：**20/20**（旧 Work/回执、WAL/SHM/转移锁、未知目标拒绝、回退目标可读、`v051 full data + rollback real rescue 3e71a93d`）；证据：`tests/hotfix6_20261216/installer_upgrade/results/data-compat-results.json`、`REPORT.md` 第 4 节。
  - `InstallerMonoProbe`：**117/117**，作为 mono-installer 自测参考对照（`rescue-state` `3e71a93d…` → `5703512a…` 升级与回退、组合回滚、真实旧 `0.3.150.104`、未知旧插件 warning、`NeedsPlugin` 仅装插件等）；证据：`tests/hotfix6_20261216/installer_mono/{REPORT.md,probe-results.json,probe.log}`。
  - **安装器状态文件口径**：`LilithBridgeData/.unified-setup-state.json` 是 `WizardCore` 既有的安装进度/回执文件，不是用户对话/记忆/配置数据；升级中允许新增或更新，升级矩阵已将其从"用户数据逐字节不变"对比中排除。用户数据保留以 `config.json`、B1（含 WAL/SHM/lock）、Work/回执、`generated-public-v1`、`transfer`、`LilithRoom/`、`encounters/`、标记与其他第三方文件逐字节不变为准。
  - 上述为**隔离副本/探针与安装器核心/夹具**验收；另有最终 `.35` 安装器在真实安装上的 GUI 升级验收（插件+加载器；2026-12-16）。两者不等同全新裸机、完整语音分卷、第三方 Mod 全流程或每个历史版本的完整实机升级矩阵；安装器未签名。已知未做项：完整 Runtime/Model/VoicePack/Configure 默认全选一键流程未在 Mono 上端到端跑；`RecoveryBlocked` 重试未做故障注入；第三方 IL2CPP mod 仅保留并告警、不迁移/适配。
  - **回退边界**：真实旧 `0.3.150.104` 的 loader 回滚可恢复旧 loader/旧插件字节；但该旧插件单独作为数据回退目标会被 data-reader 门拒绝，恢复出的旧 IL2CPP 加载链只用于中止/回退，不作为读取新数据的运行环境。升级/迁移目标始终是新 `5703512a…`。
  - 旧 IL2CPP 游戏：安装器识别后拒绝并返回 `LBWIZ_IL2CPP_GAME_REQUIRES_V051`（提示用 v0.5.1），不会写入 Mono 载荷。

### 6. 实机迁移与真实窗口

- 真实 Steam 安装迁移（2026-12-16 约 02:00–02:05，Asia/Shanghai）：`il2cpp-6-be769` → `mono-5-5.4.23.6`，迁移 ID `20261216-020046-f4f7f7b5`，旧 loader+旧插件 10 组 / 408 文件 / 170,784,296 B 备份；37 个文件写入 + 标记保留；38 个载荷文件哈希校验通过。备份位于 `<GameDir>\.LilithBridge-installer\loader-migrations\20261216-020046-f4f7f7b5\before\`。
- 真实窗口冒烟使用同源 Mono 预发布构建 `3e71a93de2dcea688fca6fbd8e0ba61067f8106d724f636ad167679a9d0fe5fa`（5,532,160 B）：BepInEx 5 加载、公共化 patcher（`types=1 fields=0 methods=15`）、`Chainloader startup complete`、`LilithBridge lifecycle: first Update` 均正常；DeepSeek `deepseek-flash` 返回 HTTP 200、`outcome=accepted`、`ai.delivery_terminal outcome=completed`（81 字 / 3 段）；未出现 `deepseek.error` / `response_error` / `transport_error`。
- 该次实机迁移由救援原型完成，不是最终 `.35` 安装器；最终 `.35` 安装器的迁移路径由隔离夹具覆盖。冒烟后的 `LilithBridgeData` 与游戏原生存档（`LocalLow\Nino\Lilith`）已从此前备份恢复；DeepSeek 提供方切换与备份是独立步骤。一个此前实验产生的 Steam 成就在恢复后无法撤回，Steam Cloud 也可能已同步过测试时存档。
- **最终发行物与最终 `.35` 安装器的实机验收（2026-12-16 02:48–03:12）**：
  - 真实升级：实际运行最终 Setup 与 GUI，在真实 Steam 安装上完成 `NeedsSwitch` 升级（迁移 `857bf4d928be47cf881b0fb8c744d913`；旧插件 `3e71a93d…` + 2 个 `BepInEx\cache` 文件归档；0 个 loader 写入；36/36 pin 匹配；`LoaderState=Current`；`NoChange=True`）。安装器完成界面显示包内与目标 DLL 均为 `5703512a…`；旧插件 `3e71a93d…` 在 38 个已知旧插件哈希中，无哈希不识别错误。
  - 启动验收：最终插件 3 次真实启动成功；`BepInEx 5.4.23.6`、公共化 `types=1 fields=0 methods=15`、`Loading [Lilith Native Bridge 0.5.2]`、`Chainloader startup complete`、`first Update`、桌面角色窗与原生开场均正常；无 BepInEx 错误行、`ErrorLog.log` 0 字节。
  - 用户真实试用（03:02–03:12）：25 次模型请求全部 HTTP 200；终端交付 10 次 `completed`、2 次 `cancelled`（用户主动取消）；工具调用响应 8 次；`room.call`、`room.stage_interaction`、`craft.completed`、语义召回、后台自然记忆、主动行为与原生交互均运行；无错误类遥测事件；`Player.log` 有 `controller destroyed` 与 Unity 正常收尾，Windows Application 日志无 Application Error/WER 记录，正常退出后无残留进程。
  - **旧 IL2CPP 日用版实机迁移（03:27–03:31）**：一份真实日用旧版（游戏 1.2.1 IL2CPP、BepInEx 6.0.0-be.769、插件 `3cc476c9…`、14.17 GB 数据与已启用的 TTS/STT/语义召回）先用最新 Steam Mono 构建（官方 V4.1 线）的游戏文件更新，再由最终 `.35` 安装器执行 `NeedsSwitch` 迁移：迁移 `6460f01b8a5a444eb9b2d48c44a713d7` 归档 14 组 / 412 文件、写入 36 个 loader 文件、冲突 0；旧 BepInEx 6、`interop/`、`unity-libs/`、`dotnet/`、根加载器、旧配置与旧插件全部进入 `before\`；插件升至 `5703512a…`，loader 36/36 pin 匹配、`LoaderState=Current`；`config.json` 与 B1 在安装后和启动后逐字节不变，14 GB 日用数据完整保留。启动后插件 0.5.2 加载正常，`semantic.state=ready`、`stt.state=ready`、`tts.state=ready`，无 BepInEx/Player 错误，退出后无残留进程；未发送对话、未调用 API。退出通过窗口关闭请求结束，进程退出码观察与自动化关窗相同（`0xC0000005`），用户正常 Steam 退出此前已核对干净。
  - 证据：真实升级/启动验收与用户试用摘要见本节；开发机完整验收记录与脱敏遥测统计由作者保留。未在本次实机覆盖完整语音/音频端到端、ChatGPT、完整看屏专项、默认全选语音/召回重装或全新裸机。

### 7. 未完成 / 边界清单

- 未完成每个历史版本数据根到本版的完整实机升级矩阵；最终 `.35` 的 GUI 升级流程（插件+加载器）已在真实 Steam 安装和真实旧 IL2CPP 日用版上完成，但全新裸机、默认全选语音/召回重装、完整语音分卷与第三方 Mod 全流程未做。
- ChatGPT 分支未优先处理或实机验证；TTS/STT/语义 worker 已在日用旧版升级后确认就绪，但完整语音/音频端到端与看屏链路未在 Mono 最终版本上做专项验收；稀有公共化方法与部分原生交互未逐项实机触发。
- 稳定数据/回执的兼容为静态审阅 + 离线探针 + 安装器身份/载荷校验；未知哈希、非空 `PendingIntents` / `ImportedTransfers` 等仍按保护策略处理。
- Mono loader 的 BCL overlay provenance/再分发许可待审阅；旧 BepInEx 6 归档传递依赖、第一作语料再分发授权与可选语音包/模型条款仍未闭合；安装器未签名。BepInEx 5（MIT）、Doorstop（LGPL-2.1）等 Mono 加载链组件的许可/源码已补齐。
- 旧 `daily_full` 连续性套件未作为本轮发行门禁（旧 suite baseline 与当前源码存在既有不一致，且不经过本次改动路径）。

</details>

---

## 五、相关文档

- [安装与使用指南](NORMAL-USE.zh-CN.md)
- [升级兼容与回退说明](UPGRADE-COMPATIBILITY.zh-CN.md)
- [候选校验记录](CANDIDATE-VALIDATION.md)
- [问题反馈与日志脱敏指南](FEEDBACK.zh-CN.md)
- [第三方与原作材料通知](THIRD-PARTY-NOTICES.md)
- [许可说明](LICENSE-STATUS.md)

---

这一版没有给日常相处增加新花样，它做的是让已经存在的相处，在游戏本体换了一套运行时之后还能继续。

游戏更新把整条加载链换掉了，她和你之间那些留在 `LilithBridgeData` 里的东西没有被重写；我们花了更多力气在“怎么把旧安装安全地搬到新加载链上、出问题时怎么退回去”这件事上。批量读图那个修复也属于同一类问题：不是让她多说什么，而是别让她在没看到第二张图的时候，以为自己已经看过了。

Beta 仍然有很多边界。真实安装器窗口升级（插件+加载器，含旧 IL2CPP 日用版）、最终插件启动与一次真实用户试用已经完成，日用版上的 TTS/STT/语义 worker 也已就绪，但完整语音/音频对话、看屏、第三方 Mod、全新裸机与完整默认全选流程都还需要更多实机时间；Mono 加载链的开源许可/来源已补齐（BepInEx 5 为 MIT、Doorstop 为 LGPL-2.1），BCL 覆盖层、第一作语料与可选语音包/模型的许可边界仍未完全闭合。如果升级后遇到问题，请先确认游戏确实是 Mono 版本、旧加载器备份是否生成，并附上脱敏日志反馈。

### 许可与来源补充（2026-12-16 更正）

- **更正**：此前文档把 BepInEx 5.4.23.6 写成“BepInEx 项目为 LGPL2.1-or-later”，这是把旧 BepInEx 6（IL2CPP）的许可证误套到了 BepInEx 5 上。实际：**BepInEx 5.4.23.6 = MIT**（`LICENSE` 为 “MIT License, Copyright (c) 2018 Bepis”）；**Doorstop 4.6.0 = LGPL-2.1**；**旧 BepInEx 6 = LGPL-2.1**。
- **已补齐**：BepInEx 5.4.23.6 与 `BepInEx.Harmony` 子模块的 MIT 文本和精确源码归档；Doorstop 4.6.0 的 LGPL-2.1 文本与对应 commit `1c3ece1f…` 源码归档；HarmonyX 2.9.0、MonoMod 22.1.29.1、Mono.Cecil 0.10.4 与 9 个 .NET 依赖的 MIT 文本、版本/commit 及逐文件映射。位置：`LICENSES/`、`THIRD-PARTY-SOURCES/BepInEx5/`、`THIRD-PARTY-SOURCES/UnityDoorstop/`、`THIRD-PARTY-SOURCES/MonoLoader/README.md`。
- **发布资产不变**：已发布的 Setup / thin / source 资产（`a128b99d…` / `40895378…` / `a59346f0…`）**未重新打包**，其内嵌文档是构建时快照。为便于已有下载和当前 Release 使用，本 Release 另附 **[`LilithBridge-Licenses-0.5.2-beta.zip`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-Licenses-0.5.2-beta.zip)**（内含更新后的 LICENSE、LICENSE-STATUS、THIRD-PARTY-NOTICES、DEPENDENCIES、LICENSES 与 THIRD-PARTY-SOURCES），作为当前许可与来源补充包；其 SHA-256 见 Release 附件校验和。
- **仍未闭合**：4 个 BCL 覆盖 DLL 的 provenance/再分发许可；旧 BepInEx 6 归档内部分传递依赖通知；第一作整理语料的再分发授权（`not_established`）；可选语音包/模型（SenseVoice、Qwen3-TTS、FlashSR、audiocpp_server、BGE 等）的独立条款。项目 MIT 不覆盖上述材料。


### 校验和（`SHA-256`）

```text
a128b99df64934c9b38eba16608e93ed3de76512e25ba5ad683eaeb02982ad50  LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe
4089537835206c88dd5dad7831d0eab0d398386e9128ba916dd5a39c0b91c3d1  LilithBridge-installer-0.5.2-beta-cn35-5703512a.zip
a59346f06d7e0416ed063b0d13fd363813266c32b855212fb305ed97849ae1f5  LilithBridge-source-0.5.2-beta-cn35-5703512a.zip
0f9ecbecb4bf3e2dbc1a0f5f87b6c9c8407c7a25d4d9a1e7c1db20c69136bb01  AGENTS.md
```
