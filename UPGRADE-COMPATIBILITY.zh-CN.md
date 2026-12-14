# 安装、升级与回退兼容性说明（v0.4.0–v0.5.0-beta / .32 / .33 → v0.5.1-beta）

- 产品目标产物 `LilithBridge.dll` SHA-256：`3cc476c9cde5f5b8c7cdf108177eed84dcde7d670706842e8c57b0bc61c1170a`（版本 `0.5.1-beta` / 发布标签 `v0.5.1-beta`）。
- 本版安装器（`0.1.5.34-v0.5.1-beta.2`，`installer_schema: 19` / `min_installer_schema: 19`）把新目标哈希明确绑定到 `PersistentStateCompatibility.KnownCurrentReader`、`ReflectionWorkCompatibility.SupportsWork`、`CurrentWorkReader` 以及 `SupportsCompletedReceipt` / `SupportsRevisitReceipt` / `SupportsFinalReceipt`。`install-manifest.json` 的 `previous_plugin_hashes` 保留 v0.4.0–v0.5.0-beta、社区热修 `.32`，并补入上一份本地 `.33` 包（`6281e9c5…`）。
- **旧安装器为什么会交给新安装器**：v0.4.1–v0.5.0、`.32`、`.33` 的安装器 schema 都是 18，它们的兼容白名单在发布时已冻结，无法认识未来的目标哈希。把 `min_installer_schema` 升到 19 后，旧安装器点「检查项目更新」时会下载本版更新包，识别到需要新版安装器，并自动交接启动 `.34` 安装器完成实际安装；v0.4.0 的 schema 是 17，本来就走交接。**因此本版 Release 请保持 prerelease 标记**：v0.4.0 的旧更新检查只接受 prerelease；若标成正式版，v0.4.0 用户需手动下载本版 `Setup.exe`。直接下载 `Setup.exe` 升级不受此限制。
- 从以往版本直接运行新版 `Setup.exe`：v0.4.0–v0.5.0-beta、`.32`、`.33` 都在已知来源范围内；安装器会识别旧数据根、校验游戏与加载器，保留数据与配置，只替换插件并部署新版 `stage-runtime`。
- 更早的 `v0.3.150.x` 公开/预览镜像：其已知 DLL 哈希仍在 `previous_plugin_hashes` 与 `KnownCurrentReader` 中，直接运行本版 `Setup.exe` 走同一数据保留与兼容检查路径；但旧安装器是否支持自动 handoff 取决于该版本，且这些旧版本未逐版本实跑。未列入已知哈希的极早期镜像会被保护性拒绝，请先保留整份数据备份或完整重装。缺少旧配置中 `meta.daily_defaults_version` 的配置，同样按首次启动迁移处理。

## 一、升级时，配置会发生什么

1. **安装器不改写你的日常开关**：它只在你于向导里明确选择本地召回、语音、作品语料或修改模型/提供方时，才合并写入对应字段；其余键、未知键与你已有的选择原样保留。安装器不写迁移标记。若它确实改了配置，会在同目录留下 `config.json.before-setup.*.bak` 备份。
2. **新装的默认值**：10 个 `dialogue` 日用开关、`embodied.room_trial_enabled`、`vision.enabled`、`b1.enabled` / `reflection_reconsideration_enabled` / `proactive_read_only_enabled`、`memory.derived_write_enabled` 默认开启；`review_context.mode` 默认 `on_demand`。`vision.save_frames` 默认 `false`（截图默认不落盘）；`expression_yield_tool_enabled`、`shared_activity.enabled`、`workbench.enabled`、临时表达等实验项继续默认关闭。
3. **旧配置的一次性升级**：首次启动本版时，产品会读取现有 `config.json`，在**同目录先写入** `config.json.before-daily-defaults-v1.bak`，再执行一次旧配置升级：
   - 缺失的日用/B1/看屏/按需回看/理解保存键，按上述新默认补齐；
   - 旧版 `config.example.json` 曾经写死的 `vision.enabled=false` 与 `dialogue.revisit_thought_tool_enabled=false` 改为开启（这两项此前没有游戏内开关，属于旧模板默认值）；
   - 其余**明确写下的选择**保留，包括 `b1.*=false`、`review_context.mode=off/request`、`memory.derived_write_enabled=false`、`history_arrangement_mode=hybrid/ondemand_older`、其他日用开关 `false`、`room_trial_enabled=false`；旧 `meta.review_context_mode` 在不存在 `review_context` 对象时继续生效；
   - 写入 `meta.daily_defaults_version = 1` 与 `.lilithbridge-daily-defaults-v1` 标记。之后再手动关掉看屏/B1/按需回看或任一日用开关，不会因为重启被重新打开；即使标记文件被删、只要配置里的版本号还在，也不会重复迁移。
   - 没有 `config.json` 的新数据根不会生成配置，只记下“新装已按新默认”的标记；之后在游戏里关掉的项不会被迁移翻回。
4. **游戏内开关**：`⋯ → 模型与资料设置 → 对话过程` 新增「看屏」「理解保存（B1）」「按需回看」三个按钮；「临时表达」仍在同一页。关闭 B1 只停用新的理解保存与读取，已有理解、笔记和记忆保留；重新开启 B1 会同时开启后台反思与主动只读查阅。
5. **看屏的边界**：默认开启后，只有当前这一轮确实需要看屏幕时才会取一次当前桌面（模型按需请求），不会定时自动截屏；截图会随该轮请求发给当前模型提供方；`vision.save_frames` 默认关闭，不把整屏截图留在本机。前台是密码管理器、银行等敏感窗口时仍拒绝取图。可随时在「对话过程」关闭。
6. **推荐使用设置**：仍可点，作用是补齐旧配置缺失的了解保存/按需回看/日用键并保留已有关闭项；它不会替你打开看屏，也不会覆盖已有选择。

## 二、数据和反思兼容

1. **旧数据根**：`LilithBridgeData/`、旧版沿用的 `%APPDATA%\LilithAI`、`v4-b1-continuity-v2.sqlite3`、`v4-reflection-*.json`、`v4-relationship-readings.json`、`sessions/generated-public-v1` 与 `LilithRoom/`、`encounters/` 等保持原位；安装器不删除、不重写记忆库。旧数据根未建档时，安装器会先请你确认，而不是静默换目录。
2. **未完成反思**：不再挡住升级。安装器识别 v0.4.0–v0.5.0、`.32`、`.33` 与当前目标的 Work/回执；真实旧 Work 里的 `Source` 对象信封（`reflection_generated_public_v1` 等）、显式重访的空 `Window`、旧 `retrospective_development_enabled` 别名与 `DeferOrdinary` 均按只读方式接受。安装器不改写这份记录，下一回启动时能收尾的会收尾、收不了的放下。
3. **数据库日志与转移锁**：对已知目标，安装器不再因 SQLite `-wal/-shm/-journal` 或 `.reflection-purpose-transfer.lock` 拒绝安装；文件原样保留，交给游戏下一回启动处理。未知镜像仍会拒绝，避免在无法确认恢复语义时动手。
4. **仍需人工处理的两类记录**：如果反馈窗口里还留着非空的 `PendingIntents` 或 `ImportedTransfers`，安装器会明确要求先复核（`LBINSTALL_PENDING_INTENTS_REQUIRE_REVIEW` / `LBINSTALL_IMPORTED_TRANSFERS_REQUIRE_REVIEW`），不会偷偷丢弃；这不是坏档，先保留备份并确认那轮操作。未知插件/非标数据仍会走保护性拒绝。
5. **向前兼容与回退**：本版会按需写入 `encounters/`、草稿、自我纸条、查阅记录等新数据。只把 DLL 退回旧版不等于数据快照回退；如需回退，请同时使用升级前整套 `LilithBridgeData` 备份。安装器的「回退上次插件」只还原 DLL，不是数据回滚。

## 三、语音包、宿主与其他安装边界

- **语音包复用**：已装 `v0.4.1+` 语音包的用户不用重下约 2.9 GB 分卷，运行新版 `Setup.exe` 即可。`tts_worker.py` 仍是 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`；语音随包文件校验、TTS 旧哈希接纳、非标 `assembly-hash.txt` 诊断与复检失败停止等 `.32` 线修复都在本版安装器中。
- **自动部署 `stage-runtime`**：向导写入并校验 `<DataRoot>\stage-runtime\` 的 `LilithStageHost.exe`（`4DEC00B0…`）与 WebView2 运行库；旧宿主可用于公开预览/展示，私下 `trial` 需新版宿主，旧宿主会明确返回 `host_unsupported`。安装器按清单原子覆盖这 5 个宿主相关文件；若你改过它们，请先自行备份。
- **未完成验收**：本版完成了源码/安装器兼容探测、内嵌载荷与整包校验、离线回归与连续性套件；**尚未**完成每个历史版本数据根的完整实机升级矩阵、安装器 GUI 全流程、完整语音分卷、第三方案件 Mod 全流程、全新裸机与数字签名。安装器未签名，可能出现「未知发布者」提示。详见 [CANDIDATE-VALIDATION.md](CANDIDATE-VALIDATION.md) 与 `PACKAGING-VALIDATION.md`。
