# 安装、升级与回退兼容性说明（v0.5.4-beta Mono）

- `v0.5.4-beta` 的 `LilithBridge.dll`（Mono net472，8,316,928 B）SHA-256 为 `3f8c282c83c071dab2f641228b8291a385a343e7cf3af7889367e3577a6ea6ea`。
- 安装器 `0.1.5.37-v0.5.4-beta.1`，`installer_schema: 22` / `min_installer_schema: 22` / `config_schema: 1` / `handoff_protocol: 1`。安装清单 ID 为 `lilithbridge-0.5.4-beta-3f8c282c`，`runtime: "mono"`。发布文件校验值见随版 `SHA256SUMS.txt`。
- 安装前正常退出游戏与舞台，并备份 `LilithBridgeData/` 或实际使用的数据目录。加载器和插件的回退不恢复个人数据。

## 从 v0.5.3-beta 升级

1. 退出游戏、舞台和共用资料的程序。找到[实际资料目录](docs/TECHNICAL-NOTES.md#资料目录和存储)，在目录外备份整个文件夹，并另行备份原作存档。多份游戏共用资料时尤其需要先确认位置。
2. 直接用新版 Setup 更新，或从 `.36` 检查更新。[交接](docs/HANDOFF-PROTOCOL.md)可保留已保存的组件和第一作资料选择。未保存的密钥需要重新填写。语音包和本机检索组件没有换代。
3. **普通对话不再触发独立记忆提取。** 以前保存过的更正仍可读。要改一条记录，用[本地管理格式](NORMAL-USE.zh-CN.md#memory)，看状态栏。普通记忆、反思和提供方后台权限分别核对。
4. **降级前先看预检。** 新版可保存多份留话、合玩页的格子和重读历史。旧插件无法完整处理时，安装器会拒绝降级。请保留资料和安装记录，不要通过删字段或单换 DLL 强行退回。可以退回插件时，舞台仍可能停在新版。

若更新途中其他程序改了配置，向导会保留外部修改。此时插件可能已经写入。请先检查安装记录和插件版本，再选择继续或回退。

## 一、先分清你的游戏现在是哪一种

| 你的游戏目录 | 应使用的版本 | 说明 |
|---|---|---|
| 旧 IL2CPP（有 `GameAssembly.dll` 与 `Lilith_Data\il2cpp_data`） | **`v0.5.1-beta`**（`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`） | Steam 更新前继续使用 v0.5.1；本版安装器识别到旧运行时后会停止并提示，不会把 Mono 载荷装进去。 |
| Steam 更新后的 Mono（`Lilith_Data\Managed\Assembly-CSharp.dll`、`MonoBleedingEdge`，无 `GameAssembly.dll`） | **`v0.5.4-beta`** | 新装、从 `v0.5.3-beta` 或 `v0.5.2-beta` 更新及从旧 IL2CPP 安装切换，均可直接运行本版安装器。 |
| 不确定 / 目录不完整 | 先保留现状与备份 | 安装器会拒绝无法确认的宿主；不要手工覆盖加载器来强行安装。 |

从 [v0.5.4-beta 发布页](https://github.com/gtxpz2021/LilithBridge/releases/tag/v0.5.4-beta) 下载 `LilithBridge-Setup-0.5.4-beta-cn37-3f8c282c.exe`。v0.4–v0.5.1 安装器只识别 IL2CPP 游戏，在 Mono 游戏上无法通过「检查项目更新」交接，请手动下载。

**已经使用 v0.5.2-beta（.35，`5703512a…`）** 时，核对游戏位置后点更新即可。向导默认沿用原服务和已有组件开关，新增本地检索或语音时再展开「更多选项」。已有的 Mono 安装无需重做旧 IL2CPP 迁移。

## 二、从旧安装升级到 Mono（一次性迁移）

1. 保留 `LilithBridgeData/`、`BepInEx\config`、旧加载器与旧插件。先退出游戏和舞台，停用不兼容的第三方插件。
2. 运行本版安装器，核对游戏位置。向导根据加载器和插件文件的实际状态判断是否需要迁移。
3. **旧 IL2CPP 加载器与旧插件被移动到备份目录**（移动而非删除）：
   - 典型内容：`winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、`BepInEx\core`（BepInEx 6 be.769）、`BepInEx\interop`、`BepInEx\unity-libs`、`BepInEx\cache`、`dotnet\`、旧 `BepInEx\config\BepInEx.cfg`、旧插件 `BepInEx\plugins\LilithBridge.dll`；存在时还会备份根目录辅助文件（`baselib.dll` 与 BepInEx/DotNet 许可/通知文件）。
   - 备份位置：`<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`，并附迁移报告与 journal。
4. **写入 Mono 加载链**：BepInEx 5.4.23.6 core（18 文件）、Doorstop 4.6.0 根文件（3）、`BepInEx\unstripped_corlib` 4 个 BCL 覆盖 DLL、`BepInEx\config\BepInEx.cfg`、`BepInEx\patchers\LilithBridge.MonoPublicizer.dll`、`BepInEx\plugins\LilithBridge.dll`（`3f8c282c…`）与 9 个依赖 DLL。
5. **保留原数据与其他插件**。游戏存档、记忆、笔记、登录态和其他 `plugins` / `patchers` 留在原处。安装器按选择合并必要的配置项，见下文。
6. **冲突即停止**：未知的加载器 core/overlay 文件、无法确认的标记内容或无法确认的数据根会让安装器停止，而不是删除或覆盖；迁移失败自动回滚并留下 journal。
7. **不需要等 interop**：Mono 版一次性写齐加载器与覆盖层，不再要求玩家先启动游戏生成 `BepInEx\interop`；装好后正常启动游戏即可。若向导给出具体提示，按向导操作。

**旧插件识别**。`previous_plugin_hashes` 包含 v0.4.0–v0.5.0-beta、社区热修 `.32` / `.33`、`v0.5.1-beta`（`3cc476c9…`）、旧机 `0.3.150.104`（`2911b569…`）、预发布 Mono 构建 `3e71a93d…`、`v0.5.2-beta`（`5703512a…`）和 `v0.5.3-beta`（`c07095aa…`）。迁移会核对旧 IL2CPP be.769 加载器文件。可读且程序集名为 `LilithBridge` 的未知旧插件可备份迁移并提示警告。损坏或身份不符的文件、未知加载器 core 文件会被拒绝。

**第三方 IL2CPP mod 警告**：Steam 切成 Mono 后，原先面向 IL2CPP / BepInEx 6 的第三方插件与 patcher 通常不能在 BepInEx 5 下加载，也可能与新的加载器/公共化 patcher 冲突。安装器只迁移 LilithBridge 自己的旧加载器/插件与已知旧加载器文件；其他第三方文件保留但不会被迁移或适配。升级前请备份，停用或更新这些 mod，再运行 Setup；若安装器报告未知加载器文件，请先核对来源再继续，不要强行删除。

## 三、升级时配置会发生什么

1. **向导设置**。新装可进游戏后再配置服务，无需填写 Key。升级默认保留原服务与可选组件开关。启用检索、语音、作品资料或修改服务时，按选择合并相关字段。第一作资料的模型读取权限需明确授权。修改已有配置时会留下 `config.json.before-setup.*.bak` 备份。日用默认值的迁移由游戏内插件处理。
2. **新装的默认值**：10 个 `dialogue` 日用开关、`embodied.room_trial_enabled`、`vision.enabled`、`b1.enabled` / `reflection_reconsideration_enabled` / `proactive_read_only_enabled`、`memory.derived_write_enabled` 默认开启；`review_context.mode` 默认 `on_demand`。`vision.save_frames` 默认 `false`；`expression_yield_tool_enabled`、`shared_activity.enabled`、`workbench.enabled`、临时表达等实验项继续默认关闭。
3. **旧配置的一次性升级**：尚未迁移过的旧模板首次启动时，插件读取现有 `config.json`，先在同目录写入 `config.json.before-daily-defaults-v1.bak`，再执行一次升级：
   - 缺失的日用/B1/看屏/按需回看/理解保存键，按上述新默认补齐；
   - 旧版 `config.example.json` 曾经写死的 `vision.enabled=false` 与 `dialogue.revisit_thought_tool_enabled=false` 改为开启；
   - 其余明确写下的选择保留，包括 `b1.*=false`、`review_context.mode=off/request`、`memory.derived_write_enabled=false`、`history_arrangement_mode=hybrid/ondemand_older`、其他日用开关 `false`、`room_trial_enabled=false`；旧 `meta.review_context_mode` 在不存在 `review_context` 对象时继续生效；
   - 写入 `meta.daily_defaults_version = 1` 与 `.lilithbridge-daily-defaults-v1` 标记；之后再手动关掉看屏/B1/按需回看或任一日用开关，不会因为重启被重新打开。
4. **游戏内开关**：`⋯ → 模型与资料 → 对话过程` 有「看屏」「理解保存（B1）」「按需回看」三个按钮；「临时表达」仍在同一页。关闭 B1 只停用新的理解保存与读取，已有理解、笔记和记忆保留。
5. **推荐使用设置**：补齐旧配置缺失项并保留已有关闭项；不会替你打开看屏，也不会覆盖已有选择。

## 四、数据和反思兼容

1. **旧数据根**：`LilithBridgeData/`、旧版沿用的 `%APPDATA%\LilithAI`、`v4-b1-continuity-v2.sqlite3`、`v4-reflection-*.json`、`v4-relationship-readings.json`、`sessions/generated-public-v1` 与 `LilithRoom/`、`encounters/` 等保持原位；安装器不删除、不重写记忆库。旧数据根未建档时，安装器会先请你确认，而不是静默换目录。
   - 向导可能更新数据目录中的 `.unified-setup-state.json`。它只用于记录安装状态，不能代替用户数据备份。
2. **数据兼容性**。安装器按目标插件哈希检查记忆、反思工作和回执的读取能力。本版目标是 `3f8c282c…`。能识别旧插件用于迁移，并不保证该旧插件能读取升级后产生的所有数据。遇到未知目标或未完成的转移，请保留原文件与备份。
3. **未完成反思**　针对本版和上一版已识别的读取器，安装器检查反思窗口文件的可读性、大小和摘要。未完成的工作保留给插件下次启动处理。
4. **数据库日志与转移锁**：对已知目标，安装器不因 SQLite `-wal/-shm/-journal` 或 `.reflection-purpose-transfer.lock` 拒绝安装；文件原样保留，交给游戏下一回启动处理。未知镜像仍会拒绝。
5. **旧版读取与降级保护**　只有进入旧版详细解析时，非空的 `PendingIntents` 或 `ImportedTransfers` 才可能要求人工复核。另有独立检查会在旧插件无法安全保留新版草稿、B1 反思任务或作品登记字段时阻止降级。请保留现有资料和备份，避免强行覆盖。[安装器处理过程](docs/INSTALLER-WIZARD.md)
6. **向前兼容与回退（重要）**：本版会按需写入 `encounters/`、草稿、自我纸条、查阅记录等数据。**安装器不会自动为你的数据做快照**；`loader-migrations` 备份与安装器「回退上次安装」（组合回退插件+加载器）只还原加载器/插件，不是数据回滚。只把 DLL/loader 退回去不等于数据回到升级前；如需回退，请同时使用升级前整套 `LilithBridgeData` 备份。旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义；Steam 已是 Mono 时它无法启动。

## 五、如何回退旧加载器 / 旧插件

- **推荐**：停游戏后使用本版安装器保留的 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\` 备份，按迁移报告与 journal 还原旧 loader/旧插件；或使用安装器提供的迁移回滚入口（`MonoLoader.RollbackLast` / `Rollback` 为显式入口；`RestoreLast` / `Recover` 需走组合回退，同时恢复旧 loader 与旧插件）。回滚只处理加载器/插件，不改 `LilithBridgeData`、配置或存档。
- **组合回退边界**：单独的回退插件事务只删除新插件，不能恢复已经归档到 `before\` 的旧插件；要回到旧运行时必须同时恢复旧 loader + 旧插件。回退时新写入的 BepInEx 5 文件会移入 `discard-<ts>`，不删除旧备份。旧插件能否读取新版本写入的数据不在承诺范围内（reader 表按旧目标分别校验）。
- 迁移成功后的恢复 ≠ 可回退到旧 IL2CPP 游戏：如果 Steam 已经把游戏升级为 Mono，旧 IL2CPP 加载器/插件无法在这份游戏上运行。此时"回退"只对排查有意义，最终仍需 Mono 版加载链。
- 若需要把数据也退回到升级前：先停游戏，使用升级前整套 `LilithBridgeData` 备份替换（不要只替换单个数据库文件）。
- 不要手工删除 `loader-migrations` 或 `transactions` 来"修复"问题；它们是回退与排查的依据。

## 六、语音包、宿主与许可边界

- **语音包复用**：已装 `v0.4.1+` 语音包的用户不用重下约 2.9 GB 分卷，运行新版 `Setup.exe` 即可。首次装语音仍复用 `v0.4.1` 通用分卷（`LilithBridge-VoicePack-v1.zip.001` / `.002` / `VOICEPACK-SHA256SUMS.txt`）。
- **舞台**。向导写入并校验 `<DataRoot>\stage-runtime\` 下的 `LilithStageHost.exe` 和相关依赖。只手动更换插件可能导致私下试玩返回 `host_unsupported`。
- **Mono loader 来源与许可（必须披露）**：`BepInEx\unstripped_corlib` 的 4 个 DLL 中，`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用使用 `corlibs-2021.3.45`。该组合已在迁移后的真实游戏上验证可用，但 **跨版本 BCL 的 provenance 与再分发许可尚未完成法务审阅**；本版在发行说明中明确披露，不声称已获再分发授权。若后续要求统一版本，需重新验证布局，不在本次擅自替换已验证组合。
- BepInEx 5.4.23.6 为 MIT（精确源码与 `BepInEx.Harmony` 子模块已随附）；Doorstop 4.6.0 为 LGPL-2.1（对应源码已随附）；HarmonyX 2.9.0、MonoMod 22.1.29.1、Mono.Cecil 0.10.4 与 9 个 .NET 依赖为 MIT；许可文本与逐文件映射已补齐（`LICENSES/`、`THIRD-PARTY-SOURCES/MonoLoader/README.md`）。从 v0.5.3-beta 起已移除约 34 MB 的旧 BepInEx 6 安装缓存，保留迁移校验。BCL 覆盖层、原作语料与可选语音包/模型仍各有待核查或独立条款。详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 与 [LICENSE-STATUS.md](LICENSE-STATUS.md)。
- **验证范围**　见[构建记录](CANDIDATE-VALIDATION.md)及[技术附录](docs/TECHNICAL-NOTES.md#开发者怎样验证)。
