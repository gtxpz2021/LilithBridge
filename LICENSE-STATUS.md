# 许可与随包原作语料

LilithBridge作者有权许可的自有源码、工具与文档采用根目录MIT License（Copyright (c) 2026 gtxpz2021）。MIT不覆盖原作文本、角色、剧情或第三方组件，仅覆盖作者有权许可部分。

当前安装包随附 `setup/story/first-game.collection.jsonl`：第一作《The NOexistenceN of you AND me》脚本文本整理库，2076条/18脚本，原作文本不属于项目MIT源码。语料正文仅随安装包提供，不包含在公开仓库及专门源码 ZIP 中；仓库中的来源说明见 `tools/setup/story/README.md` 与 `SOURCE.json`。该文件保留未核说话人、未知分支和脚本顺序非执行图等标记，包装层人工别名不冒充原作词句或玩家经历。

既有语料整理manifest记载原作再分发许可未建立（not_established）；源文件与当前整理记录之间的来源一致性已核实，不等于新增再分发授权。冻结身份文件中的 `published: false` 等字段记录的是当时准备状态，并非当前 GitHub 发布状态。不将这项许可证据缺口写成已闭合，也不据项目MIT覆盖原作。没有纳入第二作、旧人格提示词或完整来源ZIP。

`src/LilithBridge/PersonaDefaults.cs` 内嵌的四段原作示例、两部作品/角色引用及相应编译常量也保留原作权利，不归项目MIT。

Mono.Cecil 0.11.4保留MIT全文。普通单EXE另内嵌Python、固定BepInEx、25个小wheel与10个小模型文件；thin更新ZIP内嵌Python与Mono加载链。第三方均保留各自许可，不归项目MIT。游戏本体和旧版生成interop不分发。

## v0.5.3-beta Mono 加载链的许可状态

**已补齐（2026-12-16）**，逐文件映射见 `THIRD-PARTY-SOURCES/MonoLoader/README.md`：

- **BepInEx 5.4.23.6（core 与 `BepInEx.Harmony` 子模块）**：**MIT**。官方 `v5.4.23.6` 的 `LICENSE` 是 “MIT License, Copyright (c) 2018 Bepis”，不是 LGPL；`BepInEx.Harmony` 子模块也是 MIT。已随附完整许可文本（`LICENSES/BepInEx-5.4.23.6-MIT.txt`、`LICENSES/BepInEx.Harmony-MIT.txt`）、精确源码归档（`THIRD-PARTY-SOURCES/BepInEx5/BepInEx-5.4.23.6-source.zip`：tag `v5.4.23.6` commit `4865251c…` + 子模块 commit `d4cdcb4c…`）与来源收据。
- **UnityDoorstop 4.6.0（Doorstop 4，`winhttp.dll` 等）**：**LGPL-2.1**（Copyright (c) 2020 NeighTools）。已随附 `LICENSES/UnityDoorstop-LGPL-2.1.txt`、对应源码 `THIRD-PARTY-SOURCES/UnityDoorstop/UnityDoorstop-1c3ece1-source.zip`（tag `v4.6.0` commit `1c3ece1f…`）与来源收据。Doorstop 以独立加载 DLL 形式与 BepInEx/插件一同分发，源码和许可可从同一 Release/本仓库取得。
- **HarmonyX 2.9.0、MonoMod 22.1.29.1、Mono.Cecil 0.10.4**：均为 **MIT**；许可文本已放入 `LICENSES/`，上游版本/commit 与文件映射见 `MonoLoader/README.md`。（BepInEx 5 README 列的是 MonoMod v21.12.13.01，但实际随包 DLL 的程序集/文件版本是 **22.1.29.1**，与 BepInEx.Harmony 的 `HarmonyXInterop` 引用一致；以实际二进制版本为准。）
- **9 个 .NET companion DLL**：`System.Text.Json` 6.0.10、`System.Text.Encodings.Web` 6.0.0、`Microsoft.Bcl.AsyncInterfaces` 6.0.0、`System.Runtime.CompilerServices.Unsafe` 6.0.0、`System.Buffers` 4.5.1、`System.Memory` 4.5.4、`System.Numerics.Vectors` 4.5.0、`System.Threading.Tasks.Extensions` 4.5.4、`System.ValueTuple` 4.5.0；均为 **MIT**，许可文本见 `LICENSES/dotnet-runtime-MIT.txt`，实际解析版本见 `src/LilithBridge/obj/Mono/project.assets.json`。
- **`LilithBridge.MonoPublicizer.dll`**：项目自有 BepInEx 5 preloader patcher（当前基线只公开方法与类型，不公开字段），按项目 MIT 处理；源码在 `tools/mono-publicizer/`，其二进制与哈希固定在 `tools/setup/loader-files-mono5.json`。

**仍然未决（不因“已验证可用”而视为许可已清）：**

- **`BepInEx\unstripped_corlib` 的 4 个 BCL 覆盖 DLL**：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用为 `corlibs-2021.3.45`。该组合已在迁移后的真实游戏上验证可用，但 **跨版本 BCL 的 provenance 与再分发许可尚未完成法务审阅；本版不声称已获再分发授权**。若要求统一版本，需重新验证布局，不作为本次擅自替换。
- **旧 BepInEx 6（IL2CPP）归档**：`THIRD-PARTY-SOURCES/BepInEx/` 保存旧 BepInEx 6 `32fb12f` 的 LGPL-2.1 文本与上游源码；v0.5.3-beta 已从安装包移除旧二进制缓存，保留迁移校验摘要，归档内 Doorstop 4.5.0、CoreCLR、Il2CppInterop/Cpp2IL 等随组件通知尚未逐项闭合。它不能与 BepInEx 5 的 MIT 混为一谈。
- **原作语料与角色材料**：`setup/story/first-game.collection.jsonl` 与 `PersonaDefaults.cs` 中的原作示例保留原作权利，既有再分发授权证据为 `not_established`（详见上文）。
- **可选语音包与模型权重**：SenseVoice、Qwen3-TTS、FlashSR、audiocpp_server、BGE 与各 wheel 有自己的许可/模型条款；本仓库 MIT 不覆盖，本轮未逐项完成法务核对。
- 安装器与发行包未签名；以上未决事项不因"已验证可用"而视为许可已清。

> 更正：此前 `v0.5.2-beta` 文档曾把 BepInEx 5.4.23.6 写成 “LGPL2.1-or-later”，并把 BepInEx 5 与旧 BepInEx 6 混在一起。现更正为：**BepInEx 5.4.23.6 = MIT；Doorstop 4.6.0 = LGPL-2.1；旧 BepInEx 6 = LGPL-2.1**。v0.5.2-beta 已发布的 Setup/thin/source 资产未重打包（内嵌文档是构建时快照）；Release 另附 [许可与源码补充包 `LilithBridge-Licenses-0.5.2-beta.zip`](https://github.com/gtxpz2021/LilithBridge/releases/download/v0.5.2-beta/LilithBridge-Licenses-0.5.2-beta.zip)，本版随附更新后的许可与源码补充包 LilithBridge-Licenses-0.5.3-beta.zip。
