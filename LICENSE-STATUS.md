# 许可与随包原作语料

LilithBridge作者有权许可的自有源码、工具与文档采用根目录MIT License（Copyright (c) 2026 gtxpz2021）。MIT不覆盖原作文本、角色、剧情或第三方组件，仅覆盖作者有权许可部分。

当前安装包随附 `setup/story/first-game.collection.jsonl`：第一作《The NOexistenceN of you AND me》脚本文本整理库，2076条/18脚本，原作文本不属于项目MIT源码。语料正文仅随安装包提供，不包含在公开仓库及专门源码 ZIP 中；仓库中的来源说明见 `tools/setup/story/README.md` 与 `SOURCE.json`。该文件保留未核说话人、未知分支和脚本顺序非执行图等标记，包装层人工别名不冒充原作词句或玩家经历。

既有语料整理manifest记载原作再分发许可未建立（not_established）；源文件与当前整理记录之间的来源一致性已核实，不等于新增再分发授权。冻结身份文件中的 `published: false` 等字段记录的是当时准备状态，并非当前 GitHub 发布状态。不将这项许可证据缺口写成已闭合，也不据项目MIT覆盖原作。没有纳入第二作、旧人格提示词或完整来源ZIP。

`src/LilithBridge/PersonaDefaults.cs` 内嵌的四段原作示例、两部作品/角色引用及相应编译常量也保留原作权利，不归项目MIT。

Mono.Cecil 0.11.4保留MIT全文。普通单EXE另内嵌Python、固定BepInEx、25个小wheel与10个小模型文件；thin更新ZIP内嵌Python与Mono加载链。第三方均保留各自许可，不归项目MIT。游戏本体和旧版生成interop不分发。

## v0.5.2-beta Mono 加载链的许可状态（发行前必须确认）

- **BepInEx 5.4.23.6 / Doorstop 4.6.0 / Harmony / MonoMod 等**：随 `payload/mono` 分发其二进制；BepInEx 项目为 LGPL2.1-or-later，其余组件各有许可。仓库 `THIRD-PARTY-SOURCES/BepInEx/` 目前保存的是旧 BepInEx 6（32fb12f）的 LGPL 文本与上游源码；**BepInEx 5.4.23.6 及其他随包二进制对应的许可文本、精确版本/源码与通知范围尚未随包闭合**，不能把只附旧 BepInEx 6 源码说成已完成整个归档许可审查。
- **`BepInEx\unstripped_corlib` 的 4 个 BCL 覆盖 DLL**：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 的另一款游戏 BCL，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；编译引用为 `corlibs-2021.3.45`。该组合已在迁移后的真实游戏上验证可用，但 **跨版本 BCL 的 provenance 与再分发许可尚未完成法务审阅，发行前必须确认；本版不声称已获再分发授权**。若要求统一版本，需重新验证布局，不作为本次擅自替换。
- **`LilithBridge.MonoPublicizer.dll`**：项目自有 patcher（仅公开方法与类型），随包分发；其源码/构建来源应随发行材料保留。
- **`System.Text.Json` 等 9 个依赖 DLL**：随插件分发，保留各自原始许可与通知；来源版本见 `repo/artifacts/mono/build-info.json`。
- 安装器与发行包未签名；以上未决事项不因"已验证可用"而视为许可已清。
