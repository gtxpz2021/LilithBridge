# 安装、升级与回退兼容性说明（v0.4.5 / v0.4.4 / v0.4.1 / v0.4 / .106 → v0.4.6）

- 产品目标产物 `LilithBridge.dll` SHA-256：`dc6550135e02fa5cc14106333d2ffac96220c3b5505754ec63db53ff48d19cef`（版本 `0.4.6` / 发布标签 `v0.4.6`）。
- 本版安装器（`0.1.4.30-v0.4.6.release.1`，`installer_schema: 18`）已将 `dc6550135e02fa5cc14106333d2ffac96220c3b5505754ec63db53ff48d19cef` 显式绑定到 `PersistentStateCompatibility.KnownCurrentReader`、`ReflectionWorkCompatibility.SupportsWork`，以及 `SupportsCompletedReceipt` / `SupportsRevisitReceipt` / `SupportsFinalReceipt`。因此反思回执的内容、未合并的数据库日志和转移锁都不会挡住本版升级；这些文件保持原样。`install-manifest.json` 的 `previous_plugin_hashes` 保留已发布的 `v0.4.5`（`7f44b518339f2449909092b3696deba67f34a0fc1bb2361b25328e541a52c090`）、`v0.4.4`（`9a5c6c8056dcdfafe807824dbb77dcd233a1291ad968e26b213070d406cff674`）、`v0.4.3`（`29dc4d8ac8efc8337480ae409bb5ed66e39300decffb6c5e6e9be4ff221f8cdd`）、`v0.4.2`（`1be326698ff78dfd8a3574f76c87aa81a5f025ac78a0b0a8851a518dec72f6c6`）、`v0.4.1`（`310561f95e5b7fdb916e03db90157635214253fd148816d5db7e9b41b1a817ea`）、`v0.4`（`ffe08b05eddca0ae3ef7c4be619b5974a472a7bf7990abff5e9b4a8d93bfc8df`）、`.106`（`2576304bf3d9fc5c1ed4db241a58b9b5b97d49efea69b4bce8266b1612a8a6a3`）及更早版本哈希。
- 老用户平滑升级与数据兼容：
  1. **不改写玩家记忆**：`v4-b1-continuity-v2.sqlite3`、`v4-reflection-*.json`、`v4-relationship-readings.json` 与 `sessions\generated-public-v1` 的字段契约与 `v0.4.5` 相同。更新插件不会静默清空笔记与记忆。
  2. **已装 `v0.4.1+` 语音包免重下**：运行 `LilithBridge-Setup-0.4.6-cn30-dc655013.exe` 即可。语音脚本仍是 `v0.4.5` 的 [`tts_worker.py`](optional/tts-worker/tts_worker.py)（SHA-256 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`）。`config.json` 里的密钥、登录态和开关保留。
  3. **分卷语音包继续通用**：`LilithBridge-VoicePack-v1.zip.001/.002` 与本版安装器放在同一文件夹即可直装。
  4. **没写完的反思**：先退出游戏再安装。下一回打开时，能正常收尾的会自己收尾；收不了的那一轮放下，不用处理。安装器不改这份记录，也不删数据库日志或转移锁。
- 回退时只换旧 DLL 不等于把数据也退回去。要回到更早版本，请同时使用与那个版本匹配的 `LilithBridgeData` 备份。
