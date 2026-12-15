# 候选校验记录（v0.5.2-beta · `5703512a`）

本候选（`0.5.2-beta` / `5703512a`）是 **Mono 运行时迁移版**：以最终发行产物 `LilithBridge.dll`（Mono net472，`5703512a…`，5,533,184 B）完成 Mono 构建与审计，以同源 net6 测试构建（`F9338EDD…`）完成 `Verify-All` 离线门禁，以离线回归覆盖批量只读读图修复，并以迁移原型、安装器升级夹具与数据/Work 兼容探针覆盖升级路径。**最终 Mono 产物随后完成了真实升级、启动、旧 IL2CPP 日用版迁移与用户试用（见 §5）；旧 `daily_full` 连续性套件未作为本轮发行门禁。**

最终产物：

- `LilithBridge.dll`：SHA-256 `5703512a6a89261848e79d31253c39dc9e2b2ba81f2ccc7b1f829e1ad5056491`，5,533,184 B，`.NET Framework 4.7.2`，`0.5.2-beta`（AssemblyVersion/FileVersion `0.5.2.0`；Mono `[BepInPlugin]` 显示版本 `0.5.2`）。
- `LilithBridge.pdb`：997,252 B（`1afe7e68…`）；随插件分发 9 个依赖 DLL（`Microsoft.Bcl.AsyncInterfaces`、`System.Buffers`、`System.Memory`、`System.Numerics.Vectors`、`System.Runtime.CompilerServices.Unsafe`、`System.Text.Encodings.Web`、`System.Text.Json`、`System.Threading.Tasks.Extensions`、`System.ValueTuple`）；Mono 构建不产出 `LilithBridge.deps.json`。
- `LilithStageHost.exe`：SHA-256 `4DEC00B0A0213C3950AD771B9490E63B7F85F6C6A94BDB8592D7FB04B07A8EF2`（152,576 B，`.NET Framework 4.8 · x64`，与 v0.5.1 相同）；`stage-runtime/` 共 5 个主要文件加清单。

## 1. Mono 构建与审计

- **Mono 构建**：`tools/Build-Mono.ps1 -Clean -Configuration Release`（`LilithBridge.Mono.csproj`，net472 / `MONO`），0 错误；262 条警告行 / 131 条去重警告（既有可空性与测试钩子警告）。证据：`repo/artifacts/mono/build-mono.log`、`build-info.json`。
- **Mono.Cecil 审计（PASS）**：对照游戏 `Lilith_Data\Managed` 的未公共化程序集：427 条游戏/引擎成员引用；**缺失 0**、**非公开字段引用 0**、**非公开方法/类型 19**（18 方法 + 1 属性访问器）；`Il2CppInterop*` / `Il2Cppmscorlib` / `Il2CppSystem` / `BepInEx.Unity.IL2CPP` 引用 **0**；引用 BepInEx 5.4.23.6、0Harmony 2.9.0.0、System.Text.Json 6.0.0.10 与游戏/Unity 程序集。证据：`repo/artifacts/mono/audit.log`。
- **运行时公共化契约**：真实迁移后的 BepInEx 5 日志显示 `Assembly-CSharp: publicized types=1 fields=0 methods=15`；11 个私有实例字段由 `MonoPrivateFields.cs` 反射读取，未做字段公共化（防止 `level0 corrupted`）。
- **旧 IL2CPP 构建**：`LilithBridge.csproj`（net6 / BepInEx 6）保留为 `#if !MONO` 编译守卫，需旧 interop 备份才能编译；旧 interop 与 BepInEx 6 不在 Mono 发行包中，也不安装到 Mono 游戏。

## 2. 离线门禁（同源 net6 测试构建）

`tests/hotfix6_20261216/verify_all/verify-all.log`：`Verify-All.ps1 -IncludeSemanticAB` 在**同源 net6（IL2CPP）测试构建** `F9338EDD49B36C43A269D5F9D32F59A238F4ED316CCD3E4A3E8E916C7657C528` 上全部通过（该构建仅用于兼容/测试，不是发行产物；与 Mono 发行 DLL 源码同源）：

- `eval.dll`：**134/134**（`tests/eval_data_copy`，817 文件，`auth=0 / http=0`）；
- `FreezeCarryTests`：**262/262**；
- `DedupVerify`：全部通过；`PerfBench`：exit 0、无 tripwire；
- Python optional-recall fixture：**3/3**；静态清洁检查：`STATIC_CLEANLINESS_OK`；
- 语义几何单测：**13/13**；Golden A/B：`all_hard_gates_passed`（68 records / 36 queries；required recall@3=1.0；all-queries 0.97222）；真实 BGE 探针：15 queries、`self_angle_pass=true`、model revision `7999e1d3…`；
- 结论行：`ALL VERIFICATION GATES PASSED (SHA256=f9338edd…)`，exit 0（约 75 s）。

**口径说明**：这些门禁在同源 IL2CPP 测试构建与离线夹具上通过；**Mono 最终包未重跑完整 `Verify-All`；真实窗口升级/启动、旧 IL2CPP 日用版迁移与用户试用见 §5**。旧 `daily_full` 连续性套件未作为本轮发行门禁（旧 suite 的 baseline 分支与当前源码存在既有不一致，且失败路径不经过本次改动）；本版不引用旧的连续性套件计数。

## 3. 批量只读读图回归

专项离线回归位于 `tests/hotfix6_20261216/batch_image/`（不调用付费模型；隔离 ALC + mscorlib shim 在 .NET 6 进程加载 net472 Mono DLL），覆盖：同批两个 `lilith_room(action="inspect")` 读两张图、文字先/图片后与图片先/文字后、读取失败、模型不支持图像、批量关闭/第三个调用、单次读图，以及 `SyncVisionAttachedReceipt` / `ToolContentWithVision` 在不附图时强制 `vision_attached:false`，并直接校验下一次真实请求载荷中各 `tool_call_id` 的 `image_url` base64 与对应文件一致。

**结果：net6 构建 515/515 通过、Mono `5703512a…` 构建 515/515 通过（0 失败、0 场景失败）**；产物与日志：
- `tests/hotfix6_20261216/batch_image/runner-dev.log`（`ALL BATCH-IMAGE REGRESSION CHECKS PASSED`）
- `tests/hotfix6_20261216/batch_image/runs/manifest.json`（固定输入：源码 `DeepSeekClient.Tools.cs` SHA `192bfbdc…`、net6 DLL `F9338EDD…`、Mono DLL `5703512a…`）
- `tests/hotfix6_20261216/batch_image/runs/run-net6.log`、`run-mono.log`；`runs/net6/summary.json`、`runs/mono/summary.json`

## 4. 安装器与升级兼容

- 安装器 `0.1.5.35`（`0.1.5.35-v0.5.2-beta.1`），`installer_schema: 20` / `min_installer_schema: 20` / `config_schema: 1` / `handoff_protocol: 1`；`install-manifest.json` id `lilithbridge-0.5.2-beta-5703512a`，`runtime: "mono"`。
- **最终候选安装器身份（已冻结）**：`LilithBridge-Installer.exe` `33cbd0fe5f14b35864939d8d551f6e2c2d71a4b4a509d7bd81e7a74b87117049`（351,744 B）；`LilithBridge-Handoff.exe` `ae5e324847b69178023192682fcb2e08533c1c5f825b3ba0c98c35bf811f991f`（352,256 B）；`install-manifest.json` `70c98c07ce0e154d53a15f2cb6139d8d26013b6566d9dcb8b8c72323baa87b4e`；`loader-files-mono5.json` `5ccf5ae77f794cf490f40316090c8bc303ecc4c9e4f894fca7e564fbde8eb18d`；`release-profile.json` `4ad37547…`；`Mono.Cecil.dll` `769a5979…`。打包脚本在隔离副本重建安装器后，以 `BUILD-RESULT.json`/`PACKAGING-VALIDATION.md` 的实际重建哈希为准；若与上述一致则直接引用。
- **Mono loader 清单**：`tools/setup/loader-files-mono5.json` 固定 36 条 Mono 载荷（BepInEx 5 core 18、overlay 4、根文件 3、cfg 1、patcher 1、9 个 companion DLL），并保留 `old_il2cpp` 段（227 条旧 BepInEx 6 loader pin、旧根辅助文件、stale 路径与旧插件 pin，含真实旧机 `2911b569…`、`3cc476c9…` 与预发布 Mono 构建 `3e71a93d…`）。`install-manifest.mono.catalog_sha256` 与文件哈希绑定；`payload/mono/**` 逐文件哈希校验。
- **旧插件哈希**：`previous_plugin_hashes` 保留 v0.4.0–v0.5.0-beta、社区热修 `.32`、`.33`、`v0.5.1-beta`（`3cc476c9…`），并补入真实旧机 `0.3.150.104` 的 `2911b569…` 与预发布 Mono 构建 `3e71a93d…`；`3cc476c9`、`2911b569` 与当前目标 `5703512a` 等均在兼容绑定/已知旧插件表中被明确处理。
- **运行时识别与迁移**：Mono 游戏按 `Lilith.exe`、`UnityPlayer.dll`、`Lilith_Data\Managed\Assembly-CSharp.dll`、`MonoBleedingEdge` 且无 `GameAssembly.dll` 识别，并用 Mono.Cecil 校验关键游戏类型；旧 IL2CPP 游戏被识别但拒绝安装，提示改用 `v0.5.1-beta`。Mono 状态机覆盖 `NeedsInstall` / `NeedsSwitch` / `NeedsRepair` / `Current` / `NeedsPlugin` / `Conflict`；迁移把旧 `BepInEx\core`、`BepInEx\interop`、`unity-libs`、`cache`、`dotnet\`、根加载器文件、旧 `BepInEx.cfg`、旧插件与根辅助文件移入 `loader-migrations\<id>\before\`，保留其他 plugins/patchers/config、marker 与数据根；未知 core 文件停止；失败回滚并有 journal。
- **旧安装器在 Mono 游戏上无法自更新**：v0.4–v0.5.1 安装器硬性要求 `GameAssembly.dll` + `global-metadata.dat`，隔离 fixture 中旧 v0.5.1 返回 `BasicHost=False`，正常 UI 在 `WizardPlanning.Preview` 即停止，无法读取 `min_installer_schema: 20` 或完成 handoff；即使内部 `WizardCore.Execute` 有交接分支，旧 UI 也无法完成 Mono 切换。本版要求**手动下载**新版 Setup；文档与安装器提示已说明。证据：`tests/hotfix6_20261216/installer_upgrade/COMPAT-MATRIX.md` 第 5 节。
- **旧版本布局兼容矩阵**：v0.4–v0.5.1 共用同一 be.769 227 文件 loader 布局（`loader-files.json` SHA `c905ee44…`），差异只在插件哈希/安装器 schema；`v0.4`（schema 17）、v0.4.1–v0.5.0、`.32`、`.33`（schema 18）、`v0.5.1`（schema 19）均判定可迁移；真实旧 `0.3.150.104`（`2911b569…`，4,275,200 B）的 `before` 为 408 文件（227 官方 loader + 181 generated/stale/config/plugin），旧 core 37 文件全在 pin 内。未知旧 loader/未知镜像 → `LOADER_CONFLICT` 零写入；可读但未知 hash 的 `LilithBridge` 旧插件 → warning + 备份后继续；非 LilithBridge 程序集/损坏文件 → 拒绝。证据：`tests/hotfix6_20261216/installer_upgrade/COMPAT-MATRIX.md`。
- **数据 reader 探针（20/20）**：新目标 `5703512a…` 放行 v0.5.1 数据（B1 2 + WAL/SHM + 转移锁 + generated-public + transfer + Work）、真实旧 Source 对象 Work、显式重访空 Window Work、B1-only/generated-only/lock-only/pending-intents；回退目标 `3cc476c9…`（v0.5.1）可读 v0.5.1 数据与旧 Work；`dc655013…` / `3b1c5222…` / `6281e9c5…` 可读 v0.5.1 数据；并新增 `v051 full data + rollback real rescue 3e71a93d` 用例；未知目标按 `LBINSTALL_B1_TARGET_UNVERIFIED` / `LBINSTALL_NEW_DATA_TARGET_UNVERIFIED` / `LBINSTALL_DATA_TRANSFER_PENDING` / `LBINSTALL_RECEIPT_TARGET_UNVERIFIED` 拒绝且不写入。旧真实 `0.3.150.104` 插件 hash 作为目标被拒（它只是可迁移的旧插件/运行时，不是已审阅的新数据 reader）。证据：`tests/hotfix6_20261216/installer_upgrade/results/data-compat-results.json`、`REPORT.md` 第 4 节。
- **升级夹具（最终候选，独立验证）**：独立升级矩阵 **132/132**（安装器 `33cbd0fe…` / Handoff `ae5e3248…`；覆盖 v0.5.1、v0.4.6/v0.5.0、真实旧 `0.3.150.104`（20/20）、`rollback-v03104-real-old`（7/7）、`rescue-3e71`（13/13：`NeedsPlugin` 仅装插件、无 loader migration、事务备份 3e71、仅插件回退恢复 3e71）、WizardCore 流程、组合回滚、IL2CPP 拒绝 `LBWIZ_IL2CPP_GAME_REQUIRES_V051`、未知 core 零写入、锁定失败自动回滚、loader-only 回退、第三方 plugin/patcher 保留）；`InstallerMonoProbe` **117/117** 作为 mono-installer 自测参考对照。未知旧插件告警文本与 `.unified-setup-state.json` 例外已纳入口径。证据：`tests/hotfix6_20261216/installer_upgrade/REPORT.md`、`results/upgrade-matrix-results.json`、`results/upgrade-matrix-final3.log`、`COMPAT-MATRIX.md`；`tests/hotfix6_20261216/installer_mono/{REPORT.md,probe-results.json,probe.log}`。上述为隔离副本/探针与安装器核心/夹具验收；本轮未做每个历史版本的完整实机升级矩阵，也未做安装器 GUI 全流程、全新裸机、完整语音分卷与第三方 Mod 全流程。
- **真实旧机迁移原型记录**（非最终 `.35` 安装器）：2026-12-16 约 02:00–02:05 在真实 Steam 安装上从 `il2cpp-6-be769` 迁到 `mono-5-5.4.23.6`，迁移 ID `20261216-020046-f4f7f7b5`，10 组 / 408 文件 / 170,784,296 B 移入 `before\`，37 个文件写入 + 标记保留，38 个载荷文件哈希校验通过；备份位于 `<GameDir>\.LilithBridge-installer\loader-migrations\20261216-020046-f4f7f7b5\before\`。该次迁移使用救援原型（payload manifest pin `aac0e498…`），不是最终 `.35` 安装器；最终安装器的迁移路径由隔离夹具覆盖。
- **打包阶段校验**：单文件安装包内嵌载荷身份（编译期哈希、ZIP CRC、清单 id、产品 DLL 哈希）、`PUBLIC-FILES.json` / `PACKAGE-FILES.json`、thin 更新包与 clean-source 压缩包 CRC、四项发行资产哈希，以打包后生成的 `release-build\BUILD-RESULT.json`、`github-upload\release-assets\SHA256SUMS.txt` 与 `PACKAGING-VALIDATION.md` 为准。

## 5. 真实窗口与实机验收

- **真实迁移 + DeepSeek 冒烟（同源 Mono 预发布构建 `3e71a93d…`，5,532,160 B）**：2026-12-16 约 02:00–02:05，在已升级为 Mono 的真实 Steam 安装上完成迁移后，真实启动 `Lilith.exe`：BepInEx 5.4.23.6、公共化 patcher（`types=1 fields=0 methods=15`）、`Chainloader startup complete`、`LilithBridge lifecycle: first Update` 均正常；DeepSeek `deepseek-flash` 对话返回 HTTP 200、`outcome=accepted`、`requested_model=deepseek-flash`、`prompt_tokens=8690`、`completion_tokens=216`，`ai.delivery_terminal outcome=completed`（81 字分 3 段交付），未见 `deepseek.error` / `response_error` / `transport_error`。
- 冒烟后已将 `LilithBridgeData` 与游戏原生存档（`LocalLow\Nino\Lilith`）从此前备份恢复，并重新应用 DeepSeek 提供方切换（只改 `llm_provider`，保留 `config.json.pre-mono-deepseek-20261216T0205.bak`）。恢复后日用数据与备份的差异仅 `config.json` 与新备份文件。一个此前实验产生的 Steam 成就在恢复后无法撤回；Steam Cloud 也可能同步过测试时存档。该 Steam 真实安装随后在 02:48–03:12 用最终 `.35` 安装器完成升级与用户真实试用；测试启动数据在试用前恢复，用户真实试用数据保留。
- **最终 `5703512a…` 实机验收（2026-12-16 02:48–03:32）**：最终 Setup（外层解包）与 `.35` 安装器 GUI 在真实 Steam 安装完成 `NeedsSwitch` 升级（迁移 `857bf4d9…`，2 组 / 3 文件，旧插件 `3e71a93d…` + cache 归档；36/36 pin；无哈希不识别）；最终插件 3 次真实启动成功，BepInEx 5/公共化/插件正常，无错误日志。用户 03:02–03:12 真实试用：25 次模型请求全部 HTTP 200（17 `accepted` + 8 `accepted_tool_call`），10 次完整交付 + 2 次主动取消，工具调用/语义召回/房间创作/后台自然记忆/主动交互均运行，正常退出日志干净。旧 IL2CPP 日用版（游戏 1.2.1、`3cc476c9…`、BepInEx 6.0.0-be.769、14.17 GB 数据与 TTS/STT/语义环境）在更新到最新 Steam Mono 构建（官方 V4.1 线）后，由 `.35` 完成 14 组 / 412 文件迁移，`config`/B1 逐字节不变，启动后 TTS/STT/语义 worker 全部 ready，无错误、无残留进程。详见 `tests/hotfix6_20261216/release/REAL-FINAL-UPGRADE.md`。
- **未覆盖/未优先**：ChatGPT 分支；完整语音/音频对话与看屏端到端（日用版确认 TTS/STT/语义 worker 就绪，Steam 用户试用未启用语音）；稀有公共化方法（`MusicPlayerController`、选项/睡姿/打断相关）未逐项实机；第三方 mod 全流程、全新裸机、完整语音分卷与默认全选（语音包 + 本地召回重装）未做。安装器侧未做：完整 Runtime/Model/VoicePack/Configure 一键流程在 Mono 上的端到端、`RecoveryBlocked` 重试故障注入；第三方 IL2CPP mod 仅保留并告警、不迁移/适配。
- **回退边界（旧 0.3.150.104）**：loader 回滚可恢复旧 loader/旧插件字节；但旧插件单独作为数据回退目标会被 data-reader 门拒绝（不是已审阅的新数据 reader）；恢复出的旧 IL2CPP 加载链仅用于中止/回退，不作为读取新数据的运行环境。

## 6. 兼容、许可与边界

- **旧 IL2CPP 游戏**：继续使用 `v0.5.1-beta`；本版不服务旧 IL2CPP 游戏，也不会把 Mono 载荷装进去。
- **数据格式**：延续 v0.5.1 格式并绑定同源目标哈希；旧数据根、旧 Work/回执、数据库日志/转移锁按只读兼容处理；未知镜像、非空 `PendingIntents` / `ImportedTransfers` 仍按保护策略处理。**安装器不自动为数据做快照**，loader/插件回退不是数据回滚。**安装器状态文件例外**：`LilithBridgeData\.unified-setup-state.json` 是 `WizardCore` 既有的进度/回执文件，不是用户对话/记忆数据；升级中允许新增或更新，用户数据保留以 `config.json`、B1（含 WAL/SHM/lock）、Work/回执、`generated-public-v1`、`transfer`、`LilithRoom/`、`encounters/`、标记与其他第三方文件逐字节不变为准。
- **第三方 IL2CPP mod**：Steam 切到 Mono 后通常无法在 BepInEx 5 下加载，且可能冲突；安装器保留但不迁移/适配，未知 loader core 文件会阻塞迁移。升级前应备份并停用/更新。
- **许可与 provenance（已补许可/来源，仍有未决项）**：`BepInEx\unstripped_corlib` 的 `System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用使用 `corlibs-2021.3.45`。该布局已在迁移后的真实游戏上验证可用，但 **跨版本 BCL 的 provenance 与再分发许可尚未完成法务审阅；本候选不声称已获再分发授权**。BepInEx 5.4.23.6 为 MIT、Doorstop 4.6.0 为 LGPL-2.1、HarmonyX/MonoMod/Mono.Cecil/.NET 依赖为 MIT；许可文本与精确来源已补入 `LICENSES/`、`THIRD-PARTY-SOURCES/BepInEx5/`、`THIRD-PARTY-SOURCES/UnityDoorstop/` 与 `THIRD-PARTY-SOURCES/MonoLoader/README.md`（更正此前误写 BepInEx 5 为 LGPL 的口径）。旧 BepInEx 6 归档仍为 LGPL-2.1 且传递依赖未逐项闭合；原作语料再分发授权仍为 `not_established`；可选语音包/模型未逐项核对。若后续要求统一 BCL 版本，需要重新验证布局，本次不擅自替换已验证组合。
- **未签名**：安装器未签名，可能出现「未知发布者」；`v0.5.2-beta` 已由作者授权提交、打标签、推送并设为 Latest 发布。
- **许可范围**：项目自有 C# 插件、Python worker、安装工具与文档采用根目录 MIT；随包第一作整理语料及第三方模型/组件保留各自权利，原作语料许可状态为 `not_established; non-MIT`；干净源码包不含模型权重、私密配置、非 MIT 语料与 Mono loader 二进制。
- **旧 `daily_full` 连续性套件**：未作为本轮发行门禁（旧 suite baseline 与当前源码存在既有不一致，且不经过本次改动路径）；不引用其旧计数。

## 7. 主要证据位置

- `tests/hotfix6_20261216/verify_all/verify-all.log`（同源 net6 `Verify-All` 全绿）
- `tests/hotfix6_20261216/batch_image/`（批量只读读图回归）
- `tests/hotfix6_20261216/installer_upgrade/`（升级夹具与数据兼容探针）
- `repo/artifacts/mono/`（Mono 构建日志、`build-info.json`、`audit.log`、依赖哈希）
- `release-v0.5.2-beta/release-build/`、`github-upload/`、`PACKAGING-VALIDATION.md`（打包后生成）
- 真实迁移与冒烟记录：`tests/hotfix6_20261216/release/REPORT.md` 与本任务报告引用的迁移/冒烟日志；真实旧机迁移原型记录为 `.temp/mono-rescue/REAL-MIGRATION-20261216.md`（本地证据，不入发布包）
