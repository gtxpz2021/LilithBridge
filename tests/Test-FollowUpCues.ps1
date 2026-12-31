#requires -Version 7.2
# Use a fresh pwsh process for each assembly. Only synthetic local archives.
# -Baseline checks the original miss with both cues, as well as each alone.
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

function Copy-CueWindow([object[]]$rows) {
    $copy=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$rows.Count)
    for ($i=0; $i -lt $rows.Count; $i++) { $copy[$i]=$rows[$i].PSObject.BaseObject }
    return ,$copy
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

function Test-Cue([string]$name,[int]$example=0,[bool]$match=$false) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $original,$question,$query=$samples[$example]
    $across=$name -like 'pair_*'
    if ($across) { $original='外婆买了一对铜铃，叮一声就不怕黑了。' }
    if ($name -eq 'one_name') {
        $original='门边那张明信片是从北海道寄来的，背面画了把纸伞。'
        $question='寄件地像是北海，记得吗？'
        $query='我记得有海道两个字。'
    }
    if ($name -eq 'adjacent_name') {
        $original='门边那张明信片是从乌鲁木齐寄来的，背面画了把纸伞。'
        $question='寄件地像是乌鲁，记得吗？'
        $query='我记得有木齐两个字。'
    }
    $kind=if ($name -eq 'clicked_old') {'Clicked'} elseif ($name -eq 'gesture_old') {'Attachment'} else {'None'}
    $target=New-ReadingInput $original $kind
    $wanted=@($target.EventId)
    if ($across) {
        $owner=$target
        if ($name -eq 'pair_other_owner') { $owner=New-ReadingInput '这两件东西该放哪儿？' None }
        $words=@('把它们系在车','筐上吧，','过桥也能听到。')
        if ($name -eq 'pair_single') { $words=@($words -join '') }
        $answer=Add-CueAnswer $owner $words
        $wanted+=@($answer.EventId)
    }
    $late=''
    switch ($name) {
        removed { Set-ReadingBoundary ('删除记忆：'+$original) }
        restricted { Set-ReadingBoundary '限制提及：铜铃' }
        ambiguous { $null=New-ReadingInput '外婆往车筐里放了一篮青杏，等客人来尝。' None }
        decline { $query='不要翻历史记录。'+$query }
        decline_first { $question='不要翻历史记录。'+$question }
        change { $query='还有，换个话题，车筐坏了。' }
        conjecture { $question='那件礼物是什么来着？' }
        lookup { $query+=' 只查编号 AB429。' }
        repeat { $query='还有外婆这个细节。' }
    }

    # The first request must miss before any assistant answer exists.
    $memory=New-ReadingStore
    $kind=if ($name -eq 'clicked_first') {'Clicked'} elseif ($name -eq 'gesture_first') {'Page'} else {'None'}
    $first=New-ReadingInput $question $kind
    $before=Get-CueWindow
    Assert-Case ($first.SessionId -cne $target.SessionId -and $before[-1].EventId -ceq $first.EventId) "Not reopened in $name"
    $alone=Get-CueSelection $before $question @($before | ForEach-Object EventId)
    Assert-Case (!@($alone | Where-Object EventId -cin $wanted).Count) "First cue already hit in $name"

    $source=if ($name -eq 'wrong_owner') { $target.EventId } else { $first.EventId }
    $parts=@('能再多讲一点吗？')
    if ($name -eq 'conjecture') { $parts=@('是外婆送的吗？') }
    if ($name -in 'split','index_gap','omitted_piece') { $parts=@('能再','多讲','一点吗？') }
    $shown=Add-CueAnswer $first $parts $source ($name -eq 'index_gap')
    if ($name -in 'two_hints','omitted_exchange') {
        $middle=New-ReadingExchange '我记得，好像跟声音有关。' None '还能想起别的吗？'
    }
    if ($name -eq 'session') {
        $previous=Get-CueWindow
        $memory=New-ReadingStore
    }
    $kind=if ($name -eq 'clicked_now') {'Clicked'} elseif ($name -eq 'gesture_now') {'File'} else {'None'}
    $current=New-ReadingInput $query $kind
    $window=Get-CueWindow
    Assert-Case ($window[-1].EventId -ceq $current.EventId) "Missing current event in $name"
    [string[]]$ids=@($window | ForEach-Object EventId)
    if ($match) {
        $actual=@($first.EventId)+@($shown.EventId)
        if ($name -eq 'two_hints') { $actual+=@($middle.EventId) }
        $actual+=$current.EventId
        Assert-Case (($ids -join ',') -ceq ($actual -join ',')) "Unexpected request history in $name"
    }
    # Preserve the excluded set for controls and deliberately incomplete views.
    switch ($name) {
        supplied { $ids+=$target.EventId }
        pair_supplied { $ids+=$answer[1].EventId }
        session {
            Assert-Case ($current.SessionId -cne $first.SessionId) 'Session did not change'
            $window=Copy-CueWindow (@($previous)+@($current))
            $ids=[string[]]@($window | ForEach-Object EventId)
        }
        omitted_piece { $window=Copy-CueWindow @($window | Where-Object EventId -cne $shown[1].EventId) }
        omitted_exchange { $window=Copy-CueWindow @($window | Where-Object EventId -cnotin $middle.EventId) }
        omitted_reply { $window=Copy-CueWindow @($first,$current) }
        unreadable { Set-ReadingArchive $first 'unreadable' }
    }
    $role=if ($name -eq 'speaker') { 'assistant' } else { '' }
    $control=Get-CueSelection (Copy-CueWindow @($current)) $query $ids $role
    Assert-Case (!@($control | Where-Object EventId -cin $wanted).Count) "Second cue already hit in $name"
    $selected=Get-CueSelection $window $query $ids $role
    $found=@($selected | Where-Object EventId -cin $wanted)
    if ($match -and !$Baseline) {
        Assert-Case ($found.Count -eq $wanted.Count -and $found[0].Text -ceq $original -and $found[0].Role -ceq 'user') "Missing player original in $name"
        Assert-Case (($found.EventId -join ',') -ceq ($wanted -join ',')) "Wrong source or order in $name"
        Assert-Case (!@($selected.DirectHitEventIds | Where-Object {$_ -cin $wanted}).Count) "Promoted background to direct evidence in $name"
        if ($across) {
            Assert-Case ($selected.Units.Count -eq 2 -and $selected.Units[1].Text -ceq ($words -join '')) "Split a single reply in $name"
        }
    } else {
        Assert-Case (!$found.Count) "Unexpected original in $name"
        if ($name -eq 'ambiguous') { Assert-Case (!$selected.Count) 'Guessed one of two alternatives' }
    }
}

$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('cues-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $samples=@(
        @('外婆把一对铜铃系在车筐上，说过桥的时候叮一声就不怕黑了。','外婆那次送我的是什么来着？','还有车筐这个细节。'),
        @('我在修钟的小摊前捡到一支铅笔，笔杆上刻了个歪月亮。','修钟那会儿咱们聊了什么？','我记得还有月亮。'),
        @('榕树旁边那盏灯是邮差用旧糖纸糊起来的，给晚归的人照路。','榕树底下原来放了什么？','好像还和糖纸有关。'),
        @('师傅用蓝布把风筝蒙住，悄悄给我缝了一个小口袋。','还记得风筝那件事吗？','我记得有块蓝布。')
    )
    for ($i=0; $i -lt $samples.Count; $i++) { Test-Cue "single-$i" $i $true }
    $extra='split','two_hints','pair_single','pair_multiple'
    foreach ($name in $extra) { Test-Cue $name 0 $true }
    $cases='session','omitted_exchange','omitted_reply','omitted_piece','index_gap','wrong_owner',
        'removed','restricted','unreadable','supplied','decline','lookup','speaker','repeat','ambiguous',
        'decline_first','change','conjecture','one_name','adjacent_name','pair_other_owner','pair_supplied',
        'clicked_first','clicked_now','clicked_old','gesture_first','gesture_now','gesture_old'
    foreach ($name in $cases) { Test-Cue $name }
    Write-Output "PASS $($samples.Count+$extra.Count) follow-up and $($cases.Count) boundary cases, baseline=$($Baseline.IsPresent)"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^cues-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
