# 安装、升级与回退兼容性说明（v0.4.6 / v0.4.5 / v0.4.4 / v0.4.1 / v0.4 / .106 → v0.5.0-beta）

- 产品目标产物 `LilithBridge.dll` SHA-256：`ed5e9ec7ef97c0c2875f2ff7783431f6f173f720b8de5565b37641e869d38f04`（版本 `0.5.0-beta` / 发布标签 `v0.5.0-beta`）。
- 本版安装器（`0.1.5.31-v0.5.0-beta.1`，`installer_schema: 18`）已将 `ed5e9ec7ef97c0c2875f2ff7783431f6f173f720b8de5565b37641e869d38f04` 显式绑定到 `PersistentStateCompatibility.KnownCurrentReader`、`ReflectionWorkCompatibility.SupportsWork`，以及 `SupportsCompletedReceipt` / `SupportsRevisitReceipt` / `SupportsFinalReceipt`。因此反思回执的内容、未合并的数据库日志和转移锁都不会挡住本版升级；这些文件保持原样。`install-manifest.json` 的 `previous_plugin_hashes` 保留已发布的 `v0.4.6`（`dc6550135e02fa5cc14106333d2ffac96220c3b5505754ec63db53ff48d19cef`）、`v0.4.5`（`7f44b518339f2449909092b3696deba67f34a0fc1bb2361b25328e541a52c090`）、`v0.4.4`、`v0.4.3`、`v0.4.2`、`v0.4.1`、`v0.4`、`.106` 及更早版本哈希。
- 老用户平滑升级与数据兼容：
  1. **不改写玩家记忆**：`v4-b1-continuity-v2.sqlite3`、`v4-reflection-*.json`、`v4-relationship-readings.json` 与 `sessions\generated-public-v1` 的字段契约与 `v0.4.6` 相同。更新插件不会静默清空笔记与记忆。
  2. **自动部署桌角微舞台运行环境**：向导会在 `<DataRoot>\stage-runtime\` 写入并校验 `LilithStageHost.exe`（`.NET Framework 4.8`）及 `Microsoft.Web.WebView2` 运行库（共约 833 KB），不向 `BepInEx\plugins\` 放任何 WebView2 DLL，也不要求用户额外安装 `.NET 6 Desktop Runtime`。
  3. **已装 `v0.4.1+` 语音包免重下**：运行 `LilithBridge-Setup-0.5.0-beta-cn31-ed5e9ec7.exe` 即可。语音脚本仍是 `v0.4.5/v0.4.6` 的 [`tts_worker.py`](optional/tts-worker/tts_worker.py)（SHA-256 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`）。`config.json` 里的密钥、登录态和开关全部保留，新增的 `embodied.*` 段缺省自动启用且可随时逐项关闭。
  4. **分卷语音包继续通用**：`LilithBridge-VoicePack-v1.zip.001/.002` 与本版安装器放在同一文件夹即可直装。
  5. **没写完的反思**：先退出游戏再安装。下一回打开时，能正常收尾的会自己收尾；收不了的那一轮放下，不用处理。安装器不改这份记录，也不删数据库日志或转移锁。
- 回退时只换旧 DLL 不等于把数据也退回去。要回到更早版本，请同时使用与那个版本匹配的 `LilithBridgeData` 备份。
