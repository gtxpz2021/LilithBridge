# 第三方与原作材料通知

| 实际材料 | 来源与证据 | 权利/用途边界 |
|---|---|---|
| `setup/story/first-game.collection.jsonl`，1794674字节 | `Lilith_Original_Corpus_20260826.zip`内`origins/first_game_all.jsonl`；hash、2076条记录一致性及包装别名说明见`setup/story/SOURCE.json` | 第一作原作脚本文本整理；不属于项目MIT，既有再分发授权证据为not_established。仅作用户选择后有限片段本地检索，不是用户相处记录 |
| `PersonaDefaults.cs`及产品常量内四段原作示例、作品与角色引用 | 当前源码25–29行的原作标注及作品名 | 原作部分权利保留；不虚构逐句脚本映射或额外许可 |
| `setup/Mono.Cecil.dll`，0.11.4 | 完整MIT许可`LICENSES/Mono.Cecil.txt`；官方版本许可来源 `https://github.com/jbevain/cecil/blob/0.11.4/LICENSE.txt` | 按其MIT许可保留版权和通知 |
| `setup/payload/stage-runtime/` 内 `Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll`、`WebView2Loader.dll`（1.0.2903.40） | Microsoft WebView2 SDK 官方 NuGet 包，许可全文见 `LICENSES/Microsoft.Web.WebView2.txt` | 仅用于独立进程 `LilithStageHost.exe`（.NET Framework 4.8）渲染断网桌角微舞台，不归入项目 MIT |
| 可选worker与锁文件说明 | `setup/optional/semantic-worker/NOTICE-REFERENCES.md`、`MODEL-ACQUISITION.md`；`setup/optional-recall/wheels.lock.json`等 | 普通单EXE内嵌Python、25个小wheel及10个小模型文件；thin更新ZIP内嵌Python与Mono加载链；BGE大权重及9个大wheel不内嵌。各依赖原有许可独立，来源记录不替代许可 |
| Mono 加载链（`setup/payload/mono/`，36 文件）：BepInEx 5.4.23.6 core、Doorstop 4.6.0 根文件、`BepInEx.cfg`、`BepInEx\unstripped_corlib` 4 个 BCL 覆盖 DLL、`LilithBridge.MonoPublicizer.dll`、9 个 System.Text.Json/BCL 依赖 | `tools/setup/loader-files-mono5.json`（36 条精确哈希 + provenance 段）与 `tests/hotfix6_20261216/release/REPORT.md` 记录来源；BepInEx 5.4.23.6 来自官方归档，BCL 覆盖层见下方说明 | 各自保留原有许可，不归项目 MIT；**BCL 覆盖层与 BepInEx 5 的许可/源码/通知范围尚未闭合，发行前需审阅；本版不声称已获再分发授权** |

语料来源说明按原README改写为相对文件名，没有复制历史本机输出路径。源README对第一作角色/说话人的高低置信判断仍只是整理推断；全部未核标记保持，不将它包装成已核实原作事实、执行分支或当前玩家经历。

本候选没有复制来源ZIP其余第二作文件、旧人格提示词、提取脚本、游戏可执行文件/素材、生成interop，或真实配置、存档、私人会话、凭据与追踪。公开动作须待协调线程确认本项具体来源/许可状态；当前没有上传或发布。

## cn19 本次实际增加的第三方准备材料

- 普通EXE中 `setup/offline-cache/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.769+32fb12f.zip` 原样固定官方归档（复用自旧包；**v0.5.2-beta 的 Mono 流程不使用该归档**，仅保留给旧 IL2CPP 参考/离线缓存兼容），34325441字节，SHA12f70b8d7489c0931de5dada591b0e2eb6dc9d16a17161fe15f4144912f8924f。BepInEx本身LGPL2.1-or-later；完整许可、上游32fb12f源码ZIP及来源收据在THIRD-PARTY-SOURCES/BepInEx。归档内Doorstop、CoreCLR、Interop/Cpp2IL等各自独立，不改称MIT；其全部通知/对应源码范围未独立闭合，准备候选未公开发布。thin更新ZIP不含该归档。
- Python3.12.10 NuGet原包含Python LICENSE与自带pip通知，普通EXE和thin更新ZIP均内嵌，归档SHA0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8，不归项目MIT。
- 普通EXE的25个小wheel逐项见INSTALL-NETWORK-INVENTORY.json，保留未改原wheel归档及其中通知；BGE的10个小配置/说明文件也逐项锁定，原ModelScope/HF同源。没有据此声称全部第三方许可均已单独核完。
- 专门源码ZIP不含上述第三方二进制、wheel或模型正文，仅另保留BepInEx上游源码及许可。原作语料仍只随安装候选，非MIT，授权状态不变。

## v0.5.2-beta Mono 新增第三方材料与待审阅事项

- **`setup/payload/mono/`（36 个文件）** 随 Setup/thin 分发，不进入 clean-source：
  - `BepInEx/core/` 18 个文件：BepInEx 5.4.23.6 与 Harmony/MonoMod/Mono.Cecil 等；`BepInEx/config/BepInEx.cfg`、`BepInEx/patchers/LilithBridge.MonoPublicizer.dll`、`BepInEx/plugins/` 9 个 `System.Text.Json` / BCL 依赖 DLL。BepInEx 5 原始归档记录：`bepinex5.zip`（BepInEx 5.4.23.6），SHA-256 `6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`（`loader-files-mono5.json` provenance）。
  - 根加载器：`winhttp.dll`、`.doorstop_version`、`doorstop_config.ini`（Doorstop 4.6.0 / BepInEx 5.4.23.6 发行包）。
  - `BepInEx/unstripped_corlib/` 4 个 BCL 覆盖 DLL：`System.dll`（2,637,824 B，SHA `eccc0d32dee5e2dd0c6fa224788c2cbea6bd754e89e7232a2c483a55c7822d58`）、`System.Core.dll`（1,113,088 B，SHA `f976f1a032bd762fa209b14956a7bec692872a859e0470943dffa7206f7924b4`）取自 **Unity 2022.3.14f1 的另一款游戏 BCL**；`System.Net.Http.dll`（282,624 B，SHA `dfbde8d80748d1f10305ad90f47bf61bd3f83f22e23b7b2156bb50444797fae9`）与 `Mono.Security.dll`（241,152 B，SHA `5f93c277e483aa257a1d2eca6249f94d08465d5bf6ddadf77e7f86ca99d1bd2f`）取自 **Unity 2021.3.45 官方 corlibs**；编译引用为 `corlibs-2021.3.45`。
  - **待审阅声明**：该 BCL 覆盖组合已在迁移后的真实游戏上验证可用（实机日志与迁移记录见 `tests/hotfix6_20261216/release/REPORT.md`），但 **其 provenance 与再分发许可尚未完成法务审阅，发行前必须确认；本版不声称已获再分发授权**。若需要统一 BCL 版本，应重新验证布局，本次不擅自替换。
  - 编译引用源：`corlibs-2021.3.45.zip`（5,829,020 B，SHA-256 `0f4f725b6d02aa58be3c22a43ccc4675733fde3223a5f09ba243041f0b170b6b`，Unity 2021.3.45 官方 corlibs）；运行期 overlay 的 `System.dll` / `System.Core.dll` 实际取自 Unity 2022.3.14f1 BCL（4.6.57.0），因为官方 2021.3.45 `System.dll` 在 Mono 游戏中缺 `System.Native`。该跨版本替换是布局能在真实游戏运行的原因，也是许可待审阅的核心。
- **BepInEx 5.4.23.6 / Doorstop 4.6.0 / Harmony / MonoMod / System.Text.Json 依赖**：各自保留原有许可，不归项目 MIT。仓库现有 `THIRD-PARTY-SOURCES/BepInEx/` 保存的是旧 BepInEx 6（32fb12f）LGPL 文本与源码；**BepInEx 5.4.23.6 及其他随包二进制对应的许可文本、精确版本/源码与通知范围尚未随包闭合**，属于发行前未决项。
- **`LilithBridge.MonoPublicizer.dll`**：项目自有 BepInEx 5 preloader patcher（只公开方法/类型，不公开字段）；随包分发，源码/构建来源应随发行材料保留。
- **旧 IL2CPP 加载器材料**：仍保留在 `loader-files-mono5.json` 的 `old_il2cpp` 与离线缓存中，仅用于旧安装识别、备份与兼容参考；Mono 流程不安装。旧游戏用户继续使用 `v0.5.1-beta`。
