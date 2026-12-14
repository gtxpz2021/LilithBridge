# 候选校验记录（v0.5.1-beta · `3cc476c9`）

本候选（`0.5.1-beta` / `3cc476c9`）以最终发行产物 `LilithBridge.dll` 完成了构建、全量离线门禁、WebView2 离屏验收与安装器离线兼容探测。最终产物：`LilithBridge.dll` SHA-256 `3cc476c9cde5f5b8c7cdf108177eed84dcde7d670706842e8c57b0bc61c1170a`（5,518,848 B）；`LilithStageHost.exe` SHA-256 `4DEC00B0A0213C3950AD771B9490E63B7F85F6C6A94BDB8592D7FB04B07A8EF2`（152,576 B，`.NET Framework 4.8 · x64`）；`LilithBridge.pdb` 999,560 B（`246f9491…`）；`LilithBridge.deps.json` 与候选一致（`4acc6df9…`）。

## 1. 构建与门禁

- 构建：`LilithBridge.csproj` Release 0 错误 / 10 个既有警告；`LilithStageHost.csproj` Release 0 错误 / 1 个警告。
- **`Verify-All.ps1 -IncludeSemanticAB`（同一 `3cc476c9`）全部通过**：
  - `eval.dll`：**134/134**（`tests/eval_data_copy`，817 文件，`auth=0 / http=0`）；
  - `FreezeCarryTests`：**262/262**；
  - `DedupVerify`：全部 PASS（13 条）；`PerfBench`：exit 0、无 tripwire；
  - `test_optional_recall_fixture`：**3/3**；
  - 静态清洁与 LF 检查：`STATIC_CLEANLINESS_OK`；
  - 语义几何单测：**13/13**；Golden A/B：`all_hard_gates_passed`（68 records / 36 queries；required recall@3=1.0；all-queries 0.97222）；
  - 真实 BGE 探针：`real_bge_probe_completed`（`self_angle_pass=true`，15 queries，model revision `7999e1d3…`）；
  - 总计 `ALL VERIFICATION GATES PASSED`，exit 0（约 75 s）；证据：`tests/hotfix5_20261214/verify_all/verify-all.log`。
- **连续性套件（日用配置）**：**242/242**（含 20 项 HostFix；0 在线模型调用；在 `3cc476c9` 上运行）。
- **连续性套件（不注入日用配置）**：**174/174**（同一二进制，验证日用配置外的默认读取不会改变既有流程）。
- **BugFix 回归**：**513/513**；其中 **Eval 132/132**（synthetic seed 口径，`auth=0/http=0`）与 **Freeze 262/262**（均在同一 `3cc476c9` 上运行）。
- **WebView2 离屏试用 `R3TrialLab`**：**18/18**（`3cc476c9` + 新宿主 `4DEC00B0`，旧宿主 `CC4FA35A` 兼容；`R3.H1_DefaultOnExplicitOff` 覆盖默认开启、显式关闭、参数拒绝；全部离屏，不启动游戏）。
- **Eval 132 与 134 的口径**：`eval.dll` 有两条依赖真实快照的条件检查；synthetic seed 跳过两条得到 132；`eval_data_copy` 触发两条得到 134。两者产品代码相同、`auth=0/http=0`。发行元数据采用 Verify-All 的 134，不混用。
- **默认值、迁移与游戏内开关的专项覆盖（BugFix 新增 3 项）**：
  - `R2.1`：空配置读取后，10 个 `dialogue` 默认值、`room_trial_enabled`、看屏、B1 三件套、`memory.derived_write_enabled` 与按需回看均开启，`save_frames` 默认关闭；显式 `false/off` 与 `hybrid` 仍按配置生效；`b1.*` 缺键回退、旧别名 `retrospective_development_enabled`、`meta.review_context_mode` 与 `review_context` 的优先级均被覆盖；`ExpressionYieldToolEnabled` 保持关闭。
  - `R2.1b`：旧配置首次 `Refresh` 迁移补齐新默认；旧模板 `vision`/旧 `revisit` 被打开；provider 与未知键保留；写入 `config.json.before-daily-defaults-v1.bak`、marker 与 `meta.daily_defaults_version = 1`；旧 `meta.review_context_mode` 保留，`review_context` 对象优先。
  - `R2.1c`：显式 B1/review/memory/其他 daily/room/history 选择在迁移后保留；迁移后看屏与重看关闭不会被再次打开，即使 marker 文件被删而配置 meta 版本仍在。
  - `R2.1d`：`SetDailyCapability` 的看屏/B1/按需回看持久化、B1 开启时同时打开后台反思与主动只读、review `off/request → on_demand`、无关键保留、刷新后写 marker；并静态锁定「对话过程」页按钮与 `ToggleDailyCapability` 接线。真实 Unity 按钮点击与布局仍未实机验收。
  - `DW1a/DW1b`：`NormalUseSetup.Recommend` 补齐 B1 enabled/reflection/proactive、派生写入、按需回看、10 个日用开关与 `room_trial_enabled`，同时保留已有显式关闭、`off`、`hybrid` 选择。
  - `R3.1` / `R3TrialLab`：`EmbodiedRoomTrialEnabled` 默认开启；显式 `false` 仍隐藏 `trial` 并拒绝其参数；旧宿主返回 `host_unsupported`，不回退到 `present`。
- **配置刷新修复的证据**：同源探针在修复前 1 Hz 配置刷新下 587 次调用出现 11 次误判，修复后 647 次调用 **0 次误判**；最终 `3cc476c9` 上另有 `HostFix.ConfigRefresh.NoOpStable` 与 `HostFix.ConfigRefresh.RealChangePublishes` 两项回归通过。独立探针本身未在最终二进制上重新运行。

## 2. 真实窗口/实机验收的覆盖范围

- **隔离真实窗口验收**（真实 DeepSeek Flash，独立数据根；在同一代码线的前一版热修上完成）：新数据根第一条普通消息正常；4,037 字 / 11,954 B 长稿完整拆读并引用了旧 3,200 字截断点后的结尾；真实原生触碰后 `after_intimate` 正常交付 29 字主动发言；隔离验收前后日用数据 68,107 文件清单哈希不变、`config.json` 哈希不变。
- **本轮最终 `3cc476c9` 未再启动游戏窗口复验**。最终产物通过的是全量离线门禁、WebView2 离屏验收、配置竞态/来源竞态探针与安装器兼容探针；看屏/B1/按需回看的默认开启与三个新按钮的 Unity 内真实点击、布局与手感仍需实机确认。
- 本机真实使用记录中，较早构建曾真实执行 `inspect` 读旧作全文、重启后重新 `inspect creations` 并 `present`；也出现过只 `preview` 首帧、未 `inspect`/`trial` 因而不知道结局的情况。本轮据此修复改版全文读取与首帧提示；相关 live 记录覆盖的是较早构建，不是最终 `3cc476c9`。

## 3. 安装器与升级兼容性

- 安装器 `.34`（`0.1.5.34-v0.5.1-beta.2`，`installer_schema: 19` / `min_installer_schema: 19`）已在干净副本完成构建与身份校验；`release-profile.json`、`install-manifest.json` 与兼容绑定均指向 `3cc476c9`。`install-manifest.json` 的 `id` 为 `lilithbridge-0.5.1-beta-3cc476c9`；`previous_plugin_hashes` 保留 v0.4.0–v0.5.0-beta、社区热修 `.32`，并加入上一份本地 `.33`（`6281e9c5…`）。
- **旧安装器统一交接**：v0.4.1–v0.5.0、`.32`、`.33` 的安装器 schema 为 18，其冻结的兼容白名单无法认识新目标哈希；本版把最低 schema 提到 19，旧安装器点「检查项目更新」时会下载本版更新包并交接给 `.34` 安装器。v0.4.0 旧更新检查只接受 prerelease，因此本版 Release 应保持 prerelease 标记；直接下载 Setup 不受影响。
- **Work / 回执兼容**：`3cc476c9` 已同时绑定 `KnownCurrentReader`、`CurrentWorkReader`、`SupportsWork` 与回执判断；v0.4.0–v0.4.5 的 Work 已补入支持。net48 兼容探针检查了：v0.4.0–v0.5.0 的旧 Work、真实旧备份 `pre-v43-20261202-1906`（`Source` 为 `reflection_generated_public_v1` 对象）、显式重访的空 `Window` 与 `Purpose`/`RevisitContext`、`DeferOrdinary`、`LastRevisitCompletion` 等完成回执；同时确认未知哈希仍拒绝。非空 `PendingIntents` / `ImportedTransfers` 仍要求复核，不会被静默丢弃。
- **旧安装器 handoff 离线回放**：用旧 `.31` 与 `.33` 安装器（schema 18）对本版 `.34` 更新包执行 `ParseReleaseMetadata`、`StagePlugin`、`InstallerHandoff.Prepare` 与 `Validate`：两者都在 `StagePlugin` 返回 `LBWIZ_INSTALLER_UPDATE_REQUIRED`，随后成功生成可验证交接计划（min=19、config=1），新 `.34` 安装器的 `Accept` 能读取该计划与会话。v0.4.0 旧更新检查只在 prerelease 时选中本版，因此 Release 须标 prerelease。证据：`tests/hotfix5_20261214/installer_probe/handoff_matrix.log`、`v04_prerelease.log`。
- **隔离安装器核心流程**：复制游戏目录（不含 `LilithBridgeData`），放入 v0.5.0 旧插件（`ed5e9ec7…`）与合成旧数据根（旧配置、真实形状的旧 Work、正确 `application_id` 的 B1 SQLite、`-wal`/`-shm`、转移锁、生成目录）；运行 `.34` 安装器 `WizardCore.Execute`（仅插件、不配置、不联网）后，插件替换为 `3cc476c9`，`stage-runtime` 部署 `4DEC00B0`，配置/Work/B1/WAL/SHM/锁/生成目录逐项哈希不变，`ConfigurationSaved=false`。证据：`tests/hotfix5_20261214/installer_probe/flow_install.log`。该测试覆盖安装器核心逻辑，不等同于 GUI 全流程。
- 打包阶段已通过单文件安装包的内嵌载荷身份校验（编译期哈希字面量与内嵌载荷一致、条目与 ZIP CRC 校验、产品 DLL 为 `3cc476c9…`、清单 id 为 `lilithbridge-0.5.1-beta-3cc476c9`）；`PUBLIC-FILES.json` / `PACKAGE-FILES.json` 清单校验、thin 更新包与 clean-source 压缩包 CRC 校验以 `release-build\BUILD-RESULT.json`、`github-upload\release-assets\SHA256SUMS.txt` 与 `PACKAGING-VALIDATION.md` 为准（本地发行目录，不入包）。
- 持久状态/反思 Work 兼容绑定按源码静态审阅与 net48 探针更新：`3cc476c9` 加入全部已知目标列表；`6281e9c5`、`ed5e9ec7`、`3b1c5222` 保留；v0.4.0–v0.5.0 的 Work 读取已补齐。**未完成从每个历史版本到本版的完整实机升级矩阵**；兼容性为静态审阅 + 回归/安装器身份与载荷校验 + 离线兼容探针，不是全版本实跑。
- `stage-runtime` 由安装器自动部署为 `4DEC00B0`（5 个主要文件 + 清单，约 938 KB）；旧宿主可用于预览/展示，`trial` 在旧宿主上明确返回不支持。
- 语音包继续复用 `v1` 分卷；`tts_worker.py` SHA-256 仍为 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`；安装器包含 `.32` 线的语音随包文件校验/诊断改进。
- **未做**：安装器 GUI 全流程、完整语音大分卷安装、第三方 Mod 全流程、全新裸机实装、每个历史版本数据根的真实升级；安装器未签名。此前 `.32` 线的安装器组件探针不等同于 `.34` 的完整 GUI 验收。

## 4. 许可与边界

- 项目自有 C# 插件、Python worker、安装工具与文档采用根目录 MIT 许可；随包第一作整理语料及第三方模型/组件保留各自权利，原作语料许可状态为 **`not_established; non-MIT`**，不得写成 MIT。大型权重、私人配置、非 MIT 语料不进入源码包。
- 已确认的设计边界：画面/截图与原文不跨轮保留；`[小房间近期查阅]` 约 3 个用户轮后失效、重启清空；`trial` 每轮最多 4 次房间调用、`wait` ≤2 秒、引用不跨轮、约 90 秒闲置回收；无跨重启制作台账、无自动趣味评分；危机兜底按决定未加；真实 QQ/浏览器/非激活窗/IME/Shift+Enter 未逐项实机验收；4–5 万字真实模型请求质量/延迟未测；看屏的真实窗口取图、敏感前台拒绝与新按钮布局未实机验收。
- 一起看、小工作台、临时表达/`express_and_continue` 等仍保持默认关闭或实验状态；自动随机截图仍关闭；本地语音与语义召回由安装器按勾选组件启用。
- 本轮为本地发行准备：未 commit、未 tag、未 push、未发布；发布时机与 GitHub 上传由作者决定。

## 5. 主要证据位置

- `tests/hotfix5_20261214/verify_all/verify-all.log`
- `tests/hotfix5_20261214/runs/continuity_daily_final`（日用配置 242）与 `runs/continuity_default_final`（默认读取 174）
- `tests/hotfix5_20261214/runs/regression_final`（BugFix 513 + Eval 132 + Freeze 262）
- `tests/hotfix5_20261214/runs/trial_final`（WebView2 18/18）
- `tests/hotfix5_20261214/installer_probe/`（net48 兼容探针、旧安装器 handoff 回放）
- `tests/hotfix3_20261214/suite/`（本轮更新后的连续性/HostFix 测试源）
- `release-v0.5.1-beta/release-build/`、`github-upload/`（打包后生成）
