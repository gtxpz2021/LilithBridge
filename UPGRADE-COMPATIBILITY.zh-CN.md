# 安装、升级与回退兼容性说明（旧 IL2CPP 安装 → v0.5.2-beta Mono）

- 产品目标产物 `LilithBridge.dll` SHA-256：`5703512a6a89261848e79d31253c39dc9e2b2ba81f2ccc7b1f829e1ad5056491`（版本 `0.5.2-beta` / 发布标签 `v0.5.2-beta`，5,533,184 B，Mono net472）。
- 本版安装器：`0.1.5.35-v0.5.2-beta.1`（`installer_schema: 20` / `min_installer_schema: 20` / `config_schema: 1` / `handoff_protocol: 1`），`install-manifest.json` id 为 `lilithbridge-0.5.2-beta-5703512a`，`runtime: "mono"`。最终候选身份（已冻结）：Installer `33cbd0fe5f14b35864939d8d551f6e2c2d71a4b4a509d7bd81e7a74b87117049`、Handoff `ae5e324847b69178023192682fcb2e08533c1c5f825b3ba0c98c35bf811f991f`；`install-manifest.json` `70c98c07…`；`loader-files-mono5.json` `5ccf5ae7…`；`Mono.Cecil.dll` `769a5979…`。最终 Setup/thin/source 哈希以随包 `SHA256SUMS.txt` 与 `PACKAGING-VALIDATION.md` 为准（打包脚本可能在隔离副本重建安装器；若重建哈希与上述不同，以实际重建为准并在报告中说明）。
- 本版是 **Mono-only 发行**：安装清单只服务 Steam 更新后的 Mono 游戏（Unity 2021.3.45f2，`Lilith_Data\Managed`，无 `GameAssembly.dll`）。**仍在旧 IL2CPP 游戏上的玩家继续使用 `v0.5.1-beta`**；旧 IL2CPP 游戏不再接收新版本。

## 一、先分清你的游戏现在是哪一种

| 你的游戏目录 | 应使用的版本 | 说明 |
|---|---|---|
| 旧 IL2CPP（有 `GameAssembly.dll` 与 `Lilith_Data\il2cpp_data`） | **`v0.5.1-beta`**（`LilithBridge-Setup-0.5.1-beta-cn34-3cc476c9.exe`） | Steam 更新前继续使用 v0.5.1；本版安装器识别到旧运行时后会停止并提示，不会把 Mono 载荷装进去。 |
| Steam 更新后的 Mono（`Lilith_Data\Managed\Assembly-CSharp.dll`、`MonoBleedingEdge`，无 `GameAssembly.dll`） | **`v0.5.2-beta`** | 需要手动下载本版 Setup；旧安装器在该游戏上无法自更新，也不会自动交接。 |
| 不确定 / 目录不完整 | 先保留现状与备份 | 安装器会拒绝无法确认的宿主；不要手工覆盖加载器来强行安装。 |

**为什么旧安装器在 Mono 游戏上不能自更新**：v0.4–v0.5.1 安装器的 `HostCapabilities` 硬性要求 `GameAssembly.dll` + `global-metadata.dat`，在 Mono 目录上检查失败（隔离 fixture 中旧 v0.5.1 返回 `BasicHost=False`）；正常 UI 在 `WizardPlanning.Preview` 的 `BasicHost` 检查处就已停止，没有机会读取 `min_installer_schema: 20` 或走 handoff。即使内部 `WizardCore.Execute` 存在 handoff 分支，旧 UI 也无法完成 Mono 切换。本版因此不依赖旧安装器的「检查项目更新」；请从 Release 页面**手动下载** `LilithBridge-Setup-0.5.2-beta-cn35-5703512a.exe`。相关证据见 `tests/hotfix6_20261216/installer_upgrade/COMPAT-MATRIX.md` 第 5 节。

## 二、从旧安装升级到 Mono（一次性迁移）

1. **先正常退出游戏**。不要删除 `LilithBridgeData/`、`BepInEx\config`、旧加载器或旧插件；安装器会自己备份。
2. **运行本版 Setup**。安装器识别 Mono 游戏后进入 Mono 状态机（`NeedsInstall` / `NeedsSwitch` / `NeedsRepair` / `Current` / `NeedsPlugin` / `Conflict`），并把当前安装判定为需要切换加载链。
3. **旧 IL2CPP 加载器与旧插件被移动到备份目录**（移动而非删除）：
   - 典型内容：`winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、`BepInEx\core`（BepInEx 6 be.769）、`BepInEx\interop`、`BepInEx\unity-libs`、`BepInEx\cache`、`dotnet\`、旧 `BepInEx\config\BepInEx.cfg`、旧插件 `BepInEx\plugins\LilithBridge.dll`；存在时还会备份根目录辅助文件（`baselib.dll` 与 BepInEx/DotNet 许可/通知文件）。
   - 备份位置：`<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\`，并附迁移报告与 journal。
   - 真实旧机迁移原型记录：迁移 ID `20261216-020046-f4f7f7b5`，10 组 / 408 文件 / 170,784,296 B 被移动；写入 37 个新文件并保留原标记，38 个载荷文件哈希校验通过。**该记录来自迁移原型，不是最终 `.35` 安装器；最终安装器的迁移路径由隔离夹具覆盖。**
4. **写入 Mono 加载链**：BepInEx 5.4.23.6 core（18 文件）、Doorstop 4.6.0 根文件（3）、`BepInEx\unstripped_corlib` 4 个 BCL 覆盖 DLL、`BepInEx\config\BepInEx.cfg`、`BepInEx\patchers\LilithBridge.MonoPublicizer.dll`、`BepInEx\plugins\LilithBridge.dll`（`5703512a…`）与 9 个依赖 DLL。
5. **保留不动**：`LilithBridgeData/`（含 `%APPDATA%\LilithAI`）、`config.json`（安装器不改写）、其他 `BepInEx\config` 文件、其他 `plugins` / `patchers`、`BepInEx\backups`、`LilithBridge.data-dir.txt` 标记、`.LilithBridge-installer\transactions`、`.LilithBridge-dependencies`、游戏本体文件与游戏原生存档。
6. **冲突即停止**：未知的加载器 core/overlay 文件、无法确认的标记内容或无法确认的数据根会让安装器停止，而不是删除或覆盖；迁移失败自动回滚并留下 journal。
7. **不需要等 interop**：Mono 版一次性写齐加载器与覆盖层，不再要求玩家先启动游戏生成 `BepInEx\interop`；装好后正常启动游戏即可。若向导给出具体提示，按向导操作。

**旧插件识别**：`install-manifest.json` 的 `previous_plugin_hashes` 保留 v0.4.0–v0.5.0-beta、社区热修 `.32`、`.33`、`v0.5.1-beta`（`3cc476c9…`），并补入真实旧机 `0.3.150.104` 的 `2911b569…`。所有公开 v0.4–v0.5.1 旧版共用同一套 be.769 227 文件 loader 布局；迁移判定要求旧 `BepInEx\core` 37 文件、`winhttp.dll`、`doorstop_config.ini`、`.doorstop_version` 与 `dotnet\` 全部命中 pin，`BepInEx\interop` / `unity-libs` / `cache` 作为 stale 目录移动。**未知旧插件策略**：可读的、名为 `LilithBridge` 的程序集若哈希不在已知列表，允许迁移并备份到 `before\`，同时给出 warning；不是可读 LilithBridge 程序集或已损坏的文件会被拒绝。**未知版本/未知镜像的旧加载器 core 文件会被拒绝（`LOADER_CONFLICT`，零写入）**，不猜测、不覆盖。真实旧 `0.3.150.104` 的 `before` 备份为 408 文件（227 官方 loader + 181 generated/stale/config/plugin），旧插件 `2911b569…` 与记录一致。

**第三方 IL2CPP mod 警告**：Steam 切成 Mono 后，原先面向 IL2CPP / BepInEx 6 的第三方插件与 patcher 通常不能在 BepInEx 5 下加载，也可能与新的加载器/公共化 patcher 冲突。安装器只迁移 LilithBridge 自己的旧加载器/插件与已知旧加载器文件；其他第三方文件保留但不会被迁移或适配。升级前请备份，停用或更新这些 mod，再运行 Setup；若安装器报告未知加载器文件，请先核对来源再继续，不要强行删除。

## 三、升级时配置会发生什么（与 v0.5.1-beta 相同）

1. **安装器不改写你的日常开关**：只在你于向导里明确选择本地召回、语音、作品语料或修改模型/提供方时，才合并写入对应字段；其余键、未知键与你已有的选择原样保留。安装器不写迁移标记。若确实改了配置，会在同目录留下 `config.json.before-setup.*.bak` 备份。
2. **新装的默认值**：10 个 `dialogue` 日用开关、`embodied.room_trial_enabled`、`vision.enabled`、`b1.enabled` / `reflection_reconsideration_enabled` / `proactive_read_only_enabled`、`memory.derived_write_enabled` 默认开启；`review_context.mode` 默认 `on_demand`。`vision.save_frames` 默认 `false`；`expression_yield_tool_enabled`、`shared_activity.enabled`、`workbench.enabled`、临时表达等实验项继续默认关闭。
3. **旧配置的一次性升级**：首次启动本版时，产品读取现有 `config.json`，先在同目录写入 `config.json.before-daily-defaults-v1.bak`，再执行一次升级：
   - 缺失的日用/B1/看屏/按需回看/理解保存键，按上述新默认补齐；
   - 旧版 `config.example.json` 曾经写死的 `vision.enabled=false` 与 `dialogue.revisit_thought_tool_enabled=false` 改为开启；
   - 其余明确写下的选择保留，包括 `b1.*=false`、`review_context.mode=off/request`、`memory.derived_write_enabled=false`、`history_arrangement_mode=hybrid/ondemand_older`、其他日用开关 `false`、`room_trial_enabled=false`；旧 `meta.review_context_mode` 在不存在 `review_context` 对象时继续生效；
   - 写入 `meta.daily_defaults_version = 1` 与 `.lilithbridge-daily-defaults-v1` 标记；之后再手动关掉看屏/B1/按需回看或任一日用开关，不会因为重启被重新打开。
4. **游戏内开关**：`⋯ → 模型与资料设置 → 对话过程` 有「看屏」「理解保存（B1）」「按需回看」三个按钮；「临时表达」仍在同一页。关闭 B1 只停用新的理解保存与读取，已有理解、笔记和记忆保留。
5. **推荐使用设置**：补齐旧配置缺失项并保留已有关闭项；不会替你打开看屏，也不会覆盖已有选择。

## 四、数据和反思兼容

1. **旧数据根**：`LilithBridgeData/`、旧版沿用的 `%APPDATA%\LilithAI`、`v4-b1-continuity-v2.sqlite3`、`v4-reflection-*.json`、`v4-relationship-readings.json`、`sessions/generated-public-v1` 与 `LilithRoom/`、`encounters/` 等保持原位；安装器不删除、不重写记忆库。旧数据根未建档时，安装器会先请你确认，而不是静默换目录。
   - **安装器状态文件例外**：`LilithBridgeData\.unified-setup-state.json` 是安装器 `WizardCore` 既有的安装进度/回执文件（记录组件选择与安装状态），**不是用户对话、记忆或配置数据**；安装/升级过程中允许新增或更新它。升级验收以用户数据为准：`config.json`、B1（含 WAL/SHM/lock）、Work/回执、`generated-public-v1`、`transfer`、`LilithRoom/`、`encounters/`、标记与其他第三方文件逐字节保留；`.unified-setup-state.json` 的变化不计作用户数据变化。安装器不会把用户数据写进这个文件，也不会用它替代用户数据备份。
2. **数据格式与绑定**：本版延续 v0.5.1 的数据格式，`PersistentStateCompatibility.KnownCurrentReader`、`ReflectionWorkCompatibility.SupportsWork` / `CurrentWorkReader` 及回执判断绑定到 `5703512a…`，并保留旧目标哈希（含 `3cc476c9…` 与预发布 Mono 构建 `3e71a93d…`）；未知镜像仍会拒绝。数据格式与同源代码绑定，不能假设任意旧版或未来版互相可写。独立数据 reader 探针（20/20）：新目标 `5703512a…` 放行 v0.5.1 数据（B1 2 + WAL/SHM + 转移锁 + generated-public + transfer + Work）、真实旧 Source 对象 Work、显式重访空 Window Work、B1-only/generated-only/lock-only/pending-intents；回退目标 `3cc476c9…`（v0.5.1）可读 v0.5.1 数据与旧 Work；`dc655013…` / `3b1c5222…` / `6281e9c5…` 可读 v0.5.1 数据；未知目标按 `LBINSTALL_B1_TARGET_UNVERIFIED` / `LBINSTALL_NEW_DATA_TARGET_UNVERIFIED` / `LBINSTALL_DATA_TRANSFER_PENDING` / `LBINSTALL_RECEIPT_TARGET_UNVERIFIED` 拒绝且不写入。旧真实 `0.3.150.104` 插件哈希作为**目标**被拒（它只是可迁移的旧插件/旧运行时，不是已审阅的新数据 reader）；升级/迁移目标始终是新 `5703512a…`。证据：`tests/hotfix6_20261216/installer_upgrade/results/data-compat-results.json`。
3. **未完成反思**：不再挡住升级。安装器识别 v0.4.0–v0.5.0、`.32`、`.33`、`v0.5.1-beta` 与当前目标的 Work/回执；真实旧 Work 里的 `Source` 对象信封、显式重访的空 `Window`、旧 `retrospective_development_enabled` 别名与 `DeferOrdinary` 均按只读方式接受。安装器不改写这份记录，下一回启动时能收尾的会收尾、收不了的放下。
4. **数据库日志与转移锁**：对已知目标，安装器不因 SQLite `-wal/-shm/-journal` 或 `.reflection-purpose-transfer.lock` 拒绝安装；文件原样保留，交给游戏下一回启动处理。未知镜像仍会拒绝。
5. **仍需人工处理的两类记录**：如果反馈窗口里还留着非空的 `PendingIntents` 或 `ImportedTransfers`，安装器会明确要求先复核（`LBINSTALL_PENDING_INTENTS_REQUIRE_REVIEW` / `LBINSTALL_IMPORTED_TRANSFERS_REQUIRE_REVIEW`），不会偷偷丢弃；这不是坏档，先保留备份并确认那轮操作。
6. **向前兼容与回退（重要）**：本版会按需写入 `encounters/`、草稿、自我纸条、查阅记录等数据。**安装器不会自动为你的数据做快照**；`loader-migrations` 备份与安装器「回退上次安装」（组合回退插件+加载器）只还原加载器/插件，不是数据回滚。只把 DLL/loader 退回去不等于数据回到升级前；如需回退，请同时使用升级前整套 `LilithBridgeData` 备份。旧 IL2CPP 加载器只在游戏回退到旧运行时才有意义；Steam 已是 Mono 时它无法启动。

## 五、如何回退旧加载器 / 旧插件

- **推荐**：停游戏后使用本版安装器保留的 `<GameDir>\.LilithBridge-installer\loader-migrations\<id>\before\` 备份，按迁移报告与 journal 还原旧 loader/旧插件；或使用安装器提供的迁移回滚入口（`MonoLoader.RollbackLast` / `Rollback` 为显式入口；`RestoreLast` / `Recover` 需走组合回退，同时恢复旧 loader 与旧插件）。回滚只处理加载器/插件，不改 `LilithBridgeData`、配置或存档。
- **组合回退边界**：单独的回退插件事务只删除新插件，不能恢复已经归档到 `before\` 的旧插件；要回到旧运行时必须同时恢复旧 loader + 旧插件。回退时新写入的 BepInEx 5 文件会移入 `discard-<ts>`，不删除旧备份。旧插件能否读取新版本写入的数据不在承诺范围内（reader 表按旧目标分别校验）。
- 迁移成功后的恢复 ≠ 可回退到旧 IL2CPP 游戏：如果 Steam 已经把游戏升级为 Mono，旧 IL2CPP 加载器/插件无法在这份游戏上运行。此时"回退"只对排查有意义，最终仍需 Mono 版加载链。
- 若需要把数据也退回到升级前：先停游戏，使用升级前整套 `LilithBridgeData` 备份替换（不要只替换单个数据库文件）。
- 不要手工删除 `loader-migrations` 或 `transactions` 来"修复"问题；它们是回退与排查的依据。

## 六、语音包、宿主与许可边界

- **语音包复用**：已装 `v0.4.1+` 语音包的用户不用重下约 2.9 GB 分卷，运行新版 `Setup.exe` 即可。首次装语音仍复用 `v0.4.1` 通用分卷（`LilithBridge-VoicePack-v1.zip.001` / `.002` / `VOICEPACK-SHA256SUMS.txt`）。
- **自动部署 `stage-runtime`**：向导写入并校验 `<DataRoot>\stage-runtime\` 的 `LilithStageHost.exe`（`4DEC00B0…`，与 v0.5.1 相同）与 WebView2 运行库；旧宿主可用于公开预览/展示，私下 `trial` 需新版宿主，旧宿主会明确返回 `host_unsupported`。
- **Mono loader 来源与许可（必须披露）**：`BepInEx\unstripped_corlib` 的 4 个 DLL 中，`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用使用 `corlibs-2021.3.45`。该组合已在迁移后的真实游戏上验证可用，但 **跨版本 BCL 的 provenance 与再分发许可尚未完成法务审阅**；本版在发行说明中明确披露，不声称已获再分发授权。若后续要求统一版本，需重新验证布局，不在本次擅自替换已验证组合。
- BepInEx 5.4.23.6 为 MIT（精确源码与 `BepInEx.Harmony` 子模块已随附）；Doorstop 4.6.0 为 LGPL-2.1（对应源码已随附）；HarmonyX 2.9.0、MonoMod 22.1.29.1、Mono.Cecil 0.10.4 与 9 个 .NET 依赖为 MIT；许可文本与逐文件映射已补齐（`LICENSES/`、`THIRD-PARTY-SOURCES/MonoLoader/README.md`）。旧 BepInEx 6 归档、BCL 覆盖层、原作语料与可选语音包/模型仍各有未闭合或独立条款。详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 与 [LICENSE-STATUS.md](LICENSE-STATUS.md)。
- **已验证范围与未完成项**：本版完成了 Mono 构建与审计、同源 net6 `Verify-All`、批量读图回归（net6/Mono 各 515/515）、安装器 probe（117/117）、独立升级矩阵（132/132，含 `rescue-3e71` `3e71a93d…`→`5703512a…`、`rollback-v03104-real-old`、v0.5.1/v0.4.6/真实旧 `0.3.150.104`、组合回滚、IL2CPP 拒绝、未知 core 零写入、失败自动回滚、loader-only 回退）、数据 reader 探针（20/20）与真实旧机迁移原型记录。**最终发行物与 `.35` 安装器的实机验收（2026-12-16 02:48–03:32）补充了**：真实 Steam 安装的最终 Setup/GUI 升级与 3 次启动；用户真实试用（25 次模型请求全部 HTTP 200、10 次完整交付 + 2 次取消、工具/召回/房间/创作/自然记忆正常、正常退出干净）；以及真实旧 IL2CPP 日用版（BepInEx 6.0.0-be.769、插件 `3cc476c9…`、14.17 GB 数据）升级到最新 Steam Mono 构建（官方 V4.1 线）后由 `.35` 迁移 14 组/412 文件、数据与配置保持不变、TTS/STT/语义 worker 全部 ready。**尚未**完成每个历史版本数据根的完整实机升级矩阵、全新裸机、完整语音/音频与看屏端到端、完整语音分卷与默认全选（语音包 + 本地召回重装）流程、第三方 Mod 全流程、`RecoveryBlocked` 重试故障注入与数字签名。安装器未签名，可能出现「未知发布者」提示。已知限制与证据见 [CANDIDATE-VALIDATION.md](CANDIDATE-VALIDATION.md)、`tests/hotfix6_20261216/release/REPORT.md`、`tests/hotfix6_20261216/release/REAL-FINAL-UPGRADE.md` 与本版 `PACKAGING-VALIDATION.md`。
