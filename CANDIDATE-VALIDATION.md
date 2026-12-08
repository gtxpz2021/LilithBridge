本候选（0.5.0-beta / ed5e9ec7）在版本常量定稿为 `0.5.0-beta` 之后，用同一份编译产物完整通过了 `Verify-All.ps1 -IncludeSemanticAB` 与 `BugFixTests`：
- 产品 DLL：`LilithBridge.dll`（`0.5.0-beta`，SHA-256 `ed5e9ec7ef97c0c2875f2ff7783431f6f173f720b8de5565b37641e869d38f04`）
- 微舞台宿主机：`LilithStageHost.exe`（`.NET Framework 4.8 · x64`，0 警告 0 错误）
- 门禁通过清单：`eval.dll` 134 项、`FreezeCarryTests` 262 项、`DedupVerify`、`PerfBench`、`test_optional_recall_fixture` 3 项、静态清洁检查、语义几何单测 13 项、黄金对照基准（`5E15F27A...`）、真实 BGE 探针、以及 `BugFixTests` 288 项全绿（含 `R1.5` 与 `R4.5` 实机启动 `net48` `LilithStageHost.exe` 离屏渲染截帧与 3 秒闲置退出验证）。

安装器 `.31`（`0.1.5.31-v0.5.0-beta.1`）完成了静态身份核对、编译与内嵌载荷哈希验真，但未在全新裸机运行安装器 UI 实装验收。语音 worker 仍是 SHA-256 `ad563bd04e2d25de151f85d951ba200144f38ea3d63c1afe7d7b21e978092e7c`。
