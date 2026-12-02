# LilithBridge v0.4.6 · `dc655013`

面向官方游戏 **1.2.1 · Windows x64**。  
在 `v0.4.5` 的语音路由、按需记事和后台瘦身之上，**`v0.4.6` 重写了莉莉丝的内在底色与说话肌理，把思考高 / 低 / 关闭三档对齐，并修掉后台反思与日结积压。**

> [!IMPORTANT]
> **怎么安装、怎么升级（首次安装与老玩家无损覆盖通用）**
> - **已装 `v0.4.1+` 语音包的老玩家极速升级**：**无需重新下载 2.9 GB 的 `VoicePack` 分卷！** 只需下载约 55 MB 的 **`LilithBridge-Setup-0.4.6-cn30-dc655013.exe`** 双击运行。向导保留既有模型环境，更新 `LilithBridge.dll`。本版语音脚本与 `v0.4.5` 相同。
> - **首次安装本地语音（SenseVoice 听写 + 48kHz 莉莉丝原声）**：把通用分卷 **`LilithBridge-VoicePack-v1.zip.001`** 与 **`.002`** 跟 `Setup.exe` 放在**同一个文件夹里**直接运行即可——向导会在内存里跨分卷流式直装，**不用装压缩软件、不用手动解压合并、不占双倍磁盘空间**。
> - **绝对保留存档**：覆盖升级保留原有的 `LilithBridgeData`（含 `%APPDATA%\LilithAI`）、`config.json`、记忆库、笔记、`B1` SQLite、DeepSeek Key、ChatGPT 登录态与游戏原生存档。动手前请先**正常退出游戏**。没写完的一轮反思不会挡住安装。下一回打开游戏时，能正常收尾的会自己收尾；收不了的那一轮就放下，不用你处理。

---

## 一、这一版实际改了什么？

### 1. 内在底色与说话方式
走出原作终章之后，她可以冷脸拒绝恶意折辱，也可以在日常里犯懒、偏心。提示词清退了起手盖章（“这话我认 / 这个我收下 / 先说清楚”）、对仗定义（“那不叫 A，叫 B”）和守窗套话。日常用清亮口语和具体的小比方，长谈话只抓住一处，把下一句留给下一轮。

### 2. 思考高 / 低 / 关闭对齐
`messages[0]` 仍是跨档位同一段静态前缀。关闭思考时的默认采样改为 `0.85 / 0.95 / 0.22 / 0.15`，并收紧紧邻姿态锚点，减轻无思考时的尾词乱码，以及面对长输入时把分析整段吐进气泡。

### 3. 少复读，少把底噪当成气氛
提示词去掉容易被当成口头禅的习语；紧邻尾锚要求换掉刚用过的起手词和比方。聊天里的常规反思笔记和日结增加近期曝光降权，旧日结要和当前话题有足够字面相关才压过新日结。配套的感官侧车会滤掉单次、低重复的疑似轻叹，并对重复杯响做 10 分钟冷却。侧车不在这个安装包里，随 `sensory-sidecar` 仓库一起用。

### 4. 后台反思与日结不再卡死
引用多来源旧笔记生成关系理解或互动手艺时，版本印章会盖到那些笔记真正指向的原话上，不再误报 `source_version_changed` 然后把窗口留在 `partial_retry`。已经走完的残留任务可以在启动时自己收束。反思窗口往前走时，会裁掉已经被越过的 `RecentConsumed`，并跳过没有回复的失败空壳。日结积压超过 96 条时，单批从 48 条放到 80 条，间隔收到不超过 240 秒；追平后回到原来的长间隔。

---

## 二、发行文件说明

- **`LilithBridge-Setup-0.4.6-cn30-dc655013.exe`**：单文件一键安装／升级程序（纯文字聊天或已装过 `v0.4.1+` 语音包的老玩家**只下这一个即可**）。
- **`LilithBridge-VoicePack-v1.zip.001` / `.002` + `VOICEPACK-SHA256SUMS.txt`**：可选本地双向语音分卷整合包（共约 2.9 GB，与 `v0.4.1` 分卷完全通用；首次安装语音时与 `Setup.exe` 放同一文件夹即可免解压直装）。
- **`LilithBridge-installer-0.4.6-cn30-dc655013.zip`**：供旧版安装器在线检测与协议交接的更新包。
- **`LilithBridge-source-0.4.6-cn30-dc655013.zip`**：清洁 MIT 开源源码包（不含模型权重、私密配置及非 MIT 语料）。
- **`AGENTS.md`**：供玩家侧 AI 助手直接读取的排障、调优与 Vibecoding 二创手册。

详细安装与常见问题见 [安装与使用指南](NORMAL-USE.zh-CN.md)，升级兼容与热更新说明见 [升级与回退边界](UPGRADE-COMPATIBILITY.zh-CN.md)，遇到问题请附脱敏日志提交至 [问题反馈指南](FEEDBACK.zh-CN.md)。

---

## 三、技术更新明细与回归校验记录（开发者／进阶参考）

<details>
<summary>点击展开完整技术变更与本候选校验（相对 <code>v0.4.5 / 7f44b518</code>）</summary>

### 1. 人设、采样与防复读
- [PersonaDefaults.cs](src/LilithBridge/PersonaDefaults.cs)、[DeepSeekClient.cs](src/LilithBridge/DeepSeekClient.cs)、[SystemPromptSlim.cs](src/LilithBridge/SystemPromptSlim.cs)、[ConfigStore.cs](src/LilithBridge/ConfigStore.cs)、[ReplySanitizer.cs](src/LilithBridge/ReplySanitizer.cs)。
- 无思考默认采样：`DialogueNoThinkTemperature = 0.85`，`TopP = 0.95`，`FrequencyPenalty = 0.22`，`PresencePenalty = 0.15`。
- 常规笔记近期曝光降权 `-0.22`（有其他候选且没有语义计划时）。日结相关度低于 `0.18` 时不靠字面巧合压过新日结，重复曝光再降 `0.18`。

### 2. 反思窗口与日结
- [MemoryStore.Reflections.cs](src/LilithBridge/MemoryStore.Reflections.cs)：被引用笔记的原话补进版本印章，不扩大发给模型的 `evidence`。
- [ReflectionWindow.cs](src/LilithBridge/ReflectionWindow.cs)：`source_version_changed`、`target_withdrawn`、`correction_not_incorporated` 记入可消费原因。
- [MemoryStore.ReflectionRecovery.cs](src/LilithBridge/MemoryStore.ReflectionRecovery.cs)：`Result` 为空但各链已终态时，启动后直接收束。
- [MemoryStore.ReflectionScheduling.cs](src/LilithBridge/MemoryStore.ReflectionScheduling.cs)：越过游标的 `RecentConsumed` 删除；前部连续的无回复失败空壳不再占满 6 轮名额。
- [MemoryStore.Days.cs](src/LilithBridge/MemoryStore.Days.cs)、[BridgeController.cs](src/LilithBridge/BridgeController.cs)：未覆盖事件超过 96 条时单批 80 条，日结间隔钳制到 60–240 秒。
- 未写完的反思不挡升级。下一回启动时，能收尾的会收尾，收不了的放下。安装器不改写回执，已经保存的笔记和记忆都留着。数据库日志和转移锁也留在原地。

### 3. 本候选上实际跑过的门禁
- **产品 DLL**：`0.4.6`（SHA-256 `dc6550135e02fa5cc14106333d2ffac96220c3b5505754ec63db53ff48d19cef`）
- **`Verify-All.ps1` 全绿**：Release 0 错误、`eval.dll` 134 项、`FreezeCarryTests` 262 项、`DedupVerify`、`PerfBench`、`test_optional_recall_fixture` 3 项、静态清洁检查。
- `BugFixTests`、`test_tts_worker.py`、`test_stt_worker.py`、`test_semantic_geometry.py` 与语义黄金对照的全绿记录属于版本号修改前的业务提交 `9c658f4`。本候选只改了程序集版本和启动日志，这几项没有在 `dc655013` 上重跑。
- 安装器 `.30`（`0.1.4.30-v0.4.6.release.1`，`installer_schema: 18`）。语音 worker 哈希仍是 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`。
- 构建输入与哈希核对不等于安装、升级、界面或网络验证。候选未做实机安装验收。

</details>
