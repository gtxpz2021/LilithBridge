#requires -Version 7.2
# Synthetic chat through the actual send, tool and settlement paths. Fresh pwsh, no network.
# -ShimPath opts into the natural B1 view with the existing Mono forwarders.
# Without it, exercise the legacy B1 JSON view. -DemoPath writes synthetic receipts only.
# Supply a scratch root for the isolated stores. No game installation is needed.
param([Parameter(Mandatory)][string]$AssemblyPath,
    [Parameter(Mandatory)][string]$ReferenceRoot,
    [string]$SupportRoot=$PSScriptRoot, [string]$ScratchRoot=[IO.Path]::GetTempPath(),
    [string]$ShimPath='', [string]$DemoPath='', [switch]$Feedback, [switch]$BeforeFeedback)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$SupportRoot/BridgeTestSupport.ps1"
. "$SupportRoot/ReadingTestSupport.ps1"
foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
    $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath "$ReferenceRoot/$file").Path)
}
Add-Type -Path "$SupportRoot/ObservationWire.cs"
$dll=(Resolve-Path -LiteralPath $AssemblyPath).Path
$assembly=if ($ShimPath) {
    [ObservationLoader]::new((Resolve-Path -LiteralPath $ShimPath).Path).LoadFromAssemblyPath($dll)
} else { [Reflection.Assembly]::LoadFrom($dll) }
$folder=(New-Item -ItemType Directory -Path (Join-Path $ScratchRoot ('obs-'+[guid]::NewGuid().ToString('N').Substring(0,10)))).FullName
function Set-TestField($obj,[string]$name,$value) {
    $obj.GetType().GetField($name,$members).SetValue($obj,$value.PSObject.BaseObject)
}
function Invoke-Observation([string]$name,[string]$mode='keep',[string]$frame='<emotion:emoji_smile_1>',
    [string]$words='嘿。',[string]$read='exact',[switch]$Later,[switch]$Reject,[switch]$Legacy,[switch]$StageSmile,
    [switch]$NoFinish,[switch]$Revoke,[switch]$Chain,[switch]$Partial,[switch]$Unshown,
    [switch]$Compare,[switch]$Quiet,[switch]$Invalidate,[switch]$Restart,[switch]$Decline,[switch]$Cancel,[switch]$AlterSpeech,
    [hashtable]$Sequence=$null) {
    $root=(New-Item -ItemType Directory -Path (Join-Path $folder $name)).FullName
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'data root'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    foreach ($n in 'TraceEnabled','SemanticRecallEnabled','VisionEnabled','EmbodiedRoomEnabled','EmbodiedCodeEnabled','NoteSupplementNotifyNativeInbox','PreviousStoryEnabled','PreviousStoryAutoRecallEnabled','StoryArchiveOnDemand','ExperimentalPublicFinalStream','PromptDumpEnabled','ResponseObservationEnabled','DialogueAutoThinkingEnabled','RuntimeContextAfterPlayer'){
      $config.$n=$false
    }
    if (!$ShimPath) { $config.B1MaterialPresentation='json' }
    $config.ModelProvider='deepseek'
    $config.Model='deepseek-flash'
    $config.AuxModel=$config.Model
    # Provider routing only. ObservationWire is an in-process HTTP handler.
    $config.BaseUrl='https://api.deepseek.com'
    $config.ApiKey='unused-offline'
    $config.DialogueThinkingMode=if($Compare){'off'}else{'high'}
    $config.ProactiveScopedReadEnabled=$true
    $config.EmbodiedIdleLifeEnabled=$true
    $config.RuntimeContextSeparateMessage=$true
    $config.DialogueSourceEnvelopeEnabled=$true
    $config.DialogueNativeToolsEnabled=$true
    $config.InterventionInquiryEnabled=$true
    if ($Sequence -and $Sequence['limit']) { $config.ReviewMaxRecords=$Sequence['limit'] }
    $config.ReviewContextMode='on_demand'
    $config.ReviewContextSlimSchema=!$Legacy
    $config.HistoryArrangementMode='preserve_turns'
    $config.HistoryWindowInMessages=$true
    $config.EmbodiedVerbsEnabled=$true
    @{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl;model=$config.Model};memory=@{};dialogue=@{intervention_inquiry_enabled=$true}} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$root/config.json" -Encoding utf8
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    if ($Compare) {
        $archive=New-ReadingExchange '小船的名字先别定。' None '要不先记个候选，叫它银梭？'
        $memory=New-ReadingStore
        $words='当时说的银梭只是候选吗？'
    }
    $inputkind=Invoke-BridgeMethod UtteranceAttribution InputKind @([Enum]::Parse($assembly.GetType('LilithBridge.ChoiceOutcomeKind'),'None'))
    function Add-SyntheticUtterance([string]$words,[DateTimeOffset]$when) {
        $id=if($ShimPath){''}else{$when.UtcTicks.ToString('x32')}
        Invoke-BridgeMethod $memory AddHistoryCore @('user',$words,$id,'chat','',$false,$when,$false,$inputkind,[Type]::Missing,$null,$null,$null)
    }
    $stamp=if($Compare){[DateTimeOffset]::UtcNow.AddMinutes(1)}else{[DateTimeOffset]::Parse('2026-12-27T11:23:39Z')}
    $transport=[ObservationWire]::new()
    $transport.Accept=!$Reject
    $transport.Slim=!$Legacy
    $transport.Question='我刚才怎么答的？'
    $transport.RetryText='补答。'
    $transport.Scopes.Enqueue('inspect')
    if ($mode -ne 'base') { $transport.Scopes.Enqueue($mode) }
    $ctrl=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($assembly.GetType('LilithBridge.BridgeController'))
    Set-TestField $ctrl _sessionState (New-BridgeObject SessionState)
    Set-TestField $ctrl _config $config
    Set-TestField $ctrl _memory $memory
    Set-TestField $ctrl _pendingStageInteractionLine ''
    Set-BridgeProperty $ctrl ParticipationClockForTests ([Func[single]]{ [single]1 })
    Set-TestField $ctrl ExpressEmotionForTests ([Delegate]::CreateDelegate([Func[string,bool]],$transport,'Submit'))
    $client=New-BridgeObject DeepSeekClient @($transport,$null)
    $null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
    $timeout=[Threading.CancellationTokenSource]::new([timespan]::FromSeconds(20))
    $turns=@()
    $endIndex=if ($Later -or $Chain){3}else{2}
    if ($Sequence) {
        $endIndex=2+$Sequence['later'].Count
        $transport.Question='当时发生了什么，后来还说过什么？'
        $transport.Query=$Sequence['search']
    }
    try {
        foreach ($j in 0..$endIndex) {
            $start=$transport.Bodies.Count
            if ($j -eq 0) {
                $query='我很好奇，你在聊天时是怎么决定什么时候停的？'
                $transport.Result=if ($StageSmile){'<emotion:emoji_smile_1>'}else{'等我想想。'}
                if ($Sequence) { $query='刚才那张纸还在吗？'; $transport.Result='在窗边。' }
                if ($Compare) { $query='那条小船还记得吗？'; $transport.Result='上次好像说定叫它风铃了。' }
            } elseif ($j -eq 1) {
                $query=$words
                $transport.Result=$frame
                if ($Chain) {
                    $transport.Note='我下一句会改口吗？'
                    $transport.Scopes.Enqueue('inspect')
                    $transport.Scopes.Enqueue('keep')
                }
            } elseif ($j -eq $endIndex) {
                $query=if($Sequence){$Sequence['live']}else{'你还记得刚才吗？'}
                if (!$Decline) { $transport.Scopes.Enqueue($read) }
                if ($Sequence -and $Sequence['continue']) { $transport.Scopes.Enqueue($Sequence['continue']) }
                $transport.Result='离线占位。'
                if ($Revoke) { $config.InterventionInquiryEnabled=$false }
                if ($Decline) { $query='不要翻聊天记录。' }
                if ($Restart) {
                    $memory=New-ReadingStore
                    $null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
                }
                if ($Quiet) {
                    $alone=New-BridgeObject DialogueRequest @($config,'',$null,'',$null,'proactive',$false)
                    foreach($flag in 'IsAutonomousImpulse','PersonalTime','IsEmbodiedParticipation') { Set-BridgeProperty $alone $flag $true }
                    Set-BridgeProperty $alone ReviewStore $memory
                    Set-BridgeProperty $alone ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
                    Set-BridgeProperty $alone ReviewDataRoot $root
                    Set-BridgeProperty $alone ReviewConfigRoot $root
                    $private=Invoke-BridgeMethod $memory ReadObservedTurn @($alone,$config,$timeout.Token)
                    Assert-Case ($null -ne $private -and (Get-BridgeProperty $private ProgramRead)) 'quiet reading'
                    Assert-Case ((Get-BridgeProperty $private Json) -match '我说够了' -and !(Get-BridgeProperty $alone ObservingReply)) 'quiet read bound a future question or missed its own'
                    Assert-Case (@(Get-BridgeProperty $private Pages).Count -eq 1) 'invented private speech'
                    $alone.Dispose()
                }
            } elseif ($Sequence) {
                $query=$Sequence['later'][$j-2].user
                $transport.Result=$Sequence['later'][$j-2].reply
            } else {
                $query='再过一会儿。'
                $transport.Result='好。'
            }
            $current=Add-SyntheticUtterance $query $stamp.AddMinutes($j)
            $mention=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
            try { $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config)) }
            finally { $mention.Dispose() }
            $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$false)
            # In legacy JSON the last bubble carries its event id. Keep the
            # synthetic prior event fixed across separate test stores.
            if (!$ShimPath -and $j -eq 0) { Set-TestField $owner '<Id>k__BackingField' ('f'*32) }
            Set-BridgeProperty $owner EncounterWorkspace (New-BridgeObject SealedEncounterWorkspace @($root))
            Set-BridgeProperty $owner ReviewDataRoot $root
            Set-BridgeProperty $owner ReviewConfigRoot $root
            Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
            Set-BridgeProperty $owner ReviewStore $memory
            Set-BridgeProperty $owner ReviewCurrentText $query
            Set-BridgeProperty $owner FutureAvailable $true
            $lineType=$assembly.GetType('LilithBridge.SessionState+PrivateLine')
            $slotType=$assembly.GetType('LilithBridge.SessionState+LineSlot')
            $slot=$slotType.GetConstructor(@($lineType)).Invoke(@(,$null))
            Set-BridgeProperty $owner LineAtStart $slot
            $context=''
            if ($Compare -and $j -eq 1) {
                $view=Invoke-BridgeMethod MemoryStore RenderExperienceBodyView @($archive,'lexical',$null,$null,$null,$false,$null,$false)
                $null=Invoke-BridgeMethod $owner BindContextSourceBodies @($view)
                $owner.GetType().GetProperty('B1HostFootprint',$members).GetValue($owner).AddRange($archive)
                $context=$view.Block
            }
            $job=Invoke-BridgeMethod $client SendAsync @($config,$query,$context,$null,$timeout.Token,$history,$false,$null,$true,$null,$true,
               'dialogue',(Get-BridgeProperty $owner Id),$true,$owner,$memory,$null,$null,$null,$null,$null,$null)
            $reply=$job.GetAwaiter().GetResult()
            Assert-Case (!$reply.Error) "$name send $j failed $($reply.Error)"
            $req=Get-BridgeProperty $owner Id
            $solo=Get-BridgeProperty $reply StandaloneEmotion
            $turns+=[pscustomobject]@{ Start=$start; Calls=$transport.Bodies.Count-$start; Text=$reply.Text; Solo=$solo
                Observed=$null -ne (Get-BridgeProperty $owner ObservingReply); Omit=Get-BridgeProperty $owner SetAsideEveryday
                InputTurn=$current; Displayed=$null; Owner=$owner }
            if ($j -eq $endIndex){break}
            Set-TestField $ctrl _activeDialogue $owner
            $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($current.EventId,$req)
            if ($Cancel -and $j -eq 1) {
                $null=Invoke-BridgeMethod $owner Cancel
                Assert-Case (!(Invoke-BridgeMethod $ctrl TrySettleExpression @($reply))) 'cancelled dispatch'
                $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($current.EventId,$req,'cancelled',$false,'',0,$null)
                continue
            }
            if ($solo) {
                $settled=Invoke-BridgeMethod $ctrl TrySettleExpression @($reply)
                $historyAfter=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config))
                $fake=@($historyAfter|Where-Object { $_.Role -eq 'assistant' -and $_.SourceEventId -ceq $current.EventId })
                Assert-Case (!$fake.Count) "$name expression entered shared history"
                Assert-Case ($settled -eq !$Reject) "$name expression dispatch $j"
                Assert-Case ($Reject -or !(Invoke-BridgeMethod $ctrl TrySettleExpression @($reply))) "$name duplicate"
                if (!$settled) {
                    $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($current.EventId,$req,'not_shown',$false,'',0,$null)
                }
                continue
            }
            Assert-Case (!!$reply.Text) "$name empty response $j"
            $saved=Invoke-BridgeMethod $memory CaptureGeneratedReply @($reply,$null)
            Assert-Case $saved.Succeeded ('capture: '+$saved.Reason)
            $delivery=New-BridgeObject ReplyDeliveryRecord
            $delivery.RequestId=$reply.RequestId
            $delivery.AttemptId=(Get-BridgeProperty $reply Response).AttemptId
            $delivery.UserEventId=$current.EventId
            Set-BridgeProperty $reply Delivery $delivery
            $null=Invoke-BridgeMethod $delivery MarkGenerated @($reply.Text)
            $stopped=$j -eq 1 -and ($Partial -or $Unshown)
            $pieces=[string[]]@($reply.Text)
            if ($stopped){ $pieces=[string[]]@('前半句。','后半句是未交付的秘密。') }
            $plan=Invoke-BridgeMethod BubbleChunks BuildStreamingPlan @($reply.Text,$pieces)
            Assert-Case ($plan.IsValid -and $plan.RenderedText -ceq $reply.Text) 'bad plan'
            $queue=$delivery.GetType().GetMethod('MarkQueued',$members,$null,[type[]]@($plan.GetType()),$null)
            $mark=$delivery.GetType().GetMethod('MarkShown',$members,$null,[type[]]@([int],[string]),$null)
            $null=$queue.Invoke($delivery,@($plan))
            if ($stopped) {
                if ($Partial) {
                    Assert-Case ($mark.Invoke($delivery,@(0,$pieces[0]))) 'first bubble'
                    $shown=Invoke-BridgeMethod $memory AddDisplayedReply @($reply,$pieces[0],($req+':0'),$stamp.AddMinutes($j).AddSeconds(2),$true)
                    $receipt=Invoke-BridgeMethod $memory RecordGeneratedDisplay @($reply,$shown,0,$pieces[0])
                    Assert-Case $receipt.Succeeded 'partial display'
                }
                $null=Invoke-BridgeMethod $delivery Complete @('cancelled','fixture',(2-$delivery.ShownChunks.Count),($reply.Text.Length-$delivery.DeliveredChars))
                # Drive the actual terminal callback. Only suppress Unity audio teardown.
                $reply.DeliveredText=$delivery.DeliveredText
                Set-TestField $ctrl _endingSession $true
                $null=Invoke-BridgeMethod $ctrl OnAiDeliveryEnded @($reply,'cancelled')
                Set-TestField $ctrl _endingSession $false
                Assert-Case (!$delivery.IsFullyDelivered) 'unfinished delivery'
                continue
            }
            Assert-Case ($mark.Invoke($delivery,@(0,$reply.Text))) 'simulated display failed'
            $shown=Invoke-BridgeMethod $memory AddDisplayedReply @($reply,$reply.Text,($req+':0'),$stamp.AddMinutes($j).AddSeconds(2),$true)
            $turns[-1].Displayed=$shown
            $receipt=Invoke-BridgeMethod $memory RecordGeneratedDisplay @($reply,$shown,0,$reply.Text)
            Assert-Case $receipt.Succeeded ('display receipt: '+$receipt.Reason)
            $null=Invoke-BridgeMethod $delivery Complete @('completed','',0,0)
            Assert-Case $delivery.IsFullyDelivered 'failed to close fixture'
            $reply.DeliveredText=$delivery.DeliveredText
            if ($NoFinish -and $j -eq 1) {
                # A displayed row alone cannot settle the pending turn.
                $null=Invoke-BridgeMethod $ctrl SettlePrivateLine @($reply)
            } else { $null=Invoke-BridgeMethod $ctrl OnAiDeliveryEnded @($reply,'completed') }
        }
        $packets=@($transport.Bodies|ForEach-Object {$_|ConvertFrom-Json -AsHashtable -Depth 100})
        $content=$packets[-1].messages[-1]
        $following=$null
        if ($Sequence -and $Sequence['continue']) {
            Assert-Case ($content.role -ceq 'tool') "$name missing subsequent read"
            $following=$content.content|ConvertFrom-Json -AsHashtable -Depth 64
            $content=$packets[-2].messages[-1]
        }
        if ($Decline) {
            Assert-Case (!(Get-BridgeProperty $turns[-1].Owner CanReadAnswerQuestion)) 'explicit refusal ignored'
            Assert-Case ($null -eq (Invoke-BridgeMethod $memory ReadObservedTurn @($turns[-1].Owner,$config,$timeout.Token))) 'refusal disclosed observation'
            $scene=$null
        } else {
            Assert-Case ($content.role -ceq 'tool') "$name missing read receipt"
            $scene=$content.content|ConvertFrom-Json -AsHashtable -Depth 60
        }
        if ($Sequence -and !$BeforeFeedback -and $scene -and $scene.status -ceq 'ok') {
            $opened=Get-BridgeProperty $turns[-1].Owner OpenedSpeech
            $bubble=Get-BridgeProperty $opened ExchangeReply
            Assert-Case (($null -ne $bubble) -eq $scene.Contains('你当时在气泡里说')) "$name cross-turn bubble attribution"
            if ($bubble) { Assert-Case ($bubble.Text -ceq $scene.你当时在气泡里说.原话) "$name substituted reply" }
            Assert-Case (@(Get-BridgeProperty $opened Pages).Count -le $config.ReviewMaxRecords) "$name read limit"
            $use=[Func[bool]]{ $true }
            Assert-Case (Invoke-BridgeMethod $memory TryUseLogicalMessageRead @($opened,$query,$config,$use)) "$name source admission"
            if ($Sequence['withdraw']) {
                Set-ReadingArchive $turns[$Sequence['withdraw']].InputTurn 'unreadable'
                Assert-Case (!(Invoke-BridgeMethod $memory TryUseLogicalMessageRead @($opened,$query,$config,$use))) "$name withdrawal ignored"
                $fresh=Invoke-BridgeMethod $memory ReadObservedTurn @($turns[-1].Owner,$config,$timeout.Token)
                if ($fresh) {
                    Assert-Case ((Get-BridgeProperty $fresh Json) -notmatch '我也想拿一角') "$name crossed a gap"
                }
            }
            if ($Sequence['revoke']) {
                $config.InterventionInquiryEnabled=$false
                Assert-Case (!(Invoke-BridgeMethod $memory TryUseLogicalMessageRead @($opened,$query,$config,$use))) "$name live permission lost"
            }
        }
        if ($Invalidate -or $AlterSpeech) {
            $opened=Get-BridgeProperty $turns[-1].Owner OpenedSpeech
            $use=[Func[bool]]{ $true }
            Assert-Case (Invoke-BridgeMethod $memory TryUseLogicalMessageRead @($opened,$query,$config,$use)) "$name read valid before change"
            if ($AlterSpeech) { Set-ReadingArchive $turns[1].Displayed 'changed_fixture' }
            else { Set-ReadingArchive $turns[1].InputTurn 'unreadable' }
            Assert-Case (!(Invoke-BridgeMethod $memory TryUseLogicalMessageRead @($opened,$query,$config,$use))) "$name stale read"
            Assert-Case ($null -eq (Invoke-BridgeMethod $memory ReadObservedTurn @($turns[-1].Owner,$config,$timeout.Token))) "$name fallback to disjoint turn"
        }
        return [pscustomobject]@{Name=$name; Turns=$turns; Packets=$packets; Scene=$scene
            Before=$packets[$turns[1].Start]; Wire=$transport; Following=$following }
    } finally {
        foreach ($turn in $turns) { $turn.Owner.Dispose() }
        $client.Dispose()
        $timeout.Dispose()
    }
}

function Test-ReplyTrace([hashtable]$options) {
    $name=$options['name']
    $case=Invoke-Observation @options
    $scene=$case.Scene
    $active=$case.Turns[1]
    $sent=$case.Before | ConvertTo-Json -Depth 100 -Compress
    $lookup=$case.Packets[$case.Turns[-1].Start] | ConvertTo-Json -Depth 100 -Compress
    $hasNote=$options['mode'] -ne 'base' -and $name -ne 'failed-stage'
    Assert-Case ($active.Observed -eq $hasNote -and $active.Omit -eq ($options['mode'] -eq 'drop')) "$name binding"
    Assert-Case ($sent -notmatch '我说够了|我下一句会改口吗|你给自己留过一个问题') "$name biased observation"
    Assert-Case ($sent -match '单独一个 <emotion:名称>') "$name choice missing"
    Assert-Case ($lookup -notmatch '我说够了|我下一句会改口吗|未交付的秘密|只向游戏提交了表情') "$name leaked private material before reading"
    Assert-Case ($case.Packets[$case.Turns[-1].Start].messages[0].content -notmatch '你给自己留过一个问题') "$name static prompt"
    if ($active.Solo -and !$options['Cancel']) {
        Assert-Case (!$active.Text -and $active.Solo -ceq 'emoji_smile_1' -and $case.Wire.Label -ceq $active.Solo) "$name wrong expression"
        Assert-Case ($case.Wire.Sent -eq (1+[int][bool]$options['StageSmile'])) "$name repeated dispatch"
        if (!$options['Chain']) { Assert-Case ($active.Calls -eq 1) "$name prompted for filler" }
        $next=$case.Packets[$case.Turns[2].Start].messages
        Assert-Case (!@($next|Where-Object { $_.role -eq 'assistant' -and $_.content -match 'emoji_smile|我说够了|补答' }).Count) "$name invented history"
    }
    if ($options['Cancel']) { Assert-Case ($case.Wire.Sent -eq 0) 'Cancelled expression escaped' }
    if ($options['Decline']) { Assert-Case ($null -eq $scene) 'Recall declined'; return $case }
    if (!$hasNote -or $name -in 'revoke','mixed','retake','unfinished','restart','cancel') {
        Assert-Case ($scene.status -ne 'ok' -and !$scene.Contains('你留给自己的问题')) "$name should not have an observation"
        return $case
    }
    if ($options['Chain']) {
        Assert-Case ($case.Turns[2].Observed -and $scene['你留给自己的问题'] -eq '我下一句会改口吗？') 'next question not independent'
        Assert-Case ($scene['你当时在气泡里说'].原话 -eq '好。') 'wrong second reply'
        Assert-Case (($case.Packets[$case.Turns[2].Start]|ConvertTo-Json -Depth 100 -Compress) -notmatch '我说够了|我下一句会改口吗|你给自己留过一个问题') 'chain preloaded'
        return $case
    }
    Assert-Case ($scene.status -eq 'ok' -and $scene['你留给自己的问题'] -ceq '我说够了会不会只笑一下？') "$name wrong question"
    Assert-Case ($scene['那时对方说'].原话 -ceq $active.InputTurn.Text) "$name wrong input"
    $first=$case.Packets[$case.Turns[2].Start].messages|ConvertTo-Json -Compress -Depth 60
    Assert-Case ($first.Contains('你给自己留过一个问题')) "$name missing one-time notice"
    if ($options['Later']) {
        Assert-Case (!$lookup.Contains('你给自己留过一个问题')) "$name repeated notice"
        Assert-Case ($lookup.Contains('ref=after_reply')) "$name locator vanished"
    }
    $conditions=$scene['那次答话前的记录']
    Assert-Case ($conditions.Contains('你选择暂时搁下') -eq ($options['mode'] -eq 'drop')) "$name wrong actual guidance"
    if ($active.Solo) {
        Assert-Case (!$scene.Contains('你当时在气泡里说') -and $scene.程序处理.Contains('没有发气泡')) "$name invented speech"
        if ($options['Reject']) {
            Assert-Case ($scene.程序处理.Contains('没有收到提交成功') -and !$scene.程序处理.Contains('只向游戏提交了')) 'failed submission promoted'
        } else {
            Assert-Case ($scene.程序处理.Contains('只向游戏提交了表情 emoji_smile_1') -and $scene.程序处理.Contains('无法确定')) "$name missing qualified receipt"
        }
    } elseif ($options['Partial'] -or $options['Unshown']) {
        Assert-Case (($scene|ConvertTo-Json -Depth 12 -Compress) -notmatch '未交付的秘密') 'draft leak'
        if ($options['Partial']) {
            Assert-Case ($scene.程序处理.Contains('中断') -and $scene['你当时在气泡里说'].原话 -ceq '前半句。') 'partial speech'
        } else {
            Assert-Case (!$scene.Contains('你当时在气泡里说') -and $scene.程序处理.Contains('没有可核对')) 'unshown speech'
        }
    } else {
        Assert-Case ($scene['你当时在气泡里说'].原话 -ceq $active.Text -and $case.Wire.Sent -eq 0) "$name wrong bubble"
        if ($name.StartsWith('retry')) {
            Assert-Case ($active.Calls -eq 2 -and $active.Text -eq '补答。' -and $conditions.Contains('补答请求')) "$name lost retry"
        } else { Assert-Case ($active.Calls -eq 1 -and !$conditions.Contains('补答请求')) "$name fabricated retry" }
    }
    if ($options['Compare']) {
        Assert-Case ($sent.Contains('单看当时的原话') -and $conditions.Contains('。附有旧事核对提示。')) "$name lost comparison"
    }
    if ($options['words']) {
        Assert-Case ($sent.Contains('如果是替他拟消息') -and $conditions.Contains('附有代拟消息提示')) "$name lost wording"
    }
    return $case
}

function Get-ComparableBody([string]$body) {
    # The legacy JSON B1 view allocates a new per-request citation prefix.
    # In the normal view require verbatim equality, including the tool schema.
    if ($ShimPath) { return $body }
    return $body -creplace 'm[0-9a-f]{8}-(?=[0-9])','mNONCE-'
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
try {
    if ($Feedback -or $BeforeFeedback) {
        . "$SupportRoot/TurnSequenceCases.ps1"
        return
    }
    $stopped='前半句。后半句是未交付的秘密。'
    $retry='<emotion:emoji_smile_1><emotion:emoji_smile_1>'
    $list=@(
        @{name='base';mode='base'}, @{name='keep'}, @{name='drop';mode='drop'},
        @{name='normal';frame='嗯。'}, @{name='say';frame='嗯。<emotion:emoji_smile_1>'},
        @{name='json';frame='{"text":"","emotion":"emoji_smile_1"}'},
        @{name='later';Later=$true}, @{name='later-text';Later=$true;frame='嗯。'},
        @{name='latest';read='latest'}, @{name='legacy';Legacy=$true}, @{name='quiet';Quiet=$true},
        @{name='stage';StageSmile=$true}, @{name='chain';Chain=$true},
        @{name='reject';Reject=$true}, @{name='failed-stage';Reject=$true;StageSmile=$true},
        @{name='retry';frame=$retry}, @{name='retry-drop';frame=$retry;mode='drop'},
        @{name='part';frame=$stopped;Partial=$true}, @{name='unshown';frame=$stopped;Unshown=$true},
        @{name='revoke';Revoke=$true}, @{name='mixed';read='mixed'}, @{name='retake';read='retake'},
        @{name='unfinished';frame='好';NoFinish=$true}, @{name='restart';Restart=$true},
        @{name='decline';Decline=$true}, @{name='cancel';Cancel=$true},
        @{name='alter-speech';AlterSpeech=$true;frame='好。'},
        @{name='invalidate';Invalidate=$true}, @{name='invalidate-text';Invalidate=$true;frame='嗯。'}
    )
    foreach ($mode in 'keep','drop') {
        $list+=@{name="words-$mode";mode=$mode;words='他在问我几点到，帮我回一句，七点。';frame='我七点到。'}
        $list+=@{name="compare-$mode";mode=$mode;Compare=$true}
    }
    $cases=@{}
    foreach($item in $list) { $cases[$item.name]=Test-ReplyTrace $item }
    $base=$cases.base
    $keep=$cases.keep
    $drop=$cases.drop
    $bm=$base.Wire.Bodies[$base.Turns[1].Start]
    $km=$keep.Wire.Bodies[$keep.Turns[1].Start]
    Assert-Case ((Get-ComparableBody $bm) -ceq (Get-ComparableBody $km)) 'Observation changed the HTTP request body'
    $daily=[Environment]::NewLine+$assembly.GetType('LilithBridge.DeepSeekClient').GetField('EverydayDeepSeek',$members).GetRawConstantValue()
    $system=$keep.Before.messages[0].content
    Assert-Case ($system.EndsWith($daily) -and $system.Replace($daily,'') -ceq $drop.Before.messages[0].content) 'Wrong paragraph removed'
    $other=$drop.Before.messages[0].content
    $drop.Before.messages[0].content=$system
    Assert-Case ((Get-ComparableBody ($keep.Before|ConvertTo-Json -Depth 100 -Compress)) -ceq (Get-ComparableBody ($drop.Before|ConvertTo-Json -Depth 100 -Compress))) 'Set aside changed other request fields'
    $drop.Before.messages[0].content=$other
    if ($DemoPath) {
        $receipts=[ordered]@{}
        foreach($key in 'keep','drop','reject','part','unshown','retry','later-text') { $receipts[$key]=$cases[$key].Scene }
        [ordered]@{
            条件='全合成，模型和游戏表情接口由进程内替身模拟。以下为实际生成的工具回执。'
            程序=(Get-FileHash -LiteralPath $dll).Hash
            通过场景=$cases.Count
            记忆材料格式=if($ShimPath){'natural'}else{'json，仅比较时统一每次随机生成的来源短号前缀'}
            留问前后下一句请求体逐字一致=($bm -ceq $km)
            只搁下的引导字符数=$daily.Length
            普通留问和搁下的请求次数=@($base.Turns[1].Calls,$keep.Turns[1].Calls,$drop.Turns[1].Calls)
            回看=$receipts
        } | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $DemoPath -Encoding utf8
    }
    Write-Output "PASS $($cases.Count) synthetic conversations. Request comparison passed, omitted exactly $($daily.Length) characters by choice."
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
}
