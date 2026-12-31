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

function Get-CueSelection($window,[string]$query,[string[]]$excluded,[string]$role='') {
    $call=$memory.GetType().GetMethod('GetContextExperiences',$members)
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    try {
        $rows=$call.Invoke($memory,@($window,$query,9,$excluded,$false,$role,$null,$null,$null,$null))
        Assert-Case (!@($rows | Where-Object {$_.EventId -cin $excluded}).Count) "Repeated supplied event in $name"
        return ,$rows
    } finally { $scope.Dispose() }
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

function Confirm-Adjacent([string]$name){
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
    $original='我把姥爷吹口哨那段录下来了，你给它起个曲名吧。'
    $question='姥爷吹口哨那段，你当时给起的曲名叫什么呀？'
    $detail='录到一半姥爷笑我举着手机像在采访他。'
    $query='点开还能听见他笑我像个采访的。现在听我也想笑。'
    if ($name -eq 'repeated') {$query='又想起姥爷吹口哨了。'}
    if ($name -eq 'ambiguous') {
        $null=New-ReadingExchange $original None '我觉得可以叫它燕子飞。'
        $null=New-ReadingInput $detail None
    }
    if ($name -eq 'old_change') { $detail='换个话题，'+$detail }
    if ($name -eq 'weak_second') { $detail='今天楼下有猫。'; $query='今天领到了一张船票。' }
    if ($name -eq 'competing') { $null=New-ReadingExchange '姥爷吹口哨那段，笑我像在采访他。' None '这倒挺像的。' }
    if ($name -eq 'reverse') {
        $original,$detail=$detail,$original
    }
    if ($name -eq 'no_question') { $question='那段姥爷吹口哨的录音我找到了。' }
    if ($name -eq 'answer_only') { $question='晚饭吃的是什么来着？' }
    $target=New-ReadingInput $original $(if($name -eq 'click'){'Clicked'}else{'None'})
    $answer=Add-CueAnswer $target @('就叫月亮','打个滚','吧。') $(if($name -eq 'owner'){'missing'}else{$target.EventId}) ($name -eq 'gap')
    if($name -eq 'split_session'){$late=""; $memory=New-ReadingStore}
    if($name -in 'long','four','hidden_between') {
        $middle=New-ReadingExchange '那个工具箱还没修好吗？' None '把里面的扳手递过来。'
        $null=New-ReadingExchange '我试了好久。' None '留心别夹到手。'
        if($name -eq 'four') { $null=New-ReadingExchange '终于装回去了。' None '你可真行。' }
    }
    $next=New-ReadingInput $detail None
    switch($name){
        restricted {Set-ReadingBoundary '限制提及：月亮'}
        removed {Set-ReadingBoundary ('删除记忆：'+$original)}
        change {$query='换个话题，采访刚刚结束。'}
        decline {$query='不要翻历史记录。'+$query}
        guess {$question='那段旋律后来叫什么来着？'}
        other {$query='今天去采访那位画家吗？'}
        single {$question='那个曲名是什么来着？'}
        short {$query='采访。'}
        explicit {$query='举着手机那次，他还笑我像在采访呢，曲名到底是什么呀？'}
    }
    $late=""
    $memory=New-ReadingStore
    $first=New-ReadingInput $question None
    $shown=Add-CueAnswer $first @('我记得姥爷吹口哨那段叫麻雀赶集。')
    if ($name -eq 'intervening'){$null=New-ReadingExchange '我记得还有一杯牛奶。' None '然后呢？'}
    $current=New-ReadingInput $query None
    $window=Get-CueWindow
    [string[]]$ids=@($window | ForEach-Object EventId)
    if($name -eq 'excluded'){$ids+=$answer[1].EventId}
    if($name -eq 'hidden_between'){$ids+=$middle[0].EventId}
    $selected=Get-CueSelection $window $query $ids $(if ($name -eq 'speaker'){'assistant'}else{''})
    $supply=@(if ($selected.Count -gt 0) {$selected.GetType().GetProperty("FollowUpEventIds",$members).GetValue($selected)})
    if (!$Baseline -and $name -eq 'long') {
        $call=$memory.GetType().GetMethod('GetDialogueExperiences',$members)
        $live=$call.Invoke($memory,@($window,$query,$ids,$false,$null,$null))
        Assert-Case ($live.Units.Count -le 16) 'Live maximum exceeded'
        $supplied=@($live.GetType().GetProperty("FollowUpEventIds",$members).GetValue($live))
        $chars=0
        foreach ($event in $live) { if ($event.EventId -cin $supplied) { $chars+=$event.Text.Length } }
        Assert-Case ($chars -gt 0 -and $chars -le 768) 'Passage exceeded its text budget'
    }
    $positive='natural','long','short','explicit','reverse','competing','ambiguous'
    # A broad lexical coincidence can bring back possible sources. The
    # recall system must not mark them as direct hits or make any assertion.
    if (!$Baseline -and $supply.Count) {
        Assert-Case ($supply -cnotcontains $shown[0].EventId) "Previous guess leaked in $name"
        Assert-Case (!@($selected.DirectHitEventIds | Where-Object {$_ -cin $supply}).Count) "Upgrade to direct evidence in $name"
        Assert-Case (@($supply | Sort-Object -Unique).Count -eq $supply.Count) "Repeated an event in $name"
        Assert-Case ($selected.Units.Count -le 9) "Strict maximum exceeded in $name"
    }
    if ($name -in $positive -and !$Baseline) {
        Assert-Case ($answer[1].EventId -cin @($selected | ForEach-Object EventId)) "No middle answer in $name"
        Assert-Case ($target.EventId -cin @($selected | ForEach-Object EventId)) "No player source in $name"
        if ($name -eq 'long') { Assert-Case ($middle[0].EventId -cin @($selected | ForEach-Object EventId)) 'Lost an intervening source' }
    } elseif ($Baseline -or $name -in 'decline','change','repeated','no_question','speaker','intervening','answer_only') {
        Assert-Case (!$supply.Count) "Unexpected addition in $name"
    } elseif ($name -in 'guess','single','weak_second') {
        # A loose association may be offered. It cannot turn into a direct hit.
        Assert-Case ($answer[1].EventId -cin $supply) "Association missing in $name"
    } else {
        # The last line independently has both clues (grandpa and interview).
        # That line alone may be selected. No part of the blocked passage
        # before it may travel with it, including prefixes of a split reply.
        Assert-Case (!@($supply | Where-Object {$_ -cne $next.EventId}).Count) "Crossed a boundary in $name"
    }
    Write-Output "PASS $name extra=$($supply.Count)"
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('adjacent-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $cases='natural','ambiguous','repeated','click','owner','gap','split_session','restricted','removed',
        'change','decline','guess','other','single','intervening','excluded','speaker','old_change','weak_second','competing',
        'reverse','long','hidden_between','four','short','explicit','answer_only','no_question'
    foreach($item in $cases){Confirm-Adjacent $item}
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^adjacent-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
