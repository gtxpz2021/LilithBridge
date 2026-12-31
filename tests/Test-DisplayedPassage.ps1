#requires -Version 7.2
# Real local capture, display receipts, restart and index projection.
# Only search scores are synthetic. No game data, network or model.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ScratchRoot=[IO.Path]::GetTempPath(), [string]$ReferenceRoot='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Save-DisplayedAnswer($question,[string[]]$parts) {
    $text=$parts -join ''
    $answer=New-BridgeObject ApiResult
    Set-BridgeProperty $answer GenerationConfig $config
    $answer.SourceUserEventId=$question.EventId
    $answer.Text=$text
    $response=Get-BridgeProperty $answer Response
    $response.BodyComplete=$true
    $response.Outcome='success'
    $response.FinishReason='stop'
    $saved=Invoke-BridgeMethod $memory CaptureGeneratedReply @($answer,$null)
    Assert-Case $saved.Succeeded "Capture failed in $case ($($saved.Reason))"
    $received=Invoke-BridgeMethod $memory ReadGeneratedReply @($saved.Key)
    Assert-Case ($received.BodyText -ceq $text) 'Received body changed'
    $delivery=New-BridgeObject ReplyDeliveryRecord
    $delivery.RequestId=$answer.RequestId
    $delivery.AttemptId=$response.AttemptId
    $delivery.UserEventId=$question.EventId
    Set-BridgeProperty $answer Delivery $delivery
    $null=Invoke-BridgeMethod $delivery MarkGenerated @($text)
    $plan=Invoke-BridgeMethod BubbleChunks BuildStreamingPlan @($text,$parts)
    Assert-Case ($plan.IsValid -and $plan.RenderedText -ceq $text) 'Invalid fixture plan'
    $queue=$delivery.GetType().GetMethod('MarkQueued',$members,$null,[type[]]@($plan.GetType()),$null)
    $mark=$delivery.GetType().GetMethod('MarkShown',$members,$null,[type[]]@([int],[string]),$null)
    $null=$queue.Invoke($delivery,@($plan))
    $limit=if ($case -eq 'partial') {1} else {$parts.Count}
    $shown=@(for ($i=0; $i -lt $limit; $i++) {
        Assert-Case ($mark.Invoke($delivery,@($i,$parts[$i]))) 'Display failed'
        if ($case -eq 'other_only') { continue } # No matching archived display survived.
        $raw=Invoke-BridgeMethod $memory AddDisplayedReply @($answer,$parts[$i],($answer.RequestId+':'+$i),[DateTimeOffset]::UtcNow,$true)
        if ($case -ne 'lost_receipt' -or $i -lt $limit-1) {
            $record=Invoke-BridgeMethod $memory RecordGeneratedDisplay @($answer,$raw,$i,$parts[$i])
            Assert-Case $record.Succeeded "Display receipt failed in $case"
        }
        $raw
    })
    $outcome=if ($case -in 'partial','interrupted') {'interrupted'} else {'completed'}
    $null=Invoke-BridgeMethod $delivery Complete @($outcome,'',($parts.Count-$limit),($text.Length-$delivery.DeliveredChars))
    $end=Invoke-BridgeMethod $memory RecordGeneratedEnd @($answer,$outcome)
    Assert-Case ($end.Succeeded -and $delivery.IsFullyDelivered -eq ($outcome -eq 'completed')) 'Wrong terminal state'
    return @{before=$received; rows=$shown}
}

# Reuse the exact archived answer, display receipts and indexed candidate.
# Only the question and its worker digest change. This history has no old speech.
function Test-DirectedPassage([string]$ask, [string]$expect) {
    $now=New-ReadingInput $ask None
    $history=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $history[0]=$now.PSObject.BaseObject
    $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($ask)
    $semantic=New-BridgeObject SemanticRecallResult @('fixture',$digest,$revision,'test',$candidates,'',$true,$root,'',$domain,1L,1L,1L)
    $audit=New-BridgeObject SemanticRecallTrace
    $reading=Invoke-BridgeMethod $memory BeginMentionRequest @($ask,$true)
    try {
        $material=Invoke-BridgeMethod $memory BuildGeneratedReplyMaterial @($ask,$config,$history,$now.EventId,$ask,$semantic,$true,$true,$null)
        $covered=@($material.CoveredOriginals | Where-Object {$_} | ForEach-Object EventId)
        # Ask the selector independently of the generated carrier in the
        # partial case. It must never promote a hidden tail to public speech.
        [string[]]$skip=@($now.EventId)
        if ($expect -ne 'partial') { $skip+=$covered }
        $lookup=$memory.GetType().GetMethod('GetDialogueExperiences',$members)
        $lex=$lookup.Invoke($memory,@($history,$ask,$skip,$false,$null,$null))
        $found=$call.Invoke($memory,@($ask,$semantic,$skip,$false,$audit))
        Assert-Case ($audit.Status -like 'available*' -and (Invoke-BridgeMethod $memory SemanticSupplyPermitted @($audit,$ask))) "Invalid semantic supply in $expect"
        if ($expect -eq 'via_question') {
            Assert-Case (!$material.Block -and !$material.Sources.Count -and !$covered.Count) 'Omitted generated carrier still excludes displayed speech'
            $want=$saved.rows.EventId -join ','
            Assert-Case ((@($found | ForEach-Object EventId) -join ',') -ceq $want -and $found.Units.Count -eq 1 -and
                $found.Units[0].Key -ceq $source.LogicalOwnerKey -and $found.Units[0].Text -ceq $text -and
                ($audit.Anchors -join ',') -ceq $saved.rows[0].EventId) 'Expected one direct hit from the exact displayed answer'
            Assert-Case ((@($lex | ForEach-Object EventId) -join ',') -ceq $want -and !$lex.DirectHitEventIds.Count) 'Input search supplied the wrong speaker or became a direct hit'
            # Test the budget before publication. A byte less than the encoded
            # body cannot publish a fragment or a stale source receipt.
            $size=Invoke-BridgeMethod MemoryStore RecallTextBytes @($text)
            Assert-Case ($size -gt [Text.Encoding]::UTF8.GetByteCount($text)) 'JSON escapes not charged'
            $getRoom=$memory.GetType().GetMethod('SelectSemanticForContext',$members)
            foreach($adjustment in @(-1,0)) {
                $probe=New-BridgeObject SemanticRecallTrace
                $room=[Func[long]]{[long]($size+$adjustment)}
                $trial=$getRoom.Invoke($memory,@($ask,$semantic,$skip,$false,$probe,$room))
                if ($adjustment -eq 0) {
                    Assert-Case ($trial.Units.Count -eq 1 -and $trial.Units[0].Text -ceq $text) 'Whole answer lost at exact budget'
                } else {
                    Assert-Case (!$probe.Supplied.Count -and !$trial.Count -and !$probe.Anchors.Count -and
                        ($probe.Rejections -match ':displayed_answer_budget')) 'Oversize answer left a source behind'
                }
            }
            $hints=Get-BridgeProperty $lex ReplySearchCues
            Assert-Case ($hints.ContainsKey($found.Units[0].VersionFingerprint)) 'Lost the exact version of the input-linked answer'
            $view=Invoke-BridgeMethod MemoryStore RenderDialogueExperienceView @($found,$hints,'semantic',$null,$null,$null,$false,$null,$false,$null)
            Assert-Case ($view.Block.Contains($text) -and !$view.Block.Contains('我先收拾') -and
                ($view.Bodies.EventId -join ',') -ceq $want) 'Answer renderer introduced the other speaker or lost the version link'
        } elseif ($expect -eq 'partial') {
            Assert-Case (!$found.Count -and !@($lex | Where-Object {
                $_.EventId -cne $saved.rows[0].EventId -or $_.Text -cne $saved.rows[0].Text
            }).Count) 'Undisplayed suffix returned as historical speech'
        } else {
            Assert-Case (!$found.Count -and !@($lex | Where-Object Role -eq 'assistant').Count) "Reply escaped the requested scope in $expect"
        }
    } finally { $reading.Dispose() }
}

function Test-DisplayedPassage([string]$case) {
    $root=Join-Path $run ([array]::IndexOf($cases,$case).ToString())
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
    $query='去码头画船，写生包里带点什么好？'
    [string[]]$parts=@('去码头画船带个折叠凳，再带一把蓝','格雨','伞吧。')
    $text=$parts -join ''
    if ($case -eq 'single') { $parts=@($text) }
    $question=New-ReadingInput '周六我和姐姐去码头画船，我先收拾画材。' None
    $saved=Save-DisplayedAnswer $question $parts
    $race=$case -in 'close','tie','invalid_leader','same_words'
    if ($race) {
        $other=New-ReadingInput '我想去码头画船，纸笔用哪种？' None
        $words=if ($case -eq 'same_words') {$text} else {'码头画船用炭笔，纸夹在木板上。'}
        $second=Save-DisplayedAnswer $other @($words)
    }
    if ($case -in 'same_text','lost_receipt','other_only') {
        # This independent answer cannot supply a missing receipt for the first.
        $null=New-ReadingExchange '邻居在问，出门要带什么？' None $text
    }
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $source=Invoke-BridgeMethod $memory ReadGeneratedReply @($saved.before.Key)
    $index=@(Invoke-BridgeMethod $memory CaptureSemanticIndexSnapshot)
    $generated=@($index | Where-Object { $_.Kind -eq 'generated_reply' -and $_.EventId -ceq ('generated/'+$source.Key) })
    Assert-Case ($generated.Count -eq 1 -and $generated[0].Version -ceq $source.VersionFingerprint -and
        $source.VersionFingerprint -cne $saved.before.VersionFingerprint -and $source.BodyText -ceq $text) 'Missing versioned candidate'
    $hit=$generated[0]
    $version=if ($case -in 'stale','invalid_leader') {$saved.before.VersionFingerprint} else {$hit.Version}
    $hash=if ($case -eq 'wrong_hash') {'0'*64} else {Get-BridgeProperty $hit TextHash}
    $count=if ($race -or $case -in 'both','duplicate') {2} else {1}
    $candidates=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),$count)
    $score=if ($case -eq 'weak') {0.40} else {0.70}
    $candidates[0]=New-BridgeObject SemanticRecallCandidate @($hit.EventId,$hash,$score,0,0,$hit.Kind,$version,1)
    if ($race) {
        $next=$index | Where-Object EventId -ceq ('generated/'+$second.before.Key)
        Assert-Case ($next.Kind -eq 'generated_reply' -and $next.Text -ceq $words) 'Missing alternate answer'
        $otherScore=if ($case -eq 'tie') {0.70} else {0.699}
        $candidates[1]=New-BridgeObject SemanticRecallCandidate @($next.EventId,(Get-BridgeProperty $next TextHash),$otherScore,0,0,$next.Kind,$next.Version,2)
    }
    if ($case -eq 'both') {
        $user=$index | Where-Object EventId -ceq $question.EventId
        $candidates[1]=New-BridgeObject SemanticRecallCandidate @($user.EventId,(Get-BridgeProperty $user TextHash),0.65,0,0,$user.Kind,$user.Version,2)
    }
    if ($case -eq 'duplicate') {
        # The same answer arrives under both its displayed and generated keys.
        $raw=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$saved.rows.Count)
        $saved.rows.CopyTo($raw,0)
        $build=$assembly.GetType('LilithBridge.LogicalDialogueCatalog').GetMethods($members) |
            Where-Object { $_.Name -eq 'Build' -and $_.GetParameters().Count -eq 1 }
        $message=$build.Invoke($null,(,$raw)).Units[0]
        Assert-Case ($message.Key -ceq $source.LogicalOwnerKey) 'Expected two keys for one answer'
        $candidates[1]=New-BridgeObject SemanticRecallCandidate @($message.Key,$message.TextHash,0.67,0,0,'message',$message.VersionFingerprint,2)
    }
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $complete=$case -ne 'partial_index'
    $result=New-BridgeObject SemanticRecallResult @('fixture',$digest,$revision,'test',$candidates,'',$complete,$root,'',$domain,1L,1L,1L)
    [string[]]$excluded=@($current.EventId)
    if ($case -eq 'supplied') { $excluded+=$saved.rows[1].EventId }
    if ($case -eq 'seen_question') { $excluded+=$question.EventId }
    $late=''
    if ($case -eq 'restricted') { Set-ReadingBoundary '限制提及：蓝格雨伞' }
    $trace=New-BridgeObject SemanticRecallTrace
    $call=$memory.GetType().GetMethod('SelectSemanticExperiences',$members)
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    try {
        $rows=$call.Invoke($memory,@($query,$result,$excluded,$false,$trace))
        Assert-Case ($trace.Status -like 'available*') "Search unavailable in $case"
        Assert-Case (Invoke-BridgeMethod $memory SemanticSupplyPermitted @($trace,$query)) "Stale supply in $case"
    } finally { $scope.Dispose() }
    Assert-Case ($result.Candidates[0].EventId -ceq $hit.EventId -and $result.Candidates[0].Kind -eq 'generated_reply') 'Worker result mutated'
    if ($case -in 'single','multiple','both','duplicate','same_text','seen_question','close','same_words') {
        $want=@($saved.rows.EventId)
        if ($case -ne 'seen_question') { $want=@($question.EventId)+$want }
        $actual=@($rows | ForEach-Object EventId)
        Assert-Case (($actual -join ',') -ceq ($want -join ',')) "Wrong owner, order or duplicates in $case"
        $answers=@($rows.Units | Where-Object Role -eq 'assistant')
        Assert-Case ($answers.Count -eq 1 -and $answers[0].Key -ceq $source.LogicalOwnerKey -and $answers[0].Text -ceq $text) "Wrong displayed words in $case"
        if ($case -notin 'both','duplicate') {
            Assert-Case ($rows.DirectHitEventIds.Count -eq 0 -and $trace.Anchors.Count -eq 0) "Background became a direct hit in $case"
        }
    } else {
        Assert-Case ($rows.Count -eq 0 -and $trace.Supplied.Count -eq 0) "Unqualified displayed answer in $case"
    }
    $ask='你上次说过，周六我和姐姐收拾画材得备些什么来着？'
    if ($case -eq 'multiple') {
        Test-DirectedPassage $ask via_question
        Test-DirectedPassage '我上次说过，周六我和姐姐收拾画材得备些什么来着？' user_only
        Test-DirectedPassage '你上次说过，周六我和姐姐收拾画材要带 B92 吗？' identifier
        Test-DirectedPassage '你上次说过，周六我和姐姐收拾画材要带「去年入秋买的水粉盒」吗？' literal
        Test-DirectedPassage '你上次说过折叠凳更正后怎么选？别把蓝格雨伞混进来。' excluded_split

        # Four valid but over-budget answers cannot eclipse a later fitting one.
        $keys=@(foreach($j in 1..4) {
            $long=Save-DisplayedAnswer (New-ReadingInput "聊聊画材第$j 天。" None) @("折叠画架和更多笔记$j"+('还有画材。'*24))
            'generated/'+$long.before.Key
        })
        $keys+=@($hit.EventId)
        $newHits=@(Invoke-BridgeMethod $memory CaptureSemanticIndexSnapshot)
        $five=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),5)
        for ($j=0;$j -lt 5;$j++) {
            $record=$newHits | Where-Object EventId -ceq $keys[$j]
            $five[$j]=New-BridgeObject SemanticRecallCandidate @($record.EventId,(Get-BridgeProperty $record TextHash),(0.95-$j*0.06),0,0,$record.Kind,$record.Version,($j+1))
        }
        $hashAsk=Invoke-BridgeMethod MemoryStore SemanticTextHash @($ask)
        $bundle=New-BridgeObject SemanticRecallResult @('spare',$hashAsk,$revision,'test',$five,'',$true,$root,'',$domain,1L,1L,1L)
        $audit=New-BridgeObject SemanticRecallTrace
        $lookup=$memory.GetType().GetMethod('SelectSemanticForContext',$members)
        $window=[Func[long]]{ 220L }
        $found=$lookup.Invoke($memory,@($ask,$bundle,[string[]]@(),$false,$audit,$window))
        Assert-Case ($found.Units.Count -eq 1 -and $found.Units[0].Text -ceq $text -and
            @($audit.Rejections | Where-Object { $_ -like '*:displayed_answer_budget' }).Count -eq 4) 'Fifth answer starved'

    } elseif ($case -in 'restricted','partial') { Test-DirectedPassage $ask $case }
}

$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
# Leave space for the full generated answer key on legacy Windows paths.
$run=Join-Path $base ('shown-'+[guid]::NewGuid().ToString('N').Substring(0,12))
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    if ($ReferenceRoot) {
        foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
            $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
        }
    }
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $cases='single','multiple','both','duplicate','same_text','other_only','partial','interrupted',
        'lost_receipt','stale','wrong_hash','restricted','supplied','seen_question',
        'close','same_words','tie','invalid_leader','weak','partial_index'
    foreach ($case in $cases) { Test-DisplayedPassage $case }
    Write-Output "PASS $($cases.Count) generated answer and displayed source cases"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^shown-[a-f0-9]{12}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
