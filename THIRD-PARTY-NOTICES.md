# 第三方与原作材料通知

| 实际材料 | 来源与证据 | 权利/用途边界 |
|---|---|---|
| `setup/story/first-game.collection.jsonl`，1794674字节 | `Lilith_Original_Corpus_20260826.zip`内`origins/first_game_all.jsonl`；hash、2076条记录一致性及包装别名说明见`setup/story/SOURCE.json` | 第一作原作脚本文本整理；不属于项目MIT，既有再分发授权证据为not_established。仅作用户选择后有限片段本地检索，不是用户相处记录 |
| `PersonaDefaults.cs`及产品常量内四段原作示例、作品与角色引用 | 当前源码25–29行的原作标注及作品名 | 原作部分权利保留；不虚构逐句脚本映射或额外许可 |
| `setup/Mono.Cecil.dll`，0.11.4 | 完整MIT许可`LICENSES/Mono.Cecil.txt`；官方版本许可来源 `https://github.com/jbevain/cecil/blob/0.11.4/LICENSE.txt` | 按其MIT许可保留版权和通知 |
| `setup/payload/stage-runtime/` 内 `Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll`、`WebView2Loader.dll`（1.0.2903.40） | Microsoft WebView2 SDK 官方 NuGet 包，许可全文见 `LICENSES/Microsoft.Web.WebView2.txt` | 仅用于独立进程 `LilithStageHost.exe`（.NET Framework 4.8）渲染断网桌角微舞台，不归入项目 MIT |
| 可选worker与锁文件说明 | `setup/optional/semantic-worker/NOTICE-REFERENCES.md`、`MODEL-ACQUISITION.md`；`setup/optional-recall/wheels.lock.json`等 | 普通单EXE内嵌Python、25个小wheel及10个小模型文件；thin更新ZIP内嵌Python与Mono加载链；BGE大权重及9个大wheel不内嵌。各依赖原有许可独立，来源记录不替代许可 |
| Mono 加载链（`setup/payload/mono/`，36 文件）：BepInEx 5.4.23.6 core、Doorstop 4.6.0 根文件、`BepInEx.cfg`、`BepInEx\unstripped_corlib` 4 个 BCL 覆盖 DLL、`LilithBridge.MonoPublicizer.dll`、9 个 System.Text.Json/BCL 依赖 | `tools/setup/loader-files-mono5.json`（36 条精确哈希 + provenance 段）；逐文件许可/来源映射见 `THIRD-PARTY-SOURCES/MonoLoader/README.md`；BepInEx 5 与 Doorstop 源码及许可见 `THIRD-PARTY-SOURCES/BepInEx5/`、`THIRD-PARTY-SOURCES/UnityDoorstop/` | BepInEx 5、HarmonyX、MonoMod、Mono.Cecil、.NET 依赖为 MIT；**Doorstop 4.6.0 为 LGPL-2.1（源码已随附）**；各自保留原许可，不归项目 MIT。**4 个 BCL 覆盖 DLL 的再分发许可仍未确认**，见下方说明 |

语料来源说明按原README改写为相对文件名，没有复制历史本机输出路径。源README对第一作角色/说话人的高低置信判断仍只是整理推断；全部未核标记保持，不将它包装成已核实原作事实、执行分支或当前玩家经历。

本候选没有复制来源ZIP其余第二作文件、旧人格提示词、提取脚本、游戏可执行文件/素材、生成interop，或真实配置、存档、私人会话、凭据与追踪。

## 旧 IL2CPP 准备材料（历史）

- 旧版 Setup 中 `setup/offline-cache/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.769+32fb12f.zip` 原样固定官方归档（自 v0.5.3-beta 起，Setup 与更新 ZIP 均不含此二进制归档，仍保留迁移校验摘要），34325441字节，SHA `12f70b8d7489c0931de5dada591b0e2eb6dc9d16a17161fe15f4144912f8924f`。BepInEx 6 为 LGPL-2.1；完整许可、上游 `32fb12f` 源码ZIP及来源收据在 `THIRD-PARTY-SOURCES/BepInEx/`。归档内 Doorstop 4.5.0、CoreCLR、Il2CppInterop/Cpp2IL 等各自独立，其完整通知/对应源码范围仍未逐项闭合；thin更新ZIP不含该归档。该归档与本次 Mono 加载链的许可闭合是两件事，不能互相替代。
- Python3.12.10 NuGet原包含Python LICENSE与自带pip通知，普通EXE和thin更新ZIP均内嵌，归档SHA `0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8`，不归项目MIT。
- 普通EXE的25个小wheel逐项见 `INSTALL-NETWORK-INVENTORY.json`，保留未改原wheel归档及其中通知；BGE的10个小配置/说明文件也逐项锁定，原ModelScope/HF同源。没有据此声称全部第三方许可均已单独核完。
- 专门源码ZIP不含上述第三方二进制、wheel或模型正文；保留第三方上游源码、许可与来源记录。原作语料仍只随安装候选，非MIT，授权状态不变。

## v0.5.4-beta Mono 加载链的许可闭合与剩余边界

**已补齐（2026-12-16）：**

- **BepInEx 5.4.23.6**：官方 `v5.4.23.6` 的 LICENSE 是 **MIT**（Copyright (c) 2018 Bepis），不是 LGPL。随附 `LICENSES/BepInEx-5.4.23.6-MIT.txt`、`BepInEx.Harmony` 子模块 MIT 文本，以及 `THIRD-PARTY-SOURCES/BepInEx5/BepInEx-5.4.23.6-source.zip`（`v5.4.23.6` commit `4865251c…` + 子模块 `d4cdcb4c…`，未修改源码）和 `SOURCE-RECEIPT.json`。原始归档 `bepinex5.zip` 的 SHA-256 `6c57a714…` 与来源见收据。
- **UnityDoorstop 4.6.0（Doorstop 4）**：**LGPL-2.1**（Copyright (c) 2020 NeighTools）；随附 `LICENSES/UnityDoorstop-LGPL-2.1.txt`、`THIRD-PARTY-SOURCES/UnityDoorstop/UnityDoorstop-1c3ece1-source.zip`（`v4.6.0` commit `1c3ece1f…`）与 `SOURCE-RECEIPT.json`。该源码即 `winhttp.dll`（`0f3939…`）对应版本；`doorstop_config.ini` 与 `.doorstop_version` 为发行配置/版本标记。
- **HarmonyX 2.9.0**（MIT，commit `31d794f3…`）、**MonoMod 22.1.29.1**（MIT，commit `68cf2312…`）、**Mono.Cecil 0.10.4**（MIT，commit `98ec890d…`）与 **9 个 .NET companion DLL**（MIT；版本 `Microsoft.Bcl.AsyncInterfaces` 6.0.0、`System.Buffers` 4.5.1、`System.Memory` 4.5.4、`System.Numerics.Vectors` 4.5.0、`System.Runtime.CompilerServices.Unsafe` 6.0.0、`System.Text.Encodings.Web` 6.0.0、`System.Text.Json` 6.0.10、`System.Threading.Tasks.Extensions` 4.5.4、`System.ValueTuple` 4.5.0）：许可文本已放入 `LICENSES/`，版本与精确文件映射见 `THIRD-PARTY-SOURCES/MonoLoader/README.md`。
- **`LilithBridge.MonoPublicizer.dll`**：项目自有 BepInEx 5 preloader patcher（当前基线只公开方法/类型，不公开字段）；按项目 MIT 处理，源码在 `tools/mono-publicizer/`，二进制与哈希在 `loader-files-mono5.json` 中固定。

**仍未闭合（不能因“验证可用”视为已清）：**

- **`BepInEx\unstripped_corlib` 的 4 个 BCL 覆盖 DLL**：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用为 `corlibs-2021.3.45`。该组合已在迁移后的真实游戏上验证可用，但 **其 provenance 与再分发许可尚未完成法务审阅；本版不声称已获再分发授权**。若需要统一 BCL 版本，应重新验证布局，本次不擅自替换已验证组合。
- **旧 BepInEx 6 IL2CPP 归档**：v0.5.3-beta 已移除该离线二进制缓存，Mono 流程不下载；其 LGPL-2.1 文本与上游源码已有，但归档内 Doorstop 4.5.0、CoreCLR、Il2CppInterop/Cpp2IL 等随组件通知尚未全部逐项闭合。
- **原作语料与角色材料**：`setup/story/first-game.collection.jsonl`（第一作 2076 条脚本整理）与 `PersonaDefaults.cs` 中的原作示例/角色引用仍不归项目 MIT；既有再分发授权证据为 `not_established`。
- **可选语音包/模型**：SenseVoice、Qwen3-TTS、FlashSR、audiocpp_server、BGE 及 wheel 各有独立许可或模型条款；本仓库的 MIT 不覆盖它们，也未在本轮完成逐项法务核对。

**更正说明：** 此前文档把 BepInEx 5.4.23.6 写成“BepInEx 项目为 LGPL2.1-or-later”，这是把旧 BepInEx 6（IL2CPP）的许可证误套到 BepInEx 5 上。现已更正：BepInEx 5.4.23.6 为 MIT；Doorstop 4.6.0 为 LGPL-2.1；旧 BepInEx 6 be.769 为 LGPL-2.1。v0.5.2-beta 已发布的 Setup / thin / source 二进制（`a128b99d…` / `40895378…` / `a59346f0…`）未重新打包，其内嵌文档是构建时快照；本文与 Release 的 [许可与源码补充包](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-Licenses-0.5.2-beta.zip) 记录了该次更正。本版另附 LilithBridge-Licenses-0.5.4-beta.zip。
