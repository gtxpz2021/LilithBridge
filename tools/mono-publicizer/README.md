# LilithBridge.MonoPublicizer (BepInEx 5 preloader patcher)

Project-owned preloader patcher that runs before the game's managed assemblies load. It scans `BepInEx\plugins\LilithBridge.dll` for references to game assemblies, then widens visibility **only for the types/members the plugin actually references** (methods, properties/accessors and types; if a field is explicitly referenced, that field is also widened and marked `[NonSerialized]` when it was not Unity-serialized).

Why: the old IL2CPP interop exposed game members as public; the Mono game assemblies keep them non-public (`private`/`internal`). LilithBridge needs to compile against publicized reference copies, and at runtime the plugin needs only the members it references. Publicizing everything is avoided; in particular, private instance fields stay non-public in the shipped baseline and are read through `MonoPrivateFields.cs`.

The current baseline log contract is:

```text
Publicizer: Assembly-CSharp: publicized types=1 fields=0 methods=15
```

`fields>0` means the publicization surface or the plugin's member references changed; treat that as a regression to investigate, not a convenience. Making Unity-serialized private fields public can change the serialized layout and trigger `level0 corrupted`.

## Build

Requires .NET SDK 6.0.428 (or compatible) and an extracted BepInEx 5.4.23.6 root:

```powershell
dotnet build .\tools\mono-publicizer\Patcher.csproj -c Release `
  -p:BepInEx5Dir '<BepInEx 5.4.23.6 根目录>'
```

Output: `tools\mono-publicizer\bin\Release\LilithBridge.MonoPublicizer.dll`. The shipped, tested binary is pinned in `tools\setup\loader-files-mono5.json` at `BepInEx/patchers/LilithBridge.MonoPublicizer.dll`; a local rebuild may differ byte-for-byte (compiler MVID/toolchain) and should not replace the pinned file without a new build/acceptance pass.

## Install (development only)

The installer deploys the pinned patcher to `<GameDir>\BepInEx\patchers\LilithBridge.MonoPublicizer.dll`. Do not copy it into `BepInEx\plugins`, and do not replace the loader chain files (`BepInEx\core`, `winhttp.dll`/Doorstop files, `unstripped_corlib`, `BepInEx.cfg`) with ad-hoc builds. Normal installs/upgrades should use the official Setup.

## License

Project-owned source; covered by the repository root MIT license. No original-game material, game assemblies, or third-party binaries are included in this directory.
