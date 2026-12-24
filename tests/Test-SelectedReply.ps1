#requires -Version 7.2
# Exhaustive over the finite cases below. Invoke in a fresh pwsh process.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
$base = [IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)
$root = Join-Path $base ("exchange-" + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $root
$failed = [Collections.Generic.List[string]]::new()
$count = 0
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Data not isolated'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $memory = New-BridgeObject MemoryStore @($config, $root)
    $owner = New-BridgeObject DialogueRequest @($config, 'current', $null, '后来怎么样了？', $null, 'dialogue', $true)
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Assert-Case (Get-BridgeProperty $owner CanHearAgain) 'Fixture must be allowed to look back'
    foreach ($kind in 'None','Clicked','Attachment') {
        foreach ($variant in 'another','identical','fallback','missing_head','wrong_parent') {
            $inputText = '雨停了。'
            $player = if ($kind -eq 'Attachment') { Invoke-BridgeMethod $memory AddAttachmentGesture @($inputText) }
                      else { Invoke-BridgeMethod $memory AddPlayerInput @($inputText, [Enum]::Parse($assembly.GetType('LilithBridge.ChoiceOutcomeKind'), $kind)) }
            $rows = foreach ($pos in 0,1) {
                $suffix = if ($pos -and $variant -eq 'missing_head') { ':1' } else { ':0' }
                $id = [guid]::NewGuid().ToString('N') + $suffix
                $line = if (!$pos -or $variant -eq 'identical') { '再坐一会儿。' } else { '出门了。' }
                $source = if ($pos -and $variant -eq 'wrong_parent') { 'missing' } else { $player.EventId }
                Invoke-BridgeMethod $memory AddHistory @('assistant',$line,$id,'chat',$source,($pos -and $variant -eq 'fallback'),$null,$true)
            }
            $catalog = Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
            foreach ($pos in 0,1) {
                $chosen = Invoke-BridgeMethod $catalog FindByEvent @($rows[$pos].EventId)
                Assert-Case ($null -ne $chosen) 'Missing test record'
                foreach ($stale in $false,$true) {
                    $version = if ($stale) { 'expired' } else { $chosen.VersionFingerprint }
                    $handle = New-BridgeObject ReviewCandidateHandle @('discover',$chosen.Key,'',$version)
                    foreach ($read in $true,$false) {
                        $count++
                        $result = Invoke-BridgeMethod $memory HearAgain @($owner,$config,$null,$handle,[Threading.CancellationToken]::None,$read)
                        $expect = !$stale -and (!$pos -or $variant -in 'another','identical') -and ($read -or $kind -ne 'Attachment')
                        $why = "$kind $variant reply=$pos stale=$stale read=$read"
                        if ($expect -ne ($null -ne $result)) { $failed.Add("availability $why"); continue }
                        if (!$expect) { continue }
                        $pages = Get-BridgeProperty $result Pages
                        if ($pages[1].Unit.Key -cne $chosen.Key -or $pages[1].Unit.VersionFingerprint -cne $version -or
                            $pages[0].Unit.AnchorEventId -cne $player.EventId) { $failed.Add("substitution $why") }
                        $json = Get-BridgeProperty $result Json | ConvertFrom-Json
                        $wire = $json | ConvertTo-Json -Depth 9 -Compress
                        if ($kind -eq 'Clicked' -and ($wire -notmatch '点选' -or $wire -match '那时对方说')) { $failed.Add("click $why") }
                        if ($kind -eq 'Attachment' -and ($wire -notmatch '程序代记' -or $wire -match '那时对方说')) { $failed.Add("gesture $why") }
                    }
                }
            }
        }
    }
    Write-Output "Exchange cases=$count violations=$($failed.Count)"
    $failed | Group-Object { $_.Split(' ')[0] } | ForEach-Object { Write-Output "$($_.Count) x $($_.Group[0])" }
    Assert-Case ($count -eq 120 -and !$failed.Count) 'Exchange identity or provenance failed'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($root) -match '^exchange-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
