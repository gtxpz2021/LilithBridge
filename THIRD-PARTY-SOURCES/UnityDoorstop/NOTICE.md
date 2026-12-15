UnityDoorstop 4.6.0 (Doorstop 4)

Upstream project: https://github.com/NeighTools/UnityDoorstop
Tag / commit: `v4.6.0` / `1c3ece1f1e6c20f4aa74d5402baabf8a0098d282`

License: **LGPL-2.1** (upstream README: "Doorstop 4 is licensed under LGPLv2.1"). Full text: `LICENSES/UnityDoorstop-LGPL-2.1.txt`.

Source archive: `UnityDoorstop-1c3ece1-source.zip`, SHA-256 `c7aeee5cf98f5706a83cf9ca2f52bb0a4656f51e3465e932cf7f076a2b8a68ec` (279,012 bytes). It is a repack of the git checkout at the pinned commit, with `.git` metadata removed and upstream source files unmodified. The archive contains `LICENSE`, `src/`, `build.ps1`, `assets/` and the upstream README/changelog.

Shipped files (pinned in `tools/setup/loader-files-mono5.json`): `winhttp.dll` (26,624 bytes, SHA-256 `0f39399eba05dea9419781187ae2a6b0555afcdf1859f1319b6213be7729013b`) is the Doorstop 4.6.0 build extracted verbatim from the official BepInEx 5.4.23.6 release archive `bepinex5.zip` (SHA-256 `6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755`), whose README pins UnityDoorstop 4.6.0 at the commit above. `.doorstop_version` is the Doorstop version marker (`4.6.0`). `doorstop_config.ini` is a release-provided configuration derived from Doorstop/BepInEx defaults for this installation; it is not a verbatim upstream file.

LGPL-2.1 note: the Doorstop binary is distributed as a separate loadable DLL alongside `BepInEx` and `LilithBridge`; recipients receive the LGPL license text and the corresponding upstream source archive at the pinned commit. Doorstop is unmodified. No warranty is supplied. The source archive and license are also available from the same GitHub release/source distribution as the Setup package.

Separately licensed dependencies (BepInEx 5.4.23.6 MIT, HarmonyX 2.9.0 MIT, MonoMod 22.1.29.1 MIT, Mono.Cecil 0.10.4 MIT) are covered in their own notices; the original game and its material are not covered.
