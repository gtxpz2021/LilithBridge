#requires -Version 7.2
# Use a fresh pwsh process for each assembly. Only synthetic local archives.
# -Baseline verifies the previous plugin did not add a follow-up passage.
param([Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot = [IO.Path]::GetTempPath(), [switch]$Baseline)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Get-CueWindow {
    $read=$memory.GetType().GetMethod('GetRequestHistorySelection',$members)
    return ,$read.Invoke($memory,@($config,$null))
}

function Add-CueAnswer($prompt,[string[]]$parts,[string]$source=$prompt.EventId,[bool]$gap=$false) {
    $id=[guid]::NewGuid().ToString('N')
    $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($prompt.EventId,$id)
    $shown=@(for ($i=0; $i -lt $parts.Count; $i++) {
        $pos=if ($gap -and $i -gt 0) { $i+1 } else { $i }
        Invoke-BridgeMethod $memory AddHistory @('assistant',$parts[$i],($id+':'+$pos),'chat',$source,$false,[DateTimeOffset]::UtcNow,$true)
    })
    $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($prompt.EventId,$id,'completed',$true,$shown[-1].EventId,$parts.Count,[DateTimeOffset]::UtcNow)
    return ,$shown
}

function Confirm-Statement([string]$name){
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $late=""
    $memory=New-ReadingStore
    $config.ResetShortTermOnStart=$true
    $subject='今天又走到白鹭渡口了。那艘黄船居然开到对岸去了。'
    $detail='师傅说蓝船送去检修了，就今天一天。我的红薯还在船上吹风。'
    $prior='我今天戴了条绿围巾来白鹭渡口，风一吹，尾巴拍了我一脸。'
    $query='师傅把检修牌收起来了。还是那艘蓝的看着顺眼。'
    switch($name){
        music {
            $subject='昨天我骑车去了剧场外面，没赶上那场雨。'
            $detail='小林在椅子后面找到一支竹笛，吹给我听了两段。'
            $prior='昨天买的票，刚刚出了剧场，吃点东西去。'
            $query='小林还拿那根竹笛练习，邻居估计睡不着了。'
        }
        single_phrase { $prior='大风从白鹭渡口一路跟着我回家。' }
        missing_subject { $subject='早上出门骑了自行车。' }
        weak { $query='师傅在路边卖吃的。' }
        guess { $detail='我去买张晚班的票。' }
        topic { $query='换个话题，'+$query }
        decline { $query='不要翻历史记录。'+$query }
        oversize { $detail+='路边买了半袋糕点。'*90 }
        ambiguous {
            $null=New-ReadingExchange $subject None '这么巧。'
            $null=New-ReadingInput ($detail+'我还带了面包。') None
        }
    }
    $inputTurn=New-ReadingInput $subject None
    $answer=Add-CueAnswer $inputTurn @('蓝船会不会','送去检修了。') $(if($name -eq 'owner'){'unrelated'}else{$inputTurn.EventId}) ($name -eq 'gap')
    if($name -eq 'cut'){ $memory=New-ReadingStore }
    $next=New-ReadingInput $detail $(if($name -eq 'click'){'Clicked'}elseif($name -eq 'page'){'Page'}else{'None'})
    if($name -eq 'restricted'){ Set-ReadingBoundary '限制提及：红薯' }
    if($name -eq 'removed'){ Set-ReadingBoundary ('删除记忆：'+$subject) }
    $memory=New-ReadingStore
    $prompt=New-ReadingInput $prior None
    $display=Add-CueAnswer $prompt @('今天风确实挺大。') $(if($name -eq 'current_owner'){'other'}else{$prompt.EventId})
    if($name -eq 'intervening'){ $null=New-ReadingExchange '楼下煮了锅粥。' None '热乎乎的。' }
    $null=New-ReadingInput $query None
    $window=Get-CueWindow
    [string[]]$ids=@($window | ForEach-Object EventId)
    if($name -eq 'excluded'){ $ids+=$next.EventId }
    if($name -eq 'hidden'){ $ids+=$answer[1].EventId }
    $call=$memory.GetType().GetMethod('GetDialogueExperiences',$members)
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    try { $rows=$call.Invoke($memory,@($window,$query,$ids,$false,$null,$null)) }
    finally { $scope.Dispose() }
    $added=@(if($rows.Count){$rows.GetType().GetProperty('FollowUpEventIds',$members).GetValue($rows)})
    if(!$Baseline -and $name -in 'ferry','music'){
        Assert-Case ($added.Count -eq 1 -and $added[0] -ceq $next.EventId) "Missed player detail in $name"
        Assert-Case ($rows.Count -eq 1 -and $rows[0].Text -ceq $detail) "Unexpected wording in $name"
        Assert-Case ($next.EventId -cnotin $rows.DirectHitEventIds) "Association became direct in $name"
    }else{
        Assert-Case (!$added.Count) "Unexpected supplement in $name"
    }
    Write-Output "PASS $name added=$($added.Count)"
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('statement-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $cases='ferry','music','excluded','hidden','gap','owner','click','page','restricted','removed','topic','weak',
        'decline','single_phrase','guess','ambiguous','intervening','oversize','cut','current_owner','missing_subject'
    foreach($item in $cases){Confirm-Statement $item}
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^statement-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
