# LilithBridge v0.5.2-beta — 第三方许可与源码补充包

本包是 2026-12-16 为 `v0.5.2-beta` 发布的**许可与来源补充**，用于更正发布时文档中的许可信息，并补齐 Mono 加载链的许可文本与对应源码。**已发布的 Setup / thin / source 资产没有重新打包**；它们内嵌的 LICENSE 文档是构建时快照，本包与仓库 `main`、Release 正文是当前口径。

## 更正

- **BepInEx 5.4.23.6 = MIT**（`LICENSE` 为 “MIT License, Copyright (c) 2018 Bepis”），**不是**此前的“BepInEx 项目为 LGPL2.1-or-later”。旧 BepInEx 6（IL2CPP）才是 LGPL-2.1；此前把两者混用了。
- **UnityDoorstop 4.6.0（Doorstop 4）= LGPL-2.1**；`winhttp.dll` 对应 commit `1c3ece1f…`，对应源码与许可已补齐。
- 其余 Mono 加载链开源组件为 MIT：`BepInEx.Harmony` 子模块、HarmonyX 2.9.0、MonoMod 22.1.29.1、Mono.Cecil 0.10.4、9 个 .NET companion DLL。

## 本包内容

- `LICENSES/`：全部许可文本与 `README.md` 映射；新增 BepInEx 5 / BepInEx.Harmony / HarmonyX / MonoMod / Mono.Cecil 0.10.4 / UnityDoorstop / .NET 许可文本。
- `THIRD-PARTY-SOURCES/BepInEx5/`：BepInEx 5.4.23.6 + `BepInEx.Harmony` 子模块源码归档、NOTICE、SOURCE-RECEIPT。
- `THIRD-PARTY-SOURCES/UnityDoorstop/`：Doorstop 4.6.0 源码归档、NOTICE、SOURCE-RECEIPT。
- `THIRD-PARTY-SOURCES/MonoLoader/README.md`：36 个 Mono loader 文件的逐组件许可/版本/文件映射。
- `LICENSE-STATUS.md`、`THIRD-PARTY-NOTICES.md`、`DEPENDENCIES.md`、`README.md`、`RELEASE-NOTES.zh-CN.md`：更新后的说明。
- `SHA256SUMS.txt`：本包内文件的 SHA-256 清单。

## 仍未闭合（本包不声称已解决）

1. `BepInEx\unstripped_corlib` 的 4 个 Unity BCL 覆盖 DLL：`System.dll` / `System.Core.dll` 取自 Unity 2022.3.14f1 另一款游戏，`System.Net.Http.dll` / `Mono.Security.dll` 取自 Unity 2021.3.45 官方 corlibs；provenance 与再分发许可未完成法务审阅。
2. 第一作脚本文本整理语料（`setup/story/first-game.collection.jsonl`）与 `PersonaDefaults.cs` 中的原作示例/角色引用：再分发授权证据为 `not_established`。
3. 旧 BepInEx 6（IL2CPP）归档仍随 Setup 作旧参考/离线缓存；其 LGPL-2.1 许可与上游源码已附，但归档内 Doorstop 4.5.0、CoreCLR、Il2CppInterop/Cpp2IL 等随组件的通知/源码未逐项闭合。
4. 可选语音包/模型（SenseVoice、Qwen3-TTS、FlashSR、audiocpp_server、BGE 及各 wheel）各有独立许可或模型条款，未在本轮逐项法务核对。

以上为许可与来源说明，不构成法律意见。
