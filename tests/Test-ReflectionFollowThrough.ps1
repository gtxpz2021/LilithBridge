#requires -Version 7.2
# Two windows of conversation, one real projection and its delivery receipt.
# All dialogue and every proposed response are scripted. No provider or game.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),[switch]$Baseline,[string]$ReportPath='',
      [string]$ReferenceRoot='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
if ($ReferenceRoot) {
    foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
    }
}
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$storeType=$assembly.GetType('LilithBridge.MemoryStore')
$capture=$storeType.GetMethods($members) | Where-Object { $_.Name -eq 'CaptureReflectionRequest' -and $_.GetParameters().Count -eq 1 }
$apply=$storeType.GetMethods($members) | Where-Object { $_.Name -eq 'ApplyReflectionNote' -and $_.GetParameters().Count -eq 3 }
$rankType=[Collections.Generic.Dictionary[string,object]].GetGenericTypeDefinition().MakeGenericType([string],$assembly.GetType('LilithBridge.DirectRecallRank'))
function Get-Job($turns) {
    $job=$capture.Invoke($memory,@(,$turns.PSObject.BaseObject))
    Assert-Case ($null -ne $job) 'Window was not available'
    $job
}
function Submit-Note($job,$anchor,[string]$text,$prior) {
    $reply=New-BridgeObject ReflectionResult
    if ($text) {
        $reply.Note=New-BridgeObject ReflectionNoteProposal
        $reply.Note.Text=$text
        $eventRef=$job.ShortAliases.Keys | Where-Object { $job.ShortAliases[$_] -ceq $anchor.EventId }
        Assert-Case ([bool]$eventRef) 'Missing event alias'
        $reply.Note.SourceEventIds=[string[]]@($eventRef)
        if ($prior) {
            $noteRef=$job.ShortAliases.Keys | Where-Object { $job.ShortAliases[$_] -ceq $prior.EventId }
            # Deliberately try a missing target on the baseline to verify denial.
            $reply.Note.Revises=if ($noteRef) { $noteRef } else { $prior.EventId }
        }
    }
    [object[]]$fields=@($reply.PSObject.BaseObject,$job.PSObject.BaseObject,$null)
    $null=$apply.Invoke($memory,$fields)
    $rows=$storeType.GetField('_reflectionNotes',$members).GetValue($memory)
    $saved=@($rows | Where-Object OperationId -eq $job.RequestId)
    if ($text -and !$prior) { Assert-Case ($saved.Count -eq 1) "Seed failed $($fields[2])" }
    if ($saved.Count) { return $saved[0] }
    $script:miss=$fields[2]
}
function Add-Seed([string]$text) {
    $pair=New-ReadingExchange $text None '我们先留在纸上。'
    $null=Submit-Note (Get-Job $pair) $pair[0] $text $null
}
function Get-Projection($anchor,[bool]$direct=$true,[string]$query='票根那两张怎么办',[bool]$handles=$true) {
    $ranks=[Activator]::CreateInstance($rankType)
    if ($direct) { $ranks.Add($anchor.EventId,(New-BridgeObject DirectRecallRank @(0,1))) }
    Invoke-BridgeMethod $memory BuildReflectionRecallContextForMode @($query,[string[]]@($anchor.EventId),$null,$true,$null,$ranks,$null,$null,$false,$handles)
}
function Convert-Turns([object[]]$rows) {
    $typed=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$rows.Count)
    for ($i=0;$i -lt $rows.Count;$i++) { $typed[$i]=$rows[$i].PSObject.BaseObject }
    return ,$typed
}
function Test-Composed([string]$query,$expected,$source,[string]$answer='') {
    $current=New-ReadingInput $query None
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    $request=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    try {
        Set-BridgeProperty $request ReviewDataRoot $root
        Set-BridgeProperty $request ReviewConfigRoot $root
        Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        Set-BridgeProperty $request ReviewStore $memory
        $state=New-BridgeObject SessionState
        $trace=New-BridgeObject SemanticRecallTrace
        $sb=[Text.StringBuilder]::new()
        $supplied=$request.GetType().GetProperty('B1HostFootprint',$members).GetValue($request)
        $empty=Convert-Turns @()
        $call=$assembly.GetType('LilithBridge.ContextBuilder').GetMethod('AppendExperienceAndReflectionMaterial',$members)
        $bind=$request.GetType().GetMethod('BindContextSourceBodies',$members).CreateDelegate($call.GetParameters()[15].ParameterType,$request)
        $null=Invoke-BridgeMethod ContextBuilder AppendExperienceAndReflectionMaterial @($sb,$memory,$state,$config,$supplied,$empty,$empty,$query,
            (Convert-Turns @($current)),$true,$null,$null,$null,$trace,$true,$bind,$null,$true,$null,$true,$false,$null)
        $context=$sb.ToString()
        $null=Invoke-BridgeMethod $request SelectNativeCarrier
        $null=Invoke-BridgeMethod $memory CaptureRevisitBaseTargets @($request,$context)
        $proof=@(Invoke-BridgeMethod $request ContextSourceBodiesFor @($context) | Where-Object EventId -eq $source.EventId)
        $entries=$request.GetType().GetMethod('PrepareVisibleArchive',$members).Invoke($request,@($context))
        $handles=@($entries | Where-Object Label -eq '修订引文1')
        $null=Invoke-BridgeMethod $request ReplaceSuppliedReflections @(,$supplied)
        $notes=@(Invoke-BridgeMethod $request SnapshotSuppliedReflections)
        $back=($expected.EventId -cin @($notes|ForEach-Object EventId)) -and $context.Contains($expected.Text)
        if ($answer) {
            Assert-Case $back 'Initial delivery did not contain the earlier edition'
            $id=$request.Id
            $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($current.EventId,$id)
            $shown=Invoke-BridgeMethod $memory AddHistory @('assistant',$answer,($id+':0'),'chat',$current.EventId,$false,[DateTimeOffset]::UtcNow,$true)
            $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($current.EventId,$id,'completed',$true,$shown.EventId,1,[DateTimeOffset]::UtcNow)
            $null=Invoke-BridgeMethod $memory RecordReflectionDeliveryUsage @((Convert-Turns $notes),$answer,$id)
            return ,(Convert-Turns @($current,$shown))
        }
        Write-Verbose $context
        $found=(Get-BridgeProperty $trace DirectRanks).ContainsKey($opening[0].EventId)
        Assert-Case $found 'Expected old direct retrieval failed'
        Assert-Case ($back -ne [bool]$Baseline) 'Unexpected edition from ordinary lexical retrieval'
        if (!$Baseline) {
            Assert-Case ($proof.Count -eq 1 -and $handles.Count -eq 1 -and $handles[0].Pointer.Unit.AnchorEventId -ceq $source.EventId) 'New evidence was not bound'
            $targets=@(Get-BridgeProperty $request RevisitBaseTargets)
            Assert-Case ($targets.Count -eq 1 -and $targets[0].Target.EventId -ceq $expected.EventId) 'No opportunity to reconsider this edition'
            $null=Invoke-BridgeMethod $request UseVisibleArchiveEntries @(,$entries)
            [object[]]$fields=@($handles[0].Alias,$null)
            Assert-Case ($request.GetType().GetMethod('TryGetVisibleArchiveUnit',$members).Invoke($request,$fields) -and $fields[1].Text -ceq $source.Text) 'Bound alias could not be followed'
            Assert-Case ($context.Contains('玩家当时说  '+$source.Text) -and !$context.Contains($old)) 'Wrong speaker or superseded text in chat'
            Assert-Case (@(Invoke-BridgeMethod $request ContextSourceBodiesFor @($context+$context)).Count -eq 0) 'Duplicate body accepted'
        }
        [ordered]@{oldDirectHit=$found;currentSupplied=$back;newInputVisible=$context.Contains($source.Text);sourceBodies=$proof.Count;revisionPointers=$handles.Count}
    } finally { $scope.Dispose();$request.Dispose() }
}
function New-FollowFixture([bool]$retrospective=$true) {
    $root=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('feedback-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -Path $root -ItemType Directory
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Fixture not isolated'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $config.RetrospectiveLessonsEnabled=$retrospective
    $config.ReviewContextMode='on_demand'
    $config.ReviewContextSlimSchema=$true
    $config.AssociativeSparkEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $late=''
}
function Invoke-Walk([bool]$crowded) {
    . New-FollowFixture
    $old='算乘积取末四位就好。我想换掉先前那两张。'
    $new='我把口述和纸上的算法混在了一起。照纸上算，旧的可以留着。'
    if ($crowded) { Add-Seed '周末去海滩捡贝壳。' }
    $opening=New-ReadingExchange '票根那两张要重写吗？' None '我去看看。'
    $v1=Submit-Note (Get-Job $opening) $opening[0] $old $null
    if ($crowded) {
        Add-Seed '九千只白鹤藏在南风里。'
        Add-Seed '冬至吃饺子。'
        Add-Seed '搬家时别丢了铜铃。'
    }
    Assert-Case ((Get-Projection $opening[0]).Contains($old)) 'First note was never supplied'
    $prior=New-ReadingExchange '票根那两张怎么办？' None '恐怕得重开。'
    $typed=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $typed.SetValue($v1.PSObject.BaseObject,0)
    $null=Invoke-BridgeMethod $memory RecordReflectionDeliveryUsage @($typed,$prior[1].Text,$prior[1].EventId.Split(':')[0])
    $later=New-ReadingExchange '别撕。纸上那行是除以九千取余，再加一千。' None '让我再看一遍。'
    $job=Get-Job $later
    $offered=$job.Notes.EventId -ccontains $v1.EventId
    $together=$job.Evidence.EventId -ccontains $prior[1].EventId
    $v2=Submit-Note $job $later[0] $new $v1
    $returns=$false
    $composed=$null
    if ($v2) {
        Assert-Case ($v2.SourceEventIds.Length -eq 1 -and $v2.SourceEventIds[0] -ceq $later[0].EventId) 'The new edition inherited evidence'
        $memory=New-ReadingStore
        $again=Get-Projection $opening[0]
        $returns=$again.Contains($new)
        Assert-Case (!$again.Contains($old)) 'Superseded text projected as current'
        if (!$Baseline) {
            Assert-Case ($again.Contains('修订引文1') -and $again.Contains($later[0].Text)) 'No new basis'
            Assert-Case (!(Get-Projection $opening[0] $true '不要翻聊天记录').Contains($new)) 'Recall refusal bypassed'
            Assert-Case (!(Get-Projection $opening[0] $true '嗯').Contains($new)) 'Filler requested a revision'
            Assert-Case (!(Get-Projection $opening[0] $true '票根' $false).Contains($later[0].Text)) 'Expanded source without reader'
            Assert-Case (!(Get-Projection $opening[0] $true '请找“票根的号码从哪里来”').Contains($new)) 'Quoted scope bypassed'
            Assert-Case (!(Get-Projection $opening[0] $true '请找“票根那两张要重写吗”').Contains($later[0].Text)) 'Strict lookup expanded extra testimony'
        }
        Assert-Case ((Get-Projection $later[0]).Contains($new)) 'Positive control failed'
        Assert-Case (!(Get-Projection $opening[0] $false).Contains($new)) 'Neighbour alone pulled the revision'
        $composed=Test-Composed '票根那两张要重写吗？' $v2 $later[0]
    }
    $result=[ordered]@{crowded=$crowded;previousOffered=$offered;priorReplyAvailable=$together;revisionSaved=[bool]$v2;
        revisionResult=$(if ($v2) {'saved'} else {$script:miss});currentFromOldDirectHitAfterReload=$returns;lexical=$composed}
    if ($Baseline) {
        Assert-Case ($offered -ne $crowded -and !$together -and !$returns -and [bool]$v2 -ne $crowded) "Unexpected baseline $($result|ConvertTo-Json -Compress)"
    } else {
        Assert-Case ($offered -and $together -and $v2 -and $returns) "Incomplete path $($result|ConvertTo-Json -Compress)"
    }
    $result
}
function Test-Window([string]$choice) {
    . New-FollowFixture
    $opening=New-ReadingExchange '合奏里那半拍空白要不要补齐？' None '我试试。'
    $old='我想把落下的半拍补齐。'
    $v1=Submit-Note (Get-Job $opening) $opening[0] $old $null
    $memory=New-ReadingStore
    $prior=Test-Composed '合奏里那半拍空白要不要补齐？' $v1 $opening[0] '我来把这里填上吧。'
    $cursor=New-BridgeObject ReflectionWindowCursor
    Assert-Case (Invoke-BridgeMethod $memory InitializeReflectionWindow @($cursor,$true)) 'Initial window unavailable'
    # Simulate the previous window having ended at the displayed reply.
    $receipt=New-BridgeObject ReflectionWindowSnapshot @($prior[1].EventId,0L,$false,$null,$true,$null,0L,$null,$null,$null,0)
    $null=Invoke-BridgeMethod $cursor Restore @($receipt)
    $later=New-ReadingExchange '我故意留着等你抢进来呀。' None '我倒想在这里停一下。'
    $other=New-ReadingExchange '晚饭吃什么？' None '想吃春卷。'
    $selection=Invoke-BridgeMethod $memory SelectCurrentReflectionHistory @($receipt)
    Assert-Case ($selection.RecentGroups.Count -eq 2 -and $selection.History.Count -eq 4) 'Wrong window'
    $session=Get-BridgeProperty $memory ReviewSessionIdentity
    $before=Invoke-BridgeMethod ReflectionDialogueOpportunity Evaluate @($config,$selection,$receipt,$session,$true,$false,[DateTimeOffset]::UtcNow)
    $after=Invoke-BridgeMethod ReflectionDialogueOpportunity Evaluate @($config,$selection,$receipt,$session,$true,$false,[DateTimeOffset]::UtcNow.AddSeconds(91))
    Assert-Case ($before.WindowQualified -eq $false -and $after.WindowQualified) 'Ordinary pacing was bypassed'
    $prep=Invoke-BridgeMethod $memory PrepareReflection @($selection.History,1L)
    try {
        $method=$storeType.GetMethods($members) | Where-Object { $_.Name -eq 'CaptureReflectionRequest' -and $_.GetParameters().Count -eq 4 }
        $job=$method.Invoke($memory,@($selection.History,$null,$prep.PSObject.BaseObject,$null))
        Assert-Case (Invoke-BridgeMethod $memory TryUseReflectionRequest @($prep,$job,[Func[bool]]{$true},$false)) 'Not usable at dispatch'
        $page=$job.Source|ConvertFrom-Json -Depth 64
        $note=$page.previous_notes[0]
        $pair=$note.surfaced_usage.adjacent_exchange
        Assert-Case ($page.window_event_ids.Count -eq 4 -and $pair.input_ref -cnotin $page.window_event_ids -and
            $pair.reply_refs[0] -cnotin $page.window_event_ids -and $pair.next_input_ref -cin $page.window_event_ids) 'Prior exchange consumed twice'
        Assert-Case ($job.ShortAliases[$pair.input_ref] -ceq $prior[0].EventId -and $job.ShortAliases[$pair.reply_refs[0]] -ceq $prior[1].EventId -and
            $job.ShortAliases[$pair.next_input_ref] -ceq $later[0].EventId -and $note.surfaced_usage.supplied_count -eq 1) 'Linked to the wrong voice'
        $answer=New-BridgeObject ReflectionResult
        $opinion='他想让我抢进来，我还是想先停半拍，下一遍再换着试。'
        if ($choice -ne 'pass') {
            $answer.Note=New-BridgeObject ReflectionNoteProposal
            $answer.Note.Text=$opinion
            $answer.Note.SourceEventIds=[string[]]@($pair.next_input_ref)
            if ($choice -ne 'independent') { $answer.Note.Revises=$note.note_id }
        }
        $stage=$storeType.GetMethods($members)|Where-Object { $_.Name -eq 'StageReflectionWindow' -and $_.GetParameters().Count -eq 2 }
        $null=$stage.Invoke($memory,@($cursor.PSObject.BaseObject,$selection.PSObject.BaseObject))
        Assert-Case (Invoke-BridgeMethod $memory BeginReflectionWork @($cursor,$job,$selection)) 'Staging failed'
        Assert-Case (Invoke-BridgeMethod $memory SaveReflectionResponse @($cursor,$job,$answer)) 'Response not retained'
    } finally { $prep.Dispose() }
    if ($choice -eq 'restored') { Set-ReadingArchive $prior[1] 'unreadable' }
    $memory=New-ReadingStore
    if ($choice -eq 'lost') { Set-ReadingArchive $prior[1] 'unreadable' }
    if ($choice -in 'lost','restored') {
        $present=@(Invoke-BridgeMethod $memory ReadExperiences @($false,$false) | Where-Object { $_.EventId -ceq $prior[1].EventId -and $_.Text -ceq $prior[1].Text })
        Assert-Case ($present.Count -eq [int]($choice -eq 'restored')) 'Unexpected archive reconciliation'
    }
    $cursor=New-BridgeObject ReflectionWindowCursor
    Assert-Case (Invoke-BridgeMethod $memory InitializeReflectionWindow @($cursor,$true)) 'Recovery window unavailable'
    [object[]]$finish=@($cursor.PSObject.BaseObject,$null,$null)
    Assert-Case ($storeType.GetMethod('ResumeReflectionWork',$members).Invoke($memory,$finish)) 'Recovery skipped'
    $rows=$storeType.GetField('_reflectionNotes',$members).GetValue($memory)
    $returned=Get-Projection $opening[0] $true '合奏那半拍呢？'
    if ($choice -eq 'lost') {
        Assert-Case ($finish[1] -ceq 'source_or_version_changed' -and $rows.Count -eq 1 -and $returned.Contains($old)) "Missing prior exchange survived recovery ($($finish[1]), $($rows.Count), old=$($returned.Contains($old)))"
    } else {
        Assert-Case ($cursor.Snapshot.RecentConsumed.Count -eq 2 -and $null -eq $cursor.Snapshot.Work) 'Coverage changed'
        if ($choice -eq 'pass') { Assert-Case ($rows.Count -eq 1 -and $returned.Contains($old)) 'Abstention wrote a note' }
        elseif ($choice -eq 'independent') {
            Assert-Case ($rows.Count -eq 2 -and $rows[1].RecallId -cne $v1.RecallId -and $returned.Contains($old) -and !$returned.Contains($opinion)) 'Independent note silently replaced the old one'
        } else {
            Assert-Case ($rows.Count -eq 2 -and $rows[1].Revision -eq 2 -and $returned.Contains($opinion) -and $returned.Contains($later[0].Text)) 'Disagreement lost'
            $again=New-ReadingExchange '这次你先来。' None '我决定补齐，等下一遍再抢。'
            $v3=Submit-Note (Get-Job $again) $again[1] '我又想把空拍填上了，自己试过才知道。' $rows[1]
            $memory=New-ReadingStore
            $final=Get-Projection $opening[0] $true '合奏那半拍呢？'
            Assert-Case ($v3.Revision -eq 3 -and $final.Contains($v3.Text) -and !$final.Contains($opinion) -and
                !$final.Contains($again[1].Text) -and !$final.Contains($old)) 'Third edition lost or wrong attribution'
            $history=Invoke-BridgeMethod $memory GetSupersededNotes @(10)
            Assert-Case ($history.Count -eq 2 -and $old -cin $history.Text -and $opinion -cin $history.Text) 'History lost'
            Set-ReadingBoundary '限制提及：故意留着'
            $scope=Invoke-BridgeMethod $memory BeginMentionRequest @('合奏那半拍呢？',$true)
            try { Assert-Case (!(Get-Projection $opening[0] $true '合奏那半拍呢？').Contains($v3.Text)) 'Crossed a hidden middle edition' } finally { $scope.Dispose() }
        }
    }
    [ordered]@{choice=$choice;recovered=$finish[1];twoFreshExchanges=$true;defaultAgeChecked=$true}
}
function Test-Adjacency([string]$case) {
    . New-FollowFixture ($case -ne 'off')
    $opening=New-ReadingExchange '这次先印红的？' None '好。'
    $v1=Submit-Note (Get-Job $opening) $opening[0] '我想先印朱红色。' $null
    $ask=New-ReadingInput '那两张彩纸现在放在哪里？' None
    $id=[guid]::NewGuid().ToString('N')
    $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($ask.EventId,$id)
    $text='我先拿去晾干。'
    $first=Invoke-BridgeMethod $memory AddHistory @('assistant',$text,($id+':0'),'chat',$ask.EventId,$false,[DateTimeOffset]::UtcNow,$true)
    $prior=Convert-Turns @($ask,$first)
    $joint=$case -eq 'joint'
    if ($case -in 'joint','split','oversize','partial') {
        $tail=if ($case -eq 'oversize') { '大字'*1100 } else { '我还没碰背面。' }
        $last=Invoke-BridgeMethod $memory AddHistory @('assistant',$tail,($id+':1'),'chat',$prior[0].EventId,$false,[DateTimeOffset]::UtcNow,$true)
        $outcome=if ($case -eq 'partial') { 'cancelled' } else { 'completed' }
        $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($prior[0].EventId,$id,$outcome,($case -ne 'partial'),$last.EventId,2,[DateTimeOffset]::UtcNow)
        $text+=$tail
        $prior=Convert-Turns @($prior[0],$prior[1],$last)
    } else {
        $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($ask.EventId,$id,'completed',$true,$first.EventId,1,[DateTimeOffset]::UtcNow)
    }
    if ($case -eq 'unbound') { $id=[guid]::NewGuid().ToString('N') }
    if ($case -ne 'none') {
        $null=Invoke-BridgeMethod $memory RecordReflectionDeliveryUsage @((Convert-Turns @($v1)),$text,$id)
    }
    if ($case -eq 'gap') { $null=New-ReadingExchange '去喝杯水吧。' None '好啊。' }
    if ($case -eq 'new_session') { $memory=New-ReadingStore }
    if ($case -eq 'replaced') { $null=Submit-Note (Get-Job $prior) $prior[0] '背面再换一种颜色。' $v1 }
    $follow=New-ReadingExchange '背面换深蓝吧。' None '我想再试一种。'
    if ($case -eq 'restricted') { Set-ReadingBoundary '限制提及：拿去晾干' }
    if ($case -eq 'removed') { Set-ReadingBoundary ('删除记忆：'+$prior[0].Text) }
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @('',$false)
    try {
        $window=$follow
        if ($joint) { $window=Convert-Turns (@($prior)+@($follow)) }
        $job=Get-Job $window
        $want=$case -in 'joint','split'
        Assert-Case ($job.Source.Contains('adjacent_exchange') -eq $want) "Unexpected pair in $case"
        if ($want) {
            $page=$job.Source|ConvertFrom-Json -Depth 40
            $usage=$page.previous_notes[0].surfaced_usage
            $pair=$usage.adjacent_exchange
            Assert-Case ($pair.reply_refs.Length -eq 2 -and $job.ShortAliases[$pair.reply_refs[1]] -ceq $prior[2].EventId -and
                $page.window_event_ids.Length -eq $window.Length -and $job.Evidence.Count -eq 6 -and
                $usage.reply_refs.Length -eq [int]$joint) 'Split delivery miscounted, duplicated or used as a new trigger'
        } elseif ($case -ne 'replaced') {
            Assert-Case ($prior[1].EventId -cnotin $job.Evidence.EventId) "Previous reply leaked in $case"
        }
    } finally { $scope.Dispose() }
    $case
}
$walks=@((Invoke-Walk $true),(Invoke-Walk $false))
$windows=@(if (!$Baseline) { foreach ($choice in 'pass','independent','revise','lost','restored') { Test-Window $choice } })
$checked=@(if (!$Baseline) {
    foreach ($case in 'joint','split','none','unbound','gap','new_session','replaced','restricted','removed','partial','oversize','off') { Test-Adjacency $case }
})
$output=[ordered]@{scripted=$true;modelCalls=0;sha256=(Get-FileHash $AssemblyPath).Hash;walks=$walks;scheduled=$windows;adjacencyChecked=$checked}|ConvertTo-Json -Depth 5
if ($ReportPath) { $output|Set-Content -LiteralPath $ReportPath -Encoding utf8 }
$output
