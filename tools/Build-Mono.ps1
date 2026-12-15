<#
.SYNOPSIS
  Reproducible build of the LilithBridge Mono plugin (Unity 2021.3.x Mono + BepInEx 5.4.23.6).

.DESCRIPTION
  Builds src\LilithBridge\LilithBridge.Mono.csproj (net472, MONO symbol), stages the plugin
  and its System.Text.Json dependency closure, records SHA-256 hashes, and runs the
  Mono.Cecil audit against the game's original (non-publicized) assemblies.

  All external inputs are parameters or LILITH_* environment variables. Nothing is
  hard-coded to a particular machine; the defaults only derive from the game directory
  you pass in. Build inputs are read-only; only bin\obj, the audit tool's bin\obj and the
  artifacts directory are written.

  Required locally (not redistributed by this repo):
    * the installed game (Managed + BepInEx 5 core)
    * BepInEx 5.4.23.6 (core\BepInEx.dll, core\0Harmony.dll)
    * official Unity 2021.3.45 base libs (CorlibsDir: System.dll, System.Core.dll,
      System.Net.Http.dll; the "unstripped_corlib" runtime overlay)
    * publicized copies of Assembly-CSharp.dll and Assembly-CSharp-firstpass.dll
      (generated from the game's own Managed assemblies; use tools\Publicize-Refs.ps1;
      methods/properties/types only; compile input only, never shipped)
    * .NET SDK 6.0.428 (pinned by src\LilithBridge\global.json)
    * System.Text.Json 6.0.10 in the NuGet package cache (or a reachable feed)

.PARAMETER GameDir
  Game install root, e.g. "...\steamapps\common\The NOexistenceN of Lilith".
  Default: $env:LILITH_GAME_DIR.

.PARAMETER GameManagedDir
  Game's Lilith_Data\Managed folder. Default: $(GameDir)\Lilith_Data\Managed
  (or $env:LILITH_GAME_MANAGED_DIR).

.PARAMETER BepInEx5Dir
  Extracted BepInEx 5 root (the folder that contains BepInEx\core). For an installed game
  this equals GameDir. Default: $env:LILITH_BEPINEX5_DIR, else GameDir.

.PARAMETER CorlibsDir
  Folder with the unstripped 2021.3.45 BCL (System.dll, System.Core.dll,
  System.Net.Http.dll). Default: $env:LILITH_CORLIBS_DIR, else
  $(BepInEx5Dir)\BepInEx\unstripped_corlib.

.PARAMETER PublicizedDir
  Folder with publicized Assembly-CSharp.dll / Assembly-CSharp-firstpass.dll.
  Default: $env:LILITH_PUBLICIZED_DIR, else $(GameDir)\BepInEx\publicized.

.PARAMETER DotNetRoot
  Directory containing dotnet.exe (e.g. a local SDK 6.0.428). Default:
  $env:LILITH_DOTNET_ROOT, else dotnet from PATH.

.PARAMETER DotNet
  Explicit path to dotnet.exe (wins over DotNetRoot). Default: $env:LILITH_DOTNET.

.PARAMETER ArtifactsDir
  Where the built plugin, dependencies, hashes, logs and audit output are staged.
  Default: <repo>\artifacts\mono.

.PARAMETER Clean
  Remove the Mono project's previous output/intermediate folders before building.
  Does not touch the IL2CPP project's outputs.

.PARAMETER NoRestore
  Pass --no-restore to dotnet build (requires a previous restore).

.PARAMETER SkipAudit
  Do not build/run tools\mono-audit.

.PARAMETER ExpectedNonPublic
  Expected count of non-public game methods/accessors/types (default 19, the runtime
  publicizer's contract). The audit fails if the count differs or any field is non-public.

.EXAMPLE
  .\tools\Build-Mono.ps1 -Clean -Audit `
    -GameDir 'D:\SteamLibrary\steamapps\common\The NOexistenceN of Lilith' `
    -BepInEx5Dir 'C:\deps\bepinex5' `
    -CorlibsDir 'C:\deps\corlibs-2021.3.45' `
    -PublicizedDir 'C:\build\publicized-refs' `
    -DotNetRoot 'C:\deps\dotnet6'
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$GameDir = $env:LILITH_GAME_DIR,
    [string]$GameManagedDir = $env:LILITH_GAME_MANAGED_DIR,
    [string]$BepInEx5Dir = $env:LILITH_BEPINEX5_DIR,
    [string]$CorlibsDir = $env:LILITH_CORLIBS_DIR,
    [string]$PublicizedDir = $env:LILITH_PUBLICIZED_DIR,
    [string]$DotNetRoot = $env:LILITH_DOTNET_ROOT,
    [string]$DotNet = $env:LILITH_DOTNET,
    [string]$ArtifactsDir,
    [switch]$Clean,
    [switch]$NoRestore,
    [switch]$SkipAudit,
    [int]$ExpectedNonPublic = 19
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectDir = Join-Path $repoRoot 'src\LilithBridge'
$project = Join-Path $projectDir 'LilithBridge.Mono.csproj'
$auditProject = Join-Path $repoRoot 'tools\mono-audit\mono-audit.csproj'
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $repoRoot 'artifacts\mono' }
$ArtifactsDir = [System.IO.Path]::GetFullPath($ArtifactsDir)

function Fail([string]$message) { Write-Host "ERROR: $message" -ForegroundColor Red; exit 1 }

# ---- resolve inputs (explicit parameter already wins; otherwise derive from GameDir) ----
if (-not $GameManagedDir) {
    if (-not $GameDir) { Fail 'Pass -GameDir (or set LILITH_GAME_DIR), or pass -GameManagedDir.' }
    $GameManagedDir = Join-Path $GameDir 'Lilith_Data\Managed'
}
if (-not $GameDir) { $GameDir = Split-Path -Parent (Split-Path -Parent $GameManagedDir) }  # ...\<game>\Lilith_Data\Managed
if (-not $BepInEx5Dir) { $BepInEx5Dir = $GameDir }
if (-not $CorlibsDir) { $CorlibsDir = Join-Path $BepInEx5Dir 'BepInEx\unstripped_corlib' }
if (-not $PublicizedDir) { $PublicizedDir = Join-Path $GameDir 'BepInEx\publicized' }
$bepInExCoreDir = Join-Path $BepInEx5Dir 'BepInEx\core'

$resolved = [ordered]@{
    GameDir        = [System.IO.Path]::GetFullPath($GameDir)
    GameManagedDir = [System.IO.Path]::GetFullPath($GameManagedDir)
    BepInEx5Dir    = [System.IO.Path]::GetFullPath($BepInEx5Dir)
    CorlibsDir     = [System.IO.Path]::GetFullPath($CorlibsDir)
    PublicizedDir  = [System.IO.Path]::GetFullPath($PublicizedDir)
    DotNetRoot     = if ($DotNetRoot) { [System.IO.Path]::GetFullPath($DotNetRoot) } else { '(PATH)' }
}

# ---- validate ----
if (-not (Test-Path -LiteralPath $project)) { Fail "project not found: $project" }
if (-not (Test-Path -LiteralPath (Join-Path $resolved.GameManagedDir 'mscorlib.dll'))) { Fail "game Managed folder not found: $($resolved.GameManagedDir)" }
if (-not (Test-Path -LiteralPath (Join-Path $bepInExCoreDir 'BepInEx.dll'))) { Fail "BepInEx 5 core not found: $bepInExCoreDir (set -BepInEx5Dir to the extracted BepInEx 5 root)" }
if (-not (Test-Path -LiteralPath (Join-Path $bepInExCoreDir '0Harmony.dll'))) { Fail "0Harmony.dll not found in $bepInExCoreDir" }
foreach ($f in @('System.dll', 'System.Core.dll', 'System.Net.Http.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $resolved.CorlibsDir $f))) { Fail "corlibs overlay is missing $f in $($resolved.CorlibsDir)" }
}
foreach ($f in @('Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $resolved.PublicizedDir $f))) { Fail "publicized reference $f not found in $($resolved.PublicizedDir)" }
}

# ---- resolve dotnet ----
$dotnetExe = $null
if ($DotNet) { $dotnetExe = $DotNet }
elseif ($DotNetRoot) { $dotnetExe = Join-Path $DotNetRoot 'dotnet.exe' }
elseif ($env:LILITH_DOTNET) { $dotnetExe = $env:LILITH_DOTNET }
else {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnetExe = $cmd.Source }
}
if (-not $dotnetExe -or -not (Test-Path -LiteralPath $dotnetExe)) { Fail "dotnet not found. Pass -DotNetRoot or -DotNet (or set LILITH_DOTNET_ROOT / LILITH_DOTNET)." }
$dotnetExe = (Resolve-Path -LiteralPath $dotnetExe).Path

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
if ($DotNetRoot) {
    $env:DOTNET_ROOT = $resolved.DotNetRoot
    $env:PATH = "$($resolved.DotNetRoot);$env:PATH"
}

New-Item -ItemType Directory -Force -Path $ArtifactsDir | Out-Null
$buildLog = Join-Path $ArtifactsDir 'build-mono.log'
$auditLog = Join-Path $ArtifactsDir 'audit.log'

Write-Host '=== LilithBridge Mono build ==='
Write-Host "repo:            $repoRoot"
Write-Host "project:         $project"
Write-Host "configuration:   $Configuration"
foreach ($kv in $resolved.GetEnumerator()) { Write-Host ("{0,-16} {1}" -f ($kv.Key + ':'), $kv.Value) }
Write-Host "dotnet:          $dotnetExe"

$sdkVersion = (& $dotnetExe --version 2>&1 | Select-Object -Last 1)
Write-Host "dotnet version:  $sdkVersion"

# ---- optional clean (Mono outputs only) ----
if ($Clean) {
    $monoObj = Join-Path $projectDir 'obj\Mono'
    $monoBin = Join-Path $projectDir "bin\$Configuration\net472"
    foreach ($dir in @($monoBin, $monoObj)) {
        if (Test-Path -LiteralPath $dir) {
            Write-Host "clean: removing $dir"
            Remove-Item -LiteralPath $dir -Recurse -Force
        }
    }
}

# ---- build ----
$buildArgs = @(
    'build', $project, '-c', $Configuration, '-v:minimal',
    "-p:GameDir=$($resolved.GameDir)",
    "-p:GameManagedDir=$($resolved.GameManagedDir)",
    "-p:BepInEx5Dir=$($resolved.BepInEx5Dir)",
    "-p:CorlibsDir=$($resolved.CorlibsDir)",
    "-p:PublicizedDir=$($resolved.PublicizedDir)"
)
if ($NoRestore) { $buildArgs += '--no-restore' }

Push-Location $projectDir
try {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $buildOutput = & $dotnetExe @buildArgs 2>&1
    $buildExit = $LASTEXITCODE
    $sw.Stop()
    $buildOutput | Set-Content -LiteralPath $buildLog -Encoding utf8
    $buildOutput | Select-Object -Last 12 | ForEach-Object { Write-Host $_ }
}
finally { Pop-Location }
if ($buildExit -ne 0) { Fail "dotnet build failed with exit code $buildExit (see $buildLog)" }

$outDir = Join-Path $projectDir "bin\$Configuration\net472"
$dllPath = Join-Path $outDir 'LilithBridge.dll'
$pdbPath = Join-Path $outDir 'LilithBridge.pdb'
if (-not (Test-Path -LiteralPath $dllPath)) { Fail "build did not produce $dllPath" }

$errorLines = @(Select-String -Path $buildLog -Pattern ': error [A-Z]+\d+:' -ErrorAction SilentlyContinue)
$warningLines = @(Select-String -Path $buildLog -Pattern ': warning [A-Z]+\d+:' -ErrorAction SilentlyContinue)
$uniqueWarnings = @($warningLines | ForEach-Object {
    if ($_.Line -match '([^\\/]+\.cs\(\d+,\d+\)): warning ([A-Z]+\d+)') { "$($Matches[1]) $($Matches[2])" } else { $_.Line }
} | Sort-Object -Unique)
Write-Host ("build: exit={0} errors={1} warningLines={2} uniqueWarnings={3} elapsed={4:n1}s" -f $buildExit, $errorLines.Count, $warningLines.Count, $uniqueWarnings.Count, $sw.Elapsed.TotalSeconds)

# ---- stage plugin + dependency closure ----
$staged = @()
$staged += Get-ChildItem -LiteralPath $outDir -File | Where-Object { $_.Extension -in @('.dll', '.pdb') }
foreach ($f in $staged) { Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $ArtifactsDir $f.Name) -Force }

$hashRows = foreach ($f in ($staged | Sort-Object Name)) {
    $src = Join-Path $ArtifactsDir $f.Name
    $sha = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash
    [pscustomobject]@{ File = $f.Name; Bytes = (Get-Item -LiteralPath $src).Length; SHA256 = $sha }
}
$sumsPath = Join-Path $ArtifactsDir 'SHA256SUMS.txt'
$hashRows | ForEach-Object { "{0}  {1}" -f $_.SHA256.ToLowerInvariant(), $_.File } | Set-Content -LiteralPath $sumsPath -Encoding ascii

Write-Host '--- staged artifacts (SHA-256) ---'
$hashRows | ForEach-Object { "{0,10}  {1}  {2}" -f $_.Bytes, $_.SHA256, $_.File }

# ---- audit ----
$auditExit = 0
$auditSummary = 'skipped'
if (-not $SkipAudit) {
    $monoCecil = Join-Path $bepInExCoreDir 'Mono.Cecil.dll'
    if (-not (Test-Path -LiteralPath $monoCecil)) { Fail "Mono.Cecil.dll not found in $bepInExCoreDir; rerun with -SkipAudit to bypass auditing." }
    $auditObj = Join-Path $repoRoot 'tools\mono-audit\obj'
    $auditBin = Join-Path $repoRoot 'tools\mono-audit\bin'
    if ($Clean) {
        foreach ($dir in @($auditBin, $auditObj)) { if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force } }
    }
    Write-Host '=== building tools\mono-audit ==='
    $auditBuildLog = Join-Path $ArtifactsDir 'audit-build.log'
    & $dotnetExe build $auditProject -c Release -v:minimal "-p:MonoCecilPath=$monoCecil" 2>&1 | Tee-Object -FilePath $auditBuildLog | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) { Fail "mono-audit build failed (see $auditBuildLog)" }
    $auditDll = Join-Path $repoRoot 'tools\mono-audit\bin\Release\net6.0\mono-audit.dll'
    if (-not (Test-Path -LiteralPath $auditDll)) { Fail "mono-audit build output not found: $auditDll" }

    Write-Host '=== Mono.Cecil audit (against original game assemblies) ==='
    $auditArgs = @(
        $auditDll, 'audit', (Join-Path $ArtifactsDir 'LilithBridge.dll'),
        '--game-managed', $resolved.GameManagedDir,
        '--corlibs', $resolved.CorlibsDir,
        '--bepinex-core', $bepInExCoreDir,
        '--publicized', $resolved.PublicizedDir,
        '--expected-nonpublic', "$ExpectedNonPublic"
    )
    & $dotnetExe @auditArgs 2>&1 | Tee-Object -FilePath $auditLog | ForEach-Object { Write-Host $_ }
    $auditExit = $LASTEXITCODE
    if ($auditExit -ne 0) { $auditSummary = 'FAILED' } else { $auditSummary = 'PASS' }
}

# ---- build-info.json ----
$info = [ordered]@{
    schema           = 1
    product          = 'LilithBridge Mono'
    configuration    = $Configuration
    targetFramework  = 'net472'
    monoDefine       = 'MONO'
    dotnet           = $dotnetExe
    dotnetVersion    = "$sdkVersion"
    elapsedSeconds   = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
    buildExitCode    = $buildExit
    errorLines       = $errorLines.Count
    warningLines     = $warningLines.Count
    uniqueWarnings   = $uniqueWarnings.Count
    audit            = $auditSummary
    auditExitCode    = $auditExit
    inputs           = $resolved
    artifacts        = $hashRows
    buildLog         = 'build-mono.log'
    auditLog         = if ($SkipAudit) { $null } else { 'audit.log' }
    hashesFile       = 'SHA256SUMS.txt'
}
$infoPath = Join-Path $ArtifactsDir 'build-info.json'
$info | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $infoPath -Encoding utf8

Write-Host "artifacts: $ArtifactsDir"
Write-Host "build-info: $infoPath"
if ($auditExit -ne 0) { Fail "Mono.Cecil audit failed; see $auditLog" }
Write-Host "DONE: build=0 errors, audit=$auditSummary"
exit 0
