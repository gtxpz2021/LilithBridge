<#
.SYNOPSIS
  Generate compile-time publicized reference copies of the game's Assembly-CSharp*.dll.

.DESCRIPTION
  The Mono game assemblies keep some members non-public. LilithBridge.Mono.csproj compiles
  against publicized reference copies of Assembly-CSharp.dll and Assembly-CSharp-firstpass.dll;
  those copies are only a build input and are never shipped, loaded, or committed.

  At runtime, BepInEx\patchers\LilithBridge.MonoPublicizer.dll widens only the members the
  plugin actually references. Its current baseline contract is fields=0 (private instance
  fields are read via MonoPrivateFields.cs), so this script widens types and methods only;
  it deliberately does NOT publicize fields.

  Inputs are the locally installed Mono game and BepInEx 5 core (for Mono.Cecil). The game's
  Managed folder is only read; output goes to -OutDir (default: <GameDir>\BepInEx\publicized).

.PARAMETER GameDir
  Game install root. Default: $env:LILITH_GAME_DIR.

.PARAMETER GameManagedDir
  Game's Lilith_Data\Managed folder. Default: $(GameDir)\Lilith_Data\Managed
  (or $env:LILITH_GAME_MANAGED_DIR).

.PARAMETER BepInEx5Dir
  Extracted BepInEx 5 root (contains BepInEx\core\Mono.Cecil.dll). Default:
  $env:LILITH_BEPINEX5_DIR, else GameDir.

.PARAMETER OutDir
  Where to write the publicized reference DLLs. Default: $env:LILITH_PUBLICIZED_DIR,
  else $(GameDir)\BepInEx\publicized.

.EXAMPLE
  .\tools\Publicize-Refs.ps1 `
    -GameDir 'C:\Games\The NOexistenceN of Lilith' `
    -BepInEx5Dir 'C:\deps\bepinex5' `
    -OutDir 'C:\build\publicized-refs'
#>
[CmdletBinding()]
param(
    [string]$GameDir = $env:LILITH_GAME_DIR,
    [string]$GameManagedDir = $env:LILITH_GAME_MANAGED_DIR,
    [string]$BepInEx5Dir = $env:LILITH_BEPINEX5_DIR,
    [string]$OutDir = $env:LILITH_PUBLICIZED_DIR,
    [string[]]$Assemblies = @('Assembly-CSharp', 'Assembly-CSharp-firstpass')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $GameManagedDir) {
    if (-not $GameDir) { throw 'Pass -GameDir (or set LILITH_GAME_DIR), or pass -GameManagedDir.' }
    $GameManagedDir = Join-Path $GameDir 'Lilith_Data\Managed'
}
if (-not $GameDir) {
    $GameDir = Split-Path -Parent (Split-Path -Parent $GameManagedDir)
}
if (-not $BepInEx5Dir) { $BepInEx5Dir = $GameDir }
$GameManagedDir = [System.IO.Path]::GetFullPath($GameManagedDir)
$BepInEx5Dir = [System.IO.Path]::GetFullPath($BepInEx5Dir)
if (-not $OutDir) { $OutDir = Join-Path $GameDir 'BepInEx\publicized' }
$OutDir = [System.IO.Path]::GetFullPath($OutDir)

$cecil = Join-Path $BepInEx5Dir 'BepInEx\core\Mono.Cecil.dll'
if (-not (Test-Path -LiteralPath $cecil)) {
    throw "Mono.Cecil not found: $cecil (set -BepInEx5Dir to the extracted BepInEx 5 root)."
}
if (-not (Test-Path -LiteralPath (Join-Path $GameManagedDir 'mscorlib.dll'))) {
    throw "Game Managed folder not found: $GameManagedDir (set -GameDir or -GameManagedDir)."
}

Add-Type -Path $cecil
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Publicize-Type([Mono.Cecil.TypeDefinition]$type) {
    if ($type.Name -eq '<Module>') { return }
    try {
        if ($type.IsNested) { $type.IsNestedPublic = $true } else { $type.IsPublic = $true }
    } catch { }
    foreach ($method in $type.Methods) {
        if (-not $method.IsPublic) { $method.IsPublic = $true }
    }
    if ($type.HasNestedTypes) {
        foreach ($nested in $type.NestedTypes) { Publicize-Type $nested }
    }
}

$resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($GameManagedDir)
$resolver.AddSearchDirectory((Join-Path $BepInEx5Dir 'BepInEx\core'))

foreach ($name in $Assemblies) {
    $source = Join-Path $GameManagedDir ($name + '.dll')
    if (-not (Test-Path -LiteralPath $source)) {
        throw "Assembly not found: $source"
    }
    $target = Join-Path $OutDir ($name + '.dll')
    $reader = [Mono.Cecil.ReaderParameters]::new()
    $reader.ReadSymbols = $false
    $reader.InMemory = $true
    $reader.AssemblyResolver = $resolver
    $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($source, $reader)
    try {
        foreach ($type in $assembly.MainModule.Types) { Publicize-Type $type }
        $assembly.Write($target)
    } finally {
        $assembly.Dispose()
    }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash.ToLowerInvariant()
    Write-Host ("publicized {0} -> {1}  sha256={2}" -f $name, $target, $hash)
}

Write-Host "Reference copies are compile-time inputs only; do not commit or ship them."
