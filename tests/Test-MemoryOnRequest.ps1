#requires -Version 7.2
# Run in a fresh process. Verify ordinary retention without post-delivery extraction.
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
    foreach($turn in @($ordinary, (Add-PlayerLine '刚才那句话别记了。'),
        (Add-PlayerLine '这件事请帮我记住。'), (Add-PlayerLine '钥匙挂在门口，我改主意了。'))) {
        Assert-Case ($null -eq $memory.TryApplyUserMemoryCommand($turn)) 'Ordinary input routed to management'
    }
    $memory = New-MemoryStore
    Assert-Case ($memory.VerifyUserEvidence($ordinary.EventId, $fact)) 'Lost original evidence'
    Assert-Case ($memory.GetAutonomousMemoryTextsReadOnly().Contains($fact)) 'Explicit memory lost after restart'
    Assert-Case ($memory.TryApplyUserMemoryCommand((Add-PlayerLine '请记住：船上有三盏灯')).Succeeded) 'Explicit command failed'
    Assert-Case ($memory.CountAutonomousMemoriesReadOnly() -eq 2) 'Unexpected memory from dialogue'
    # Neither old configuration nor a different provider may re-enable this sender.
    foreach($pair in 'MemoryStore.CaptureNaturalMemoryRequest','DeepSeekClient.DecideNaturalMemoryAsync',
        'UserMemoryOperationResult.CreateReply','ApiResult.EnforceMemoryOperationOutcome') {
        $type,$method=$pair.Split('.')
        Assert-Case ($null -eq $assembly.GetType("LilithBridge.$type",$true).GetMethod($method,$members)) "Retired method $pair"
    }
    Write-Output 'PASS archive, explicit memory, ordinary speech and retired sender'

    # Both decisions are inspectable without publishing a draft or changing a setting.
    function Invoke-Inspection([string]$Action,[string]$Name) {
        $argType=$assembly.GetType('LilithBridge.InterventionToolArgs',$true)
        $query=[Activator]::CreateInstance($argType,@($Action,$Name,'check',''))
        $inspector=$assembly.GetType('LilithBridge.SystemInterventionInspector',$true)
        $inspector.GetMethod('Execute',$members).Invoke($null,@($config,$root.PSObject.BaseObject,'dialogue',$query)) | ConvertFrom-Json
    }
    $facts=(Invoke-Inspection query_facts '').interventions
    foreach($id in 'draft_return','natural_memory') {
        $item=$facts | Where-Object intervention_id -eq $id
        $receipt=Invoke-Inspection submit_objection $id
        $expectedBasis = if ($id -eq 'natural_memory') { 'implementation' } else { 'configuration_only' }
        Assert-Case ($item.basis -eq $expectedBasis -and $receipt.status -eq 'recorded_for_creator_review' -and
            $receipt.verified_intervention_status -eq $item.status -and !$receipt.auto_applied) "Incorrect inspection: $id"
    }
    Assert-Case (($facts | Where-Object intervention_id -eq 'natural_memory').status -eq 'retired') 'Retired helper was advertised as available'
    Write-Output 'PASS on-demand policy inspection and optional objection'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($root) -match '^memory-request-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
