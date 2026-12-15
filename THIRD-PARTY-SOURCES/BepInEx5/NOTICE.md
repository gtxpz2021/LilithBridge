BepInEx 5.4.23.6 — loader core and BepInEx.Harmony submodule

Upstream project: https://github.com/BepInEx/BepInEx
Tag / commit: `v5.4.23.6` / `4865251c5251293dbd7040c1d8796d277857e47f`
Submodule: https://github.com/BepInEx/BepInEx.Harmony
Submodule commit: `d4cdcb4cdeac14a0b77012165f5f5a9f5032a9fa`

License: **MIT** — `LICENSE` at the pinned tag is MIT ("Copyright (c) 2018 Bepis"). The BepInEx.Harmony submodule is also MIT ("Copyright (c) 2019"; the upstream notice leaves the holder blank). Full texts are in `LICENSES/BepInEx-5.4.23.6-MIT.txt` and `LICENSES/BepInEx.Harmony-MIT.txt`.

Source archive: `BepInEx-5.4.23.6-source.zip`, SHA-256 `ebe17871c748baa499b94f582e7aef774a57f1f320a7dbce99006dac42c43c35` (726,727 bytes). It is a repack of the git checkouts at the two pinned commits above, with `.git` metadata removed and the BepInEx.Harmony submodule included under `submodules/BepInEx.Harmony`; upstream source files are unmodified. It includes the BepInEx core, preloader, bootstrap/patcher and the BepInEx.Harmony / HarmonyXInterop / HarmonyX2Interop projects.

Binary provenance: the 18 BepInEx core files shipped in `setup/payload/mono/BepInEx/core/` come from the official BepInEx 5.4.23.6 release archive `bepinex5.zip` (SHA-256 `6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`), which is pinned in `tools/setup/loader-files-mono5.json`. `BepInEx/config/BepInEx.cfg` is a release-provided configuration based on BepInEx 5 (`Type = MonoBehaviour`); it is not a verbatim file from that archive. See `THIRD-PARTY-SOURCES/MonoLoader/README.md` for the per-file mapping.

Separately licensed dependencies are **not** covered by BepInEx's MIT license: Doorstop 4.6.0 (LGPL-2.1), HarmonyX 2.9.0 (MIT), MonoMod 22.1.29.1 (MIT) and Mono.Cecil 0.10.4 (MIT). Their notices and source/license references are in `THIRD-PARTY-SOURCES/UnityDoorstop/`, `LICENSES/` and `THIRD-PARTY-NOTICES.md`.

No license or warranty for the original game, its characters, its script corpus, Unity runtime files, or model weights is supplied by this notice.
