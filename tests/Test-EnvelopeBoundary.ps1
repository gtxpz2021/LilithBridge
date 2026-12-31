#requires -Version 7.2
# Synthetic shared manuscript. No network, Unity or existing records. Keep the scratch folder as evidence.
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [switch] $Baseline
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. "$PSScriptRoot/BridgeTestSupport.ps1"
function New-Turn($Workspace, $Line = $null, [switch] $Quiet) {
    $turn = New-BridgeObject DialogueRequest @($config, '', $null, '', $null, 'dialogue', $false)
    Set-BridgeProperty $turn ReviewStore $memory
    Set-BridgeProperty $turn EncounterWorkspace $Workspace
    $lineType = $assembly.GetType('LilithBridge.SessionState+PrivateLine')
    $slotType = $assembly.GetType('LilithBridge.SessionState+LineSlot')
    $slot = $slotType.GetConstructor(@($lineType)).Invoke(@(,$null))
    if ($null -ne $Line) { Set-BridgeProperty $slot Value $Line }
    Set-BridgeProperty $turn LineAtStart $slot
    if ($Quiet) {
        Set-BridgeProperty $turn IsAutonomousImpulse $true
        Set-BridgeProperty $turn PersonalTime $true
        Set-BridgeProperty $turn IsEmbodiedParticipation $true
        Set-BridgeProperty $turn PrivateLinePermission ([Func[bool]]{ $true })
    }
    Assert-Case (Get-BridgeProperty $turn CanUseEncounterText) 'Encounter tool missing from fixture'
    return $turn
}
function Read-ToolArguments($Fields) {
    Invoke-BridgeMethod EncounterTextTool TryParse @(($Fields | ConvertTo-Json -Compress), $null)
}
function Invoke-Encounter($Turn, $Fields) {
    $parsed = Read-ToolArguments $Fields
    Assert-Case ($null -ne $parsed) "Rejected arguments for $($Fields.action)"
    $workspace = Get-BridgeProperty $Turn EncounterWorkspace
    Invoke-BridgeMethod EncounterTextTool Execute @($workspace, $parsed, $Turn) | ConvertFrom-Json
}
. "$PSScriptRoot/ReadingTestSupport.ps1"
function Record-Command([string] $text) {
    $event = New-ReadingInput $text None
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($event)
    Assert-Case ($null -ne $receipt -and $receipt.Succeeded) 'Explicit boundary operation failed'
}
$base = [IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)
$root = Join-Path $base ("shared-" + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Plugin root was not isolated'
    $config = New-BridgeObject BridgeConfig
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $memory = New-BridgeObject MemoryStore @($config, $root)

    $ws = New-BridgeObject SealedEncounterWorkspace @($root)

    $title='雨巷换书摊'
    $restricted=Invoke-BridgeMethod $ws StageSealedText @("旧来稿-$title.txt",'首行旧稿不应露出',[DateTimeOffset]::UtcNow)
    $unrelated=Invoke-BridgeMethod $ws StageSealedText @('备菜.txt','香菜',[DateTimeOffset]::UtcNow)
    Record-Command "限制提及：$title"
    $memory=New-BridgeObject MemoryStore @($config,$root)
    $ws=New-BridgeObject SealedEncounterWorkspace @($root)
    $turn=New-Turn $ws
    $notice=Invoke-BridgeMethod $ws BuildUnexpandedNoticeLine @($turn)
    $list=Invoke-Encounter $turn @{action='list_state'}
    Assert-Case ($notice.Contains($title) -eq $Baseline.IsPresent -and $notice.Contains('备菜') -and !$notice.Contains('香菜')) 'Notice exposed restricted metadata or body'
    Assert-Case (($list.sealed_items.sealed_id -ccontains $restricted.SealedId) -eq $Baseline.IsPresent -and $list.sealed_items.sealed_id -ccontains $unrelated.SealedId) 'Inbox list'
    $hash=(Get-FileHash "$root/encounters/ledger.json").Hash
    $opened=Invoke-Encounter $turn @{action='open_sealed';target=$restricted.SealedId}
    if ($Baseline) {
        Assert-Case ($opened.status -ceq 'opened' -and $opened.body -ceq '首行旧稿不应露出') 'Old ID bypass not reproduced'
        Write-Output 'BASELINE exposed in notice, list and open by ID'
        return
    }
    Assert-Case ($opened.status -ceq 'not_found') 'Opened by ID'
    Assert-Case ((Invoke-Encounter $turn @{action='open_sealed';target=$restricted.Name}).status -ceq 'not_found') 'Opened by name'
    Assert-Case ((Invoke-Encounter $turn @{action='defer';target=$restricted.SealedId}).status -ceq 'not_found') 'Deferred by ID'
    Assert-Case ((Get-FileHash "$root/encounters/ledger.json").Hash -ceq $hash) 'Rejected operation mutated ledger'
    Assert-Case ((Invoke-Encounter $turn @{action='open_sealed';target=$unrelated.Name}).body -ceq '香菜') 'Lost unrelated envelope'
    $once="本次回顾：$title"
    $null=New-ReadingInput $once None
    $turn=New-Turn $ws
    Set-BridgeProperty $turn ReviewCurrentText $once
    Assert-Case ((Invoke-BridgeMethod $ws BuildUnexpandedNoticeLine @($turn)).Contains($title)) 'Direct one-turn grant missing'
    $null=New-ReadingInput '还有别的来稿吗？' None
    Assert-Case ((Invoke-Encounter (New-Turn $ws) @{action='open_sealed';target=$restricted.SealedId}).status -ceq 'not_found') 'One-turn grant persisted'
    Record-Command "允许提及：$title"
    $turn=New-Turn $ws
    $stale=Invoke-BridgeMethod $ws FindEnvelope @($restricted.SealedId)
    Assert-Case ((Invoke-Encounter $turn @{action='defer';target=$restricted.Name}).status -ceq 'deferred') 'Restored defer'
    $old=Invoke-BridgeMethod $ws OpenSealed @($stale,$null)
    Assert-Case (!$old.Item1) 'Stale metadata accepted'
    $opened=Invoke-Encounter $turn @{action='open_sealed';target=$restricted.SealedId}
    Assert-Case ($opened.status -ceq 'opened' -and $opened.body -ceq '首行旧稿不应露出') 'Restored open'
    Record-Command "限制提及：$title"
    Assert-Case ((Invoke-Encounter $turn @{action='open_sealed';target=$restricted.SealedId}).status -ceq 'not_found') 'Already opened letter was readable after revocation'
    Write-Output "PASS notice, list, unopened ID/name, defer, unchanged ledger, unrelated, one-turn scope, stale snapshot, restored open, revoked read. $root"
} finally { $env:LILITH_BRIDGE_DATA_DIR=$oldRoot }
