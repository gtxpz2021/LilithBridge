#requires -Version 7.2
# Run in a fresh process. Only capture requests locally, never send them.
# pwsh -NoProfile -File tests/Test-MemoryOnRequest.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath()
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$members = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
function Assert-Case([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}
function New-MemoryStore {
    [Activator]::CreateInstance($assembly.GetType('LilithBridge.MemoryStore', $true), $members,
        $null, @($config.PSObject.BaseObject, $root.PSObject.BaseObject), $null)
}
function Add-PlayerLine([string] $Text) {
    $memory.GetType().GetMethod('AddPlayerInput', $members).Invoke($memory, @($Text, $noChoice))
}
function Get-CapturedRequest($Line, [bool] $PreGate = $config.NaturalMemoryPreGateEnabled) {
    $memory.GetType().GetMethod('CaptureNaturalMemoryRequest', $members).Invoke(
        $memory, @($Line.EventId, $Line.Text, $PreGate))
}

$base = [IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)
$root = Join-Path $base ('memory-request-' + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $paths = $assembly.GetType('LilithBridge.DataPaths', $true)
    Assert-Case ($paths.GetMethod('Root', $members).Invoke($null, @()) -ceq $root) 'Plugin root was not isolated'
    $config = [Activator]::CreateInstance($assembly.GetType('LilithBridge.BridgeConfig', $true), $true)
    $noChoice = [Enum]::Parse($assembly.GetType('LilithBridge.ChoiceOutcomeKind', $true), 'None')
    $memory = New-MemoryStore
    $fact = '蓝色纸船停在桥下'
    $command = Add-PlayerLine "记住：$fact"
    Assert-Case ($memory.TryApplyUserMemoryCommand($command).Succeeded) 'Explicit command failed'
    $ordinary = Add-PlayerLine $fact
    Assert-Case ($null -eq (Get-CapturedRequest $ordinary)) 'Existing target alone triggered extraction'
    $asked = Add-PlayerLine '刚才那句话别记了。'
    $request = Get-CapturedRequest $asked
    Assert-Case ($request.Input.EventId -ceq $asked.EventId -and $request.Input.Text -ceq $asked.Text) 'Lost request source'
    Assert-Case ($null -eq (Get-CapturedRequest $asked)) 'Repeated request for the same source'
    Assert-Case ($null -ne (Get-CapturedRequest (Add-PlayerLine '今天风很轻。') $false)) 'Explicit unfiltered mode failed'

    $config.AutonomousMemoryExtractEveryTurn = $false
    $memory = New-MemoryStore
    Assert-Case ($null -eq (Get-CapturedRequest (Add-PlayerLine '这句请帮我记住。') $false)) 'Disabled extractor still captured'
    Assert-Case ($memory.VerifyUserEvidence($ordinary.EventId, $fact)) 'Skipped turn lost its original evidence'
    Assert-Case ($memory.GetAutonomousMemoryTextsReadOnly().Contains($fact)) 'Explicit memory lost after restart'
    Assert-Case ($memory.TryApplyUserMemoryCommand((Add-PlayerLine '请记住：船上有三盏灯')).Succeeded) 'Disabled extractor blocked explicit command'
    Write-Output 'PASS ordinary archive, explicit memory, request capture, deduplication, unfiltered and disabled modes'

    $gate = $assembly.GetType('LilithBridge.NaturalMemory', $true).GetMethod('ShouldInvoke', $members)
    foreach ($text in '我喜欢这首曲子。', '我从桥下慢慢走到街角又绕回了公园，坐在长椅上等雨停。', '生日蛋糕好吃吗？', '[递过来一个小文件：请记住.txt]') {
        Assert-Case (!$gate.Invoke($null, @($text))) "Unexpected request for $text"
    }
    foreach ($text in '这件事请帮我记住。', '你记错了，原来那条请更正。', '别记') {
        Assert-Case ($gate.Invoke($null, @($text))) "Missed request for $text"
    }
    $policy = $assembly.GetType('LilithBridge.AutonomousExtractionPolicy', $true).GetMethod('Evaluate', $members)
    Assert-Case ($policy.Invoke($null, @($true,$true,$true,0,0,$true)).ShouldSchedule) 'Eligible request blocked'
    Assert-Case (!$policy.Invoke($null, @($true,$true,$true,0,1,$false)).ShouldSchedule) 'Removal bypassed extraction switch'
    Write-Output 'PASS request language and delivery policy'

    # Both decisions are inspectable without publishing a draft or changing a setting.
    function Invoke-Inspection([string]$Action,[string]$Name) {
        $argType=$assembly.GetType('LilithBridge.InterventionToolArgs',$true)
        $query=[Activator]::CreateInstance($argType,@($Action,$Name,'check',''))
        $inspector=$assembly.GetType('LilithBridge.SystemInterventionInspector',$true)
        $inspector.GetMethod('Execute',$members).Invoke($null,@($config,$root.PSObject.BaseObject,'dialogue',$query)) | ConvertFrom-Json
    }
    $config.AutonomousMemoryExtractEveryTurn=$true
    $facts=(Invoke-Inspection query_facts '').interventions
    foreach($id in 'draft_return','natural_memory') {
        $item=$facts | Where-Object intervention_id -eq $id
        $receipt=Invoke-Inspection submit_objection $id
        Assert-Case ($item.basis -eq 'configuration_only' -and $receipt.status -eq 'recorded_for_creator_review' -and
            $receipt.verified_intervention_status -eq $item.status -and !$receipt.auto_applied) "Incorrect inspection: $id"
    }
    Assert-Case (($facts | Where-Object intervention_id -eq 'natural_memory').status -eq 'request_cues') 'Default memory policy'
    $config.AutonomousMemoryExtractEveryTurn=$false
    Assert-Case (((Invoke-Inspection query_facts '').interventions | Where-Object intervention_id -eq 'natural_memory').status -eq 'off') 'Disabled memory policy'
    Write-Output 'PASS on-demand policy inspection and optional objection'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($root) -match '^memory-request-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
