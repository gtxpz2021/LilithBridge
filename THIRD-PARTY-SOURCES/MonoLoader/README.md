# Mono loader chain — license and source map

This directory documents the 36 files in `setup/payload/mono/` (pinned by `tools/setup/loader-files-mono5.json`) for `v0.5.2-beta` on the Mono game. The project's own MIT license does not cover these third-party files; each component retains its own terms.

| Component | Version / upstream | License | Shipped files | License text / source |
|---|---|---|---|---|
| BepInEx 5 core | 5.4.23.6, commit `4865251c…` — https://github.com/BepInEx/BepInEx | MIT | `BepInEx/core/BepInEx.dll`, `BepInEx.Preloader.dll` and their `.xml`; release-provided `BepInEx/config/BepInEx.cfg` | `LICENSES/BepInEx-5.4.23.6-MIT.txt`; `THIRD-PARTY-SOURCES/BepInEx5/` |
| BepInEx.Harmony submodule | commit `d4cdcb4c…` — https://github.com/BepInEx/BepInEx.Harmony | MIT | `BepInEx.Harmony.dll` + `.xml`, `HarmonyXInterop.dll`, `0Harmony20.dll` (HarmonyX2Interop) | `LICENSES/BepInEx.Harmony-MIT.txt`; source included in `BepInEx-5.4.23.6-source.zip` |
| HarmonyX | 2.9.0, commit `31d794f3…` — https://github.com/BepInEx/HarmonyX | MIT | `0Harmony.dll` + `.xml` | `LICENSES/HarmonyX-MIT.txt` |
| MonoMod | 22.1.29.1, commit `68cf2312…` — https://github.com/MonoMod/MonoMod | MIT | `MonoMod.RuntimeDetour.dll` + `.xml`, `MonoMod.Utils.dll` + `.xml` | `LICENSES/MonoMod-MIT.txt` |
| Mono.Cecil | 0.10.4, commit `98ec890d…` — https://github.com/jbevain/cecil | MIT | `Mono.Cecil.dll`, `Mono.Cecil.Mdb.dll`, `Mono.Cecil.Pdb.dll`, `Mono.Cecil.Rocks.dll` | `LICENSES/Mono.Cecil-0.10.4.txt` |
| UnityDoorstop (Doorstop 4) | 4.6.0, commit `1c3ece1f…` — https://github.com/NeighTools/UnityDoorstop | LGPL-2.1 | `winhttp.dll`; `.doorstop_version`; release-provided `doorstop_config.ini` | `LICENSES/UnityDoorstop-LGPL-2.1.txt`; `THIRD-PARTY-SOURCES/UnityDoorstop/` (source archive) |
| .NET companion libraries | `Microsoft.Bcl.AsyncInterfaces` 6.0.0; `System.Buffers` 4.5.1; `System.Memory` 4.5.4; `System.Numerics.Vectors` 4.5.0; `System.Runtime.CompilerServices.Unsafe` 6.0.0; `System.Text.Encodings.Web` 6.0.0; `System.Text.Json` 6.0.10; `System.Threading.Tasks.Extensions` 4.5.4; `System.ValueTuple` 4.5.0 | MIT | 9 files under `BepInEx/plugins/` | `LICENSES/dotnet-runtime-MIT.txt`; package links in `THIRD-PARTY-NOTICES.md` |
| `LilithBridge.MonoPublicizer.dll` | project-owned BepInEx 5 preloader patcher (methods/types only) | MIT (project) | `BepInEx/patchers/LilithBridge.MonoPublicizer.dll` | Root `LICENSE`; source in `tools/mono-publicizer/`; binary pinned in `loader-files-mono5.json` |
| BCL overlay | 4 runtime BCL DLLs from Unity BCLs | **not established** — see `LICENSE-STATUS.md` | `BepInEx/unstripped_corlib/{System,System.Core,System.Net.Http,Mono.Security}.dll` | Not covered by any open-source license text in this repository; see `THIRD-PARTY-NOTICES.md` |

Notes:

- Exact shipped-file hashes and byte sizes are in `tools/setup/loader-files-mono5.json`; the catalog itself is not modified by this license package.
- BepInEx 5's LICENSE at `v5.4.23.6` is MIT. The legacy BepInEx 6 (IL2CPP) archive, which is a separate component under `THIRD-PARTY-SOURCES/BepInEx/`, is LGPL-2.1 and is not used by the Mono flow.
- HarmonyX, MonoMod and Mono.Cecil sources are not required to be bundled by their MIT terms; their license notices and exact upstream versions/commits are provided here. The BepInEx 5 and Doorstop source archives cover the components whose upstream source is included for convenience/LGPL compliance.
- `BepInEx.cfg` and `doorstop_config.ini` are release-provided configuration files for this installation; they are not verbatim upstream release files. Their hashes are pinned in the catalog.
