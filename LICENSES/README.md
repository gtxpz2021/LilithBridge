# License files and component mapping

The project's own source, scripts, installer tools and documentation are licensed under the root `LICENSE` (MIT, Copyright (c) 2026 gtxpz2021). That MIT license does **not** cover original-game material or third-party components.

| File | Component / version | Upstream | Notes |
|---|---|---|---|
| `BepInEx-5.4.23.6-MIT.txt` | BepInEx 5.4.23.6 | https://github.com/BepInEx/BepInEx/tree/v5.4.23.6 | MIT. Source archive + receipt in `THIRD-PARTY-SOURCES/BepInEx5/`. |
| `BepInEx.Harmony-MIT.txt` | BepInEx.Harmony submodule at `d4cdcb4c…` | https://github.com/BepInEx/BepInEx.Harmony | MIT; included in the BepInEx 5 source archive. |
| `HarmonyX-MIT.txt` | HarmonyX 2.9.0 (`0Harmony.dll`) | https://github.com/BepInEx/HarmonyX/tree/31d794f3affce55fa87c99efac7dae23a126cf52 | MIT. |
| `MonoMod-MIT.txt` | MonoMod 22.1.29.1 (`MonoMod.RuntimeDetour.dll`, `MonoMod.Utils.dll`) | https://github.com/MonoMod/MonoMod/tree/68cf23127bd2394004e8a812b160a0862c95a309 | MIT. BepInEx 5 README lists v21.12.13.01, but the shipped assemblies report 22.1.29.1 (used by HarmonyXInterop). |
| `Mono.Cecil-0.10.4.txt` | Mono.Cecil 0.10.4 in the BepInEx 5 core | https://github.com/jbevain/cecil/tree/98ec890d44643ad88d573e97be0e120435eda732 | MIT. |
| `Mono.Cecil.txt` | Mono.Cecil 0.11.4 in the installer | https://github.com/jbevain/cecil/tree/0.11.4 | MIT. |
| `UnityDoorstop-LGPL-2.1.txt` | UnityDoorstop 4.6.0 (`winhttp.dll`) | https://github.com/NeighTools/UnityDoorstop/tree/1c3ece1f1e6c20f4aa74d5402baabf8a0098d282 | LGPL-2.1; corresponding source + receipt in `THIRD-PARTY-SOURCES/UnityDoorstop/`. |
| `dotnet-runtime-MIT.txt` | 9 .NET companion libraries (exact versions in `THIRD-PARTY-SOURCES/MonoLoader/README.md`) | https://github.com/dotnet/runtime and https://github.com/dotnet/corefx | MIT. |
| `Microsoft.Web.WebView2.txt` | Microsoft.Web.WebView2 1.0.2903.40 | Microsoft WebView2 SDK NuGet package | Used by the optional `LilithStageHost.exe`. |

**Legacy BepInEx 6 (IL2CPP):** `THIRD-PARTY-SOURCES/BepInEx/BepInEx-LGPL-2.1.txt` is the LGPL-2.1 text for BepInEx 6 `32fb12f`, which is not used by the Mono flow but is still bundled in the legacy offline-cache archive. Its source archive and receipt are in that directory. BepInEx 6's transitive components (Doorstop 4.5.0, CoreCLR, Il2CppInterop/Cpp2IL, HarmonyX, MonoMod, etc.) are not all separately archived; see `THIRD-PARTY-NOTICES.md`.

**Not covered / not cleared here:** the 4 Unity BCL overlay DLLs in `BepInEx\unstripped_corlib` (provenance and redistribution permission unresolved); the first-game script corpus and character/persona material; and optional voice-pack/model components (SenseVoice, Qwen3-TTS, FlashSR, audiocpp_server, BGE, wheels). See `LICENSE-STATUS.md` for the current status.

This directory and `THIRD-PARTY-SOURCES/` are informational and license-compliance materials, not legal advice.
