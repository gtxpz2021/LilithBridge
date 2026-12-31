# Dot-sourced by Test-TrailHistory.ps1 -Formation (or -BeforeFormation against trail).
# Scripted choices only. Use real menu/argument parsing, read budget and proof/alias publication.
function Read-Formation([string]$scope,[string]$ref='', [string]$phrase='', [switch]$Omit) {
    $step=Get-Step $ref $scope $phrase
    Assert-Case ($null -ne $step) "Parse failed $scope"
    Assert-Case (Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$step)) 'Over budget'
    $read=Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$request,$step,$memory,$derived,$null,[Threading.CancellationToken]::None)
    if ($null -ne $read.SourceSnapshot) {
        Assert-Case (Invoke-BridgeMethod $read.SourceSnapshot TryUse @([Func[bool]]{$true})) 'Invalid on arrival'
        if ($Omit) { Set-BridgeProperty $read InspectionBodiesOmitted $true }
        Assert-Case (Invoke-BridgeMethod $request RegisterReviewOutcome @($read,[Action]{})) 'Receipt rejected'
    }
    $read
}
function Add-CaseReflection($turns,[string]$text) {
    $note=New-BridgeObject MemoryTurn
    $note.EventId=[guid]::NewGuid().ToString('N')
    $note.RecallId=[guid]::NewGuid().ToString('N')
    $note.SourceEventIds=[string[]]@($turns.EventId)
    $note.SessionId=$turns[0].SessionId
    $note.Revision=1
    $note.Role='assistant'
    $note.Kind='reflection.note'
    $note.Origin='reflection'
    $note.Source='model_reflection'
    $note.Validity='inferred'
    $note.LifecycleState='active'
    $note.Text=$text
    $note.Timestamp=[DateTimeOffset]::UtcNow
    $memory.GetType().GetField('_reflectionNotes',$members).GetValue($memory).Add($note.PSObject.BaseObject)
}
function Test-FormationPath([string]$case) {
    $root=(New-Item -ItemType Directory -Path "$run/$case").FullName
    $config=Initialize-Reading
    $config.InterventionInquiryEnabled=$true
    if ($case -like 'quiet*') {
        $config.EmbodiedIdleLifeEnabled=$true
        $config.B1ProactiveReadOnlyEnabled=$case -ne 'quietDenied'
    }
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $query='这事后来呢？'
    $late=''
    $first=New-ReadingExchange '我在广场碰见了卖唱的。' None '我听听。'
    $old=New-ReadingExchange '演完他们摆了两只纸杯。' None '朝红的那只丢一颗纽扣试试。'
    $idea='我猜观众在给歌手投票。'
    $laterIdea='我改主意了，也许是在给小狗挑名字。'
    if ($case -eq 'opening') {
        $opening=Invoke-BridgeMethod $memory AddHistory @('assistant','我有个主意，咱们也组个乐队。',([guid]::NewGuid().ToString('N')+':0'),'chat','',$false,[DateTimeOffset]::UtcNow,$true)
        Set-ReadingArchive $opening 'proactive:open_time'
    } elseif ($case -notlike 'note*') {
        $batch=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),4)
        $first.CopyTo($batch,0)
        $old.CopyTo($batch,2)
        $seed=Save-ReadingSeed $batch $idea
    }
    if ($case -eq 'noteCrossSession') { $memory=New-ReadingStore }
    if ($case -eq 'noteGap') { $gap=New-ReadingExchange '这句我不想再提。' None '那我先说另一件事。' }
    if ($case -eq 'grown') {
        $part=$old[1].EventId.Replace(':0',':1')
        $null=Invoke-BridgeMethod $memory AddHistory @('assistant','还是不要乱扔了。',$part,'chat',$old[0].EventId,$false,[DateTimeOffset]::UtcNow,$true)
    }
    $other=New-ReadingExchange '他们牵出来一只刚捡来的小狗。' None '狗牌上写什么？'
    if ($case -like 'note*') {
        Add-CaseReflection $old $idea
        Add-CaseReflection $other $laterIdea
    } elseif ($case -eq 'revision') {
        $edition=Save-Change $seed $other $laterIdea revises
    } elseif ($case -eq 'repeat') {
        $memory=New-ReadingStore
        $other=New-ReadingExchange $old[0].Text None $old[1].Text
    }
    if ($case -notlike 'note*') { $memory=New-ReadingStore }
    if ($case -eq 'noteGap') { Set-ReadingBoundary ('限制提及：'+$gap[0].Text) }
    if ($case -like 'quiet*') {
        $request=New-BridgeObject DialogueRequest @($config,'',$null,'',$null,'dialogue',$false)
        Set-BridgeProperty $request ReviewStore $memory
        Set-BridgeProperty $request ReviewDataRoot $root
        Set-BridgeProperty $request ReviewConfigRoot $root
        Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        Set-BridgeProperty $request IsAutonomousImpulse $true
        Set-BridgeProperty $request PersonalTime $true
        Set-BridgeProperty $request IsEmbodiedParticipation $true
        $null=Invoke-BridgeMethod $request SelectNativeCarrier
        Assert-Case ((Get-BridgeProperty $request CanReadOwnReplies) -and !(Get-BridgeProperty $request CanTakeAgain)) 'Wrong quiet permissions'
    } else {
        $current=New-ReadingInput $query None
        $request=New-ReadingOwner
    }
    try {
        if ($case -eq 'opening') {
            $catalog=Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
            $unit=Invoke-BridgeMethod $catalog FindByEvent @($opening.EventId)
            $alias=Get-OfferedAlias $unit.Members[0]
            foreach($direction in 'after','before'){
                $ref=$direction+':'+$alias
                $step=Get-Step $ref archive_search
                Assert-Case (Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$step)) 'Refused traversal'
                $wire=Read-Around $ref
                $want=if($direction -eq 'after'){$other[0].Text}else{$old[0].Text}
                $avoid=if($direction -eq 'after'){$old[0].Text}else{$other[0].Text}
                Assert-Case ($wire.Contains($opening.Text) -and !$wire.Contains($avoid)) 'Origin lost or wrong side'
                Assert-Case ($wire.Contains($want) -ne [bool]$BeforeFormation) "Unexpected traversal $direction"
            }
            return
        }
        if ($case -in 'own','omitted','noteOwn','grown','quiet','quietDenied') {
            $read=Read-Formation my_replies '' '纽扣' -Omit:($case -eq 'omitted')
            $row=($read.Json|ConvertFrom-Json).答话[0]
            if ($case -eq 'grown') {
                Assert-Case ($row.气泡.Contains('还是不要乱扔了。')) 'Missing later display'
                $lost=Read-Formation my_trail $row.my_trail_ref
                Assert-Case (!$lost.Json.Contains($idea)) 'A shorter answer matched a longer run'
                return
            }
            Assert-Case ($row.气泡 -ceq $old[1].Text) 'Changed displayed answer'
            if($BeforeFormation -or $case -eq 'quietDenied') {
                Assert-Case ($row.PSObject.Properties.Name -notcontains 'my_trail_ref') 'Alias already offered'
                return
            }
            if ($case -eq 'omitted') {
                Assert-Case ($row.my_trail_ref -and $null -eq (Get-Step $row.my_trail_ref)) 'Omitted page gave away alias'
                return
            }
            $ref=$row.my_trail_ref
        } elseif ($case -eq 'version') {
            $ref='history:b1:'+$seed
        } else {
            $anchor=switch($case) {
                'repeat' {$other[1]}
                'human' {$old[0]}
                default {$old[1]}
            }
            $alias=Get-OfferedAlias $anchor
            $ref='history:'+$alias
            if ($case -eq 'human') {
                $bare=Read-Formation my_trail $alias
                Assert-Case ($bare.Json.Contains('no_matching_retained_trail')) 'Material promoted to citation'
            }
        }
        $result=Read-Formation my_trail $ref
        $body=$result.Json |ConvertFrom-Json
        if ($case -eq 'version') {
            Assert-Case ($result.Json.Contains($idea) -and $result.Json.Contains($first[0].Text)) 'Current route displaced'
            Assert-Case ($result.Json.Contains($old[1].Text) -ne [bool]$BeforeFormation) 'Wrong window coverage'
            return
        }
        if ($case -eq 'repeat' -or $BeforeFormation) {
            Assert-Case ($body.status -eq 'unavailable' -and !$result.Json.Contains($idea)) "False link $case"
            return
        }
        Assert-Case ($body.status -eq 'ok' -and $result.Json.Contains($idea)) "Missed note $case"
        if ($case -like 'note*') {
            Assert-Case ($body.当时的回想.所查整段列于记录来源 -and !$result.Json.Contains($laterIdea)) 'Inferred a new opinion'
            if ($case -in 'noteCrossSession','noteGap') {
                Assert-Case (!$result.Json.Contains($other[0].Text) -and !$body.交谈中紧接这段的下一条) 'Crossed session or hidden row'
                return
            }
            $next=$body.交谈中紧接这段的下一条
            Assert-Case ($next.文字 -ceq $other[0].Text -and !$result.Json.Contains($other[1].Text)) 'Wrong neighbour'
            if ($case -eq 'noteOwn') {
                Assert-Case ($request.ReviewCalls -eq 2 -and !$next.my_trail_ref) 'Dangling followup'
                return
            }
            $follow=Read-Formation my_trail $next.my_trail_ref
            Assert-Case ($request.ReviewCalls -eq 2 -and $follow.Json.Contains($laterIdea) -and !$follow.Json.Contains($idea)) 'Cannot revisit later entry'
            Set-ReadingBoundary ('限制提及：'+$other[0].Text)
            Assert-Case (!(Invoke-BridgeMethod $result.SourceSnapshot TryUse @([Func[bool]]{$true}))) 'Restricted neighbour survived'
            Assert-Case (!(Invoke-BridgeMethod $follow.SourceSnapshot TryUse @([Func[bool]]{$true}))) 'Restricted note survived'
            return
        }
        $primary=$body.留下的想法[0]
        Assert-Case ($primary.所查整段在形成材料里 -and !$primary.所查发言列于来源) 'Cited an uncited utterance'
        Assert-Case ($body.当时的提交[0].文字 -ceq $first[0].Text) 'Lost direct input'
        if ($case -eq 'quiet') {
            Assert-Case ($request.ReviewCalls -eq 2 -and (Get-BridgeProperty (Get-BridgeProperty $result OpenedTrail) PersonalTime)) 'Lost read-only mode'
            return
        }
        $catalog=Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
        $unit=Invoke-BridgeMethod $catalog FindByEvent @($old[1].EventId)
        $links=@(Invoke-BridgeMethod $memory FindReplyThreads @($unit,$query,$config,3))
        if ($case -eq 'revision') {
            Assert-Case ($primary.用途 -ceq '历史版本' -and $body.留下的想法[1].想法 -ceq $laterIdea) 'Lost actual revision'
            Assert-Case ($links.Count -eq 0) 'Automatic path revived history'
            return
        }
        Assert-Case ($links.Count -eq 1 -and $links[0].Version -ceq $seed -and !$links[0].CitesInput -and !$links[0].CitesReply -and !$links[0].NextCitedEventId) 'Relation became stronger'
        $otherUnit=Invoke-BridgeMethod $catalog FindByEvent @($first[1].EventId)
        $hit=Invoke-BridgeMethod $memory FindReplyThreads @($otherUnit,$query,$config,1)
        Assert-Case ($hit.CitesInput -and !$hit.CitesReply) 'Lost actual input citation'
        if ($case -eq 'own') {
            Assert-Case ($request.ReviewCalls -eq 2) 'Not in ordinary budget'
            Set-ReadingBoundary ('撤回判断：b1:'+$seed)
            Assert-Case (!(Invoke-BridgeMethod $result.SourceSnapshot TryUse @([Func[bool]]{$true}))) 'Withdrawn note survived'
            Assert-Case (@(Invoke-BridgeMethod $memory FindReplyThreads @($unit,$query,$config,3)).Count -eq 0) 'Withdrawn note still eligible'
        }
    } finally { $request.Dispose() }
}
$cases=if($BeforeFormation){'own','human','version','note','opening','repeat'}else{'own','human','omitted','version','note','noteCrossSession','noteOwn','opening','repeat','revision','noteGap','grown','quiet','quietDenied'}
foreach ($case in $cases) {
    Test-FormationPath $case
    Write-Output "PASS formation $case"
}
