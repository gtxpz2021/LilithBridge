#requires -Version 7.2
# Synthetic store only. -BeforeFix expects the explicit-command implementation
# before deletion traverses source.full_correction links, not a released build.
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [string] $TestRoot = $PSScriptRoot,
    [switch] $BeforeFix,
    [string] $ReportPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$TestRoot/BridgeTestSupport.ps1"
. "$TestRoot/ReadingTestSupport.ps1"
$base=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run=Join-Path $base ('source-purge-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
$initial=$env:LILITH_BRIDGE_DATA_DIR

function New-CorrectedExchange([string]$old,[string]$new) {
    $words='更正原话：“'+$old+'”→“'+$new+'”'
    $pair=New-ReadingExchange $words None '收到。'
    $receipt=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($pair[0])
    Assert-Case ($receipt -and $receipt.Reason -ceq 'source_corrected') 'No durable correction link'
    return ,$pair
}

function Invoke-DeleteCase([string]$name, [switch]$Reopen, [switch]$Multiple) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Root not isolated'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.EmbodiedRoomEnabled=$false
    $config.EmbodiedCodeEnabled=$false
    $config.SemanticRecallEnabled=$false
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $old='蓝色回形针在抽屉。'
    $other='绿色回形针在盒子里。'
    $new='现在在床头。'
    $first=New-ReadingExchange $old None '收到了。'
    $keep=New-ReadingExchange $other None '收到了。'
    $bound=New-CorrectedExchange $old $new
    if ($Multiple) { $bound+=New-CorrectedExchange $old '现在在左边。' }
    $otherLink=New-CorrectedExchange $other $new
    $keepIds=@($keep.EventId)+@($otherLink.EventId)
    if ($Reopen) { $memory=New-ReadingStore }
    $command=New-ReadingInput ('删除记忆：'+$old) None
    $deleted=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($command)
    Assert-Case ($deleted -and $deleted.Succeeded) 'Delete failed'
    $memory=New-ReadingStore
    $events=@(Invoke-BridgeMethod $memory ReadExperiences @($true,$false))
    $history=@(Get-Content -LiteralPath (Join-Path $root 'sessions/v4-native-chat.json') -Raw -Encoding utf8 | ConvertFrom-Json)
    $records=@(Get-Content -LiteralPath (Join-Path $root 'v4-native-autonomous-memory.json') -Raw -Encoding utf8 | ConvertFrom-Json)
    $receipt=@($records | Where-Object LifecycleState -CEQ 'deleted')
    Assert-Case ($receipt.Count -eq 1 -and !$receipt[0].Text -and !$receipt[0].Evidence) 'Deletion receipt missing'
    Assert-Case (@($records | Where-Object {$_.Text.Contains($old) -or $_.Evidence.Contains($old)}).Count -eq 0) 'Correction body in ledger'
    Assert-Case (@($records | Where-Object {$_.Kind -eq 'source.full_correction' -and $_.SourceEventId -ceq $otherLink[0].EventId}).Count -eq 1) 'Unrelated correction lost'
    $expected=if ($BeforeFix) { $bound.Length } else { 0 }
    foreach ($list in @($events,$history)) {
        # On a fresh session the current-chat file need not contain prior turns.
        if ($Reopen -and [object]::ReferenceEquals($list,$history) -and !$history.Count) { continue }
        $ids=@($list.EventId)
        foreach($id in $first.EventId){Assert-Case ($ids -cnotcontains $id) 'Original not removed'}
        foreach($id in $keepIds){Assert-Case ($ids -ccontains $id) 'Unrelated source removed'}
        Assert-Case (@($bound.EventId | Where-Object { $ids -ccontains $_ }).Count -eq $expected) 'Bound correction or its reply survived'
        Assert-Case (@($list | Where-Object { $_.Text.Contains($old) }).Count -eq ($expected/2)) 'Wrong residual quotation count'
    }
    foreach($id in $bound.EventId) {
        Assert-Case (($receipt[0].SourceEventIds -ccontains $id) -eq !$BeforeFix) 'Wrong deletion closure'
    }
    [ordered]@{name=$name;corrections=$bound.Length/2;residualQuotes=$expected/2;unrelatedEvents=$keepIds.Count}
}

try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $cases=@(
        Invoke-DeleteCase direct
        Invoke-DeleteCase reopen -Reopen
        Invoke-DeleteCase multiple -Multiple -Reopen
    )
    $report=[ordered]@{sha256=(Get-FileHash -LiteralPath $AssemblyPath).Hash;before=$BeforeFix.IsPresent;cases=$cases}
    if ($ReportPath) { $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
    Write-Output "PASS $($cases.Count) source deletion cases"
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$initial
    if ([IO.Path]::GetDirectoryName($run) -eq $base -and [IO.Path]::GetFileName($run) -match '^source-purge-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
