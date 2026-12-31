#requires -Version 7.2
# Supply only synthetic fixtures, produced in an isolated scratch directory.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$CecilPath=(Join-Path $PSScriptRoot '../../setup/Mono.Cecil.dll'),
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),
      [string]$SyntheticWindow, [string]$SyntheticLines, [string]$SyntheticTimed, [string]$SyntheticCard)
$ErrorActionPreference='Stop'
$folder=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('installer-'+[guid]::NewGuid().ToString('N').Substring(0,8))
[void][IO.Directory]::CreateDirectory($folder)
Copy-Item -LiteralPath $CecilPath -Destination "$folder/Mono.Cecil.dll"
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$facade=Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\netstandard\v4.0_2.0.0.0__cc7b13ffcd2ddd51\netstandard.dll'
$sources=@(Get-ChildItem -LiteralPath "$PSScriptRoot/../src" -File -Filter '*.cs' | ForEach-Object {$_.FullName})
$exe="$folder\ReadOnlyCheck.exe"
& $compiler /nologo /codepage:65001 /langversion:5 /target:exe /main:LilithSetup.ConversationDataChecks /platform:x64 /optimize+ /debug- /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/reference:$facade" "/reference:$folder\Mono.Cecil.dll" "/out:$exe" @sources "$PSScriptRoot\ConversationDataChecks.cs"
if ($LASTEXITCODE) { throw "Installer test compilation failed" }
$inputs=@($folder,(Get-FileHash -LiteralPath $AssemblyPath).Hash.ToLowerInvariant())
if ($SyntheticWindow) { $inputs+=(Resolve-Path -LiteralPath $SyntheticWindow).Path }
if ($SyntheticLines) {
    if (!$SyntheticWindow) { throw 'Supply both synthetic samples or the window only' }
    $inputs+=(Resolve-Path -LiteralPath $SyntheticLines).Path
}
if ($SyntheticTimed) {
    if (!$SyntheticLines) { throw 'Supply the window and lines first' }
    $inputs+=(Resolve-Path -LiteralPath $SyntheticTimed).Path
}
if ($SyntheticCard) {
    if (!$SyntheticTimed) { throw 'Supply the timing fixture first' }
    $inputs+=(Resolve-Path -LiteralPath $SyntheticCard).Path
}
& $exe @inputs
if ($LASTEXITCODE) { throw 'State transition rejected unexpectedly' }
