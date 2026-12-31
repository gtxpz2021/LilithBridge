#requires -Version 7.2
# Synthetic dialogue and the actual renderer, request serializer, tool parser
# and read-side checks. No HTTP, model, Unity process or daily archive.
param([Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot=[IO.Path]::GetTempPath(), [string]$ReferenceRoot='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function New-VisibleOwner {
    $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $owner ReviewStore $memory
    return $owner
}
function New-VisibleBlock([object[]]$rows,[string]$kind) {
    $typed=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$rows.Count)
    for ($k=0;$k -lt $rows.Count;$k++) { $typed[$k]=$rows[$k].PSObject.BaseObject }
    $view=Invoke-BridgeMethod MemoryStore RenderExperienceBodyView @($typed,$kind,$null,$null,$null,$false,$null,$false)
    $null=Invoke-BridgeMethod $request BindContextSourceBodies @($view)
    $list=$request.GetType().GetProperty('B1HostFootprint',$members).GetValue($request)
    $list.AddRange($typed)
    return $view
}
function Get-VisiblePacket([string]$context,[switch]$WrongCarrier,[switch]$Omit,[switch]$Measure) {
    $dynamic=Invoke-BridgeMethod DeepSeekClient BuildDynamicContext @($context)
    $empty=[array]::CreateInstance($assembly.GetType('LilithBridge.ProjectedHistoryTurn'),0)
    $material=Invoke-BridgeMethod DialogueMaterialEnvelope Build @($dynamic,$empty,$query,$null,$false,$false,$false,'','')
    $carrier=[Collections.Generic.Dictionary[string,object]]::new()
    $carrier['role']='user'
    $carrier['content']=$material
    $receipt=New-BridgeObject VisibleArchiveCarrier @($carrier,$material,$null)
    Set-BridgeProperty $request VisibleArchiveCarrier $receipt
    $payload=[Collections.Generic.Dictionary[string,object]]::new()
    $prefix=if ($Omit) {'x'*262144} elseif ($Measure) {'a'*16384} else {'static'}
    $wire=if ($WrongCarrier) {[Collections.Generic.Dictionary[string,object]]::new($carrier)} else {$carrier}
    $payload['messages']=[object[]]@(@{role='system';content=$prefix},$wire,@{role='user';content=$query})
    [object[]]$offerArgs=@($request.PSObject.BaseObject,$null)
    $offerFn=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('NativeToolDefinitions',$members)
    $payload['tools']=$offerFn.Invoke($null,$offerArgs)
    $json=Invoke-BridgeMethod DeepSeekClient SerializeVisibleArchivePayload @($config,$payload,$request,$offerArgs[1],$null)
    if ($Measure) { $script:visibleBytes=[Text.Encoding]::UTF8.GetByteCount($json) }
    $packet=$json | ConvertFrom-Json -Depth 36
    Assert-Case ($packet.messages[0].content -ceq $prefix -and $packet.messages[-1].content -ceq $query) 'Player or prefix changed'
    $actual=$packet.messages[1].content
    Assert-Case ($actual.StartsWith($material,[StringComparison]::Ordinal)) 'Original material was rewritten'
    $map=@{}
    foreach ($m in [regex]::Matches($actual.Substring($material.Length),'((?:关联|语义)原话\d+)=(#v[a-f0-9]{8})')) {
        $map.Add($m.Groups[1].Value,$m.Groups[2].Value)
    }

    return $map
}
function Convert-VisibleCall([string]$ref,[bool]$expected=$true) {
    $json=@{scope='archive_search';question=$query;ref=$ref} | ConvertTo-Json -Compress
    [object[]]$arguments=@($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
        Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    Assert-Case ($parser.Invoke($null,$arguments) -eq $expected) "Wrong decision for $ref"
    if ($expected) { return $arguments[2] }
}
function Get-VisiblePage([string]$ref,[string]$direction,[string]$expected) {
    $read=Convert-VisibleCall $ref
    Assert-Case ($read.Traversal.Scope -ceq $direction -and $read.Traversal.ShownOnly) 'Displayed-only scope lost'
    Assert-Case ((Get-BridgeProperty $read.Traversal AnchorVersion).Length -gt 0) 'No version guard'
    $page=Invoke-BridgeMethod $memory CaptureExperienceTraversal @($query,$read.Message.Reference,$config,$read.Traversal,[Threading.CancellationToken]::None,$null)
    Assert-Case ($null -ne $page) 'The displayed answer is not addressable'
    $body=Get-BridgeProperty $page Json
    Assert-Case ($body.Contains($expected) -and !$body.Contains('generated_public_answer') -and !$body.Contains($undelivered)) 'Wrong source or leaked generation'
    Assert-Case (Invoke-BridgeMethod $memory TryUseExperienceTraversal @($page,$query,$config,$accept)) 'Fresh page failed outbound validation'
    return $page
}

function New-VisibleAnswer($question,[int]$pieces) {
    [string[]]$parts=@(for ($i=0;$i -lt $pieces;$i++) {
        $start=[int][math]::Floor($i*$words.Length/$pieces)
        $end=[int][math]::Floor(($i+1)*$words.Length/$pieces)
        $words.Substring($start,$end-$start)
    })
    $parts+=$undelivered
    $answer=New-BridgeObject ApiResult
    Set-BridgeProperty $answer GenerationConfig $config
    $answer.SourceUserEventId=$question.EventId
    $answer.Text=$parts -join ''
    $response=Get-BridgeProperty $answer Response
    $response.BodyComplete=$true
    $response.Outcome='success'
    $response.FinishReason='stop'
    $saved=Invoke-BridgeMethod $memory CaptureGeneratedReply @($answer,$null)
    Assert-Case $saved.Succeeded 'Capture failed'
    $delivery=New-BridgeObject ReplyDeliveryRecord
    $delivery.RequestId=$answer.RequestId
    $delivery.AttemptId=$response.AttemptId
    $delivery.UserEventId=$question.EventId
    Set-BridgeProperty $answer Delivery $delivery
    $null=Invoke-BridgeMethod $delivery MarkGenerated @($answer.Text)
    $plan=Invoke-BridgeMethod BubbleChunks BuildStreamingPlan @($answer.Text,$parts)
    $queue=$delivery.GetType().GetMethod('MarkQueued',$members,$null,[type[]]@($plan.GetType()),$null)
    $mark=$delivery.GetType().GetMethod('MarkShown',$members,$null,[type[]]@([int],[string]),$null)
    $null=$queue.Invoke($delivery,@($plan))
    $shown=@(for($i=0;$i -lt $pieces;$i++) {
        Assert-Case ($mark.Invoke($delivery,@($i,$parts[$i]))) 'Display failed'
        $row=Invoke-BridgeMethod $memory AddDisplayedReply @($answer,$parts[$i],($answer.RequestId+':'+$i),[DateTimeOffset]::UtcNow,$true)
        $record=Invoke-BridgeMethod $memory RecordGeneratedDisplay @($answer,$row,$i,$parts[$i])
        Assert-Case $record.Succeeded 'Display receipt failed'
        $row
    })
    $null=Invoke-BridgeMethod $delivery Complete @('interrupted','',1,$undelivered.Length)
    $end=Invoke-BridgeMethod $memory RecordGeneratedEnd @($answer,'interrupted')
    Assert-Case ($end.Succeeded -and !$delivery.IsFullyDelivered) 'Fixture must have a hidden tail'
    return ,$shown
}

function Test-VisibleEntry([int]$pieces) {
    $root=Join-Path $run "$pieces"
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.ReviewContextMode='on_demand'
    $config.ReviewContextSlimSchema=$true
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $query='我记得好像跟车筐有关系。'
    $question=New-ReadingInput '外婆带来的鸡蛋，路上颠得厉害，她怕碎。' None
    $words='先给每个套只干净的旧袜子，再一排排码进车筐。'
    $undelivered='这截未展示的草稿不属于旧话。'
    $shown=New-VisibleAnswer $question $pieces
    $next=New-ReadingInput '袜口拧一下就不用打结了。' None
    $unrelated=New-ReadingInput '自行车的车筐上挂着一个布娃娃。' None
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $request=New-VisibleOwner
    $accept=[Func[bool]]{return $true}
    try {
        $one=New-VisibleBlock (@($question)+$shown) lexical
        $two=New-VisibleBlock @($unrelated) semantic
        $context=$one.Block+[Environment]::NewLine+$two.Block
        Set-BridgeProperty $request SourceEnvelope $false
        Assert-Case ((Get-VisiblePacket $context).Count -eq 0) 'Unattributed material got a handle'
        $null=Invoke-BridgeMethod $request SelectNativeCarrier
        $map=Get-VisiblePacket $context
        Assert-Case ($map.Count -eq 3 -and $map['关联原话1'] -cne $map['语义原话1']) "Expected three unambiguous handles in $pieces; count $($map.Count)"
        $ref=$map['关联原话2']
        $detail=Get-VisiblePage $ref exchange $words
        $after=Get-VisiblePage ('after:'+$ref) after $next.Text
        $client=New-BridgeObject DeepSeekClient @($null,$null)
        $sources=[Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
        Assert-Case ((Get-BridgeProperty $request ReadLimit) -eq 2 -and (Get-BridgeProperty $request ReviewCalls) -eq 0) 'Automatic lookup consumed or enlarged the read budget'
        $step=Convert-VisibleCall ('after:'+$ref)
        Assert-Case (Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$step)) 'First read refused'
        $result=Invoke-BridgeMethod $client ExecuteExperienceTraversal @($config,$request,$step,$memory,[Threading.CancellationToken]::None,$sources,$null)
        $linked=Invoke-BridgeMethod $request WithVisibleTraversalReferences @($result)
        Assert-Case ($null -ne $linked) 'Missing reverse locators'
        $rows=($linked.Json | ConvertFrom-Json -Depth 64).entries
        $reverse=@($rows | Where-Object {$_.entry_kind -ceq 'source' -and $_.text -ceq $next.Text})
        Assert-Case ($reverse.Count -eq 1 -and $reverse[0].ref -cmatch '^#v[a-f0-9]{8}$') 'Wrong reverse locator'
        $follow=$reverse[0].ref
        Assert-Case ($map.Values -cnotcontains $follow) 'Neighbour was already in the first request'
        Convert-VisibleCall $follow $false
        $null=Invoke-BridgeMethod $request BindVisibleTraversalReferences @($after,'{"entries":[]}')
        Convert-VisibleCall $follow $false
        Assert-Case (Invoke-BridgeMethod $request RegisterReviewOutcome @($linked,[Action]{})) 'Cannot register page'
        Assert-Case ((Get-VisiblePacket $context)['关联原话2'] -ceq $ref) 'Alias changed on first continuation'
        $back=Convert-VisibleCall ('before:'+$follow)
        Assert-Case (Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$back)) 'Second read refused'
        $before=Get-VisiblePage ('before:'+$follow) before $words
        $origin=$detail.Graph.Nodes | Where-Object Reference -CEQ $detail.Graph.Anchor
        Assert-Case ($origin.Unit.Role -ceq 'assistant' -and $origin.Unit.Members.Count -eq $pieces -and
            $origin.Unit.Text -ceq $words -and !$origin.Unit.TailKnown -and $origin.Unit.HeadKnown) 'Wrong bubble ownership'
        Assert-Case ($after.Graph.Nodes[0].Unit.Text -ceq $question.Text -and $before.Graph.Nodes[0].Unit.Text -ceq $question.Text) 'Changed event order'
        Assert-Case (!(Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$step))) 'A third review slipped through'
        Assert-Case ((Get-VisiblePacket $context).Count -eq 0) 'Exhausted request still offered new reads'
        $request.Dispose()
        $request=New-VisibleOwner
        Assert-Case ((Get-VisiblePacket $context).Count -eq 0) 'Printed labels were enough to mint a pointer'
        $one=New-VisibleBlock (@($question)+$shown) lexical
        $two=New-VisibleBlock @($unrelated) semantic
        $fresh=Get-VisiblePacket $context
        Assert-Case ($fresh.Count -eq 3 -and $fresh['关联原话2'] -cne $ref) 'Alias crossed request boundary'
        Convert-VisibleCall $ref $false
        Convert-VisibleCall $follow $false
        $ref=$fresh['关联原话2']
        Assert-Case ((Get-VisiblePacket $context)['关联原话2'] -ceq $ref) 'Same transcript lost its alias'
        Convert-VisibleCall '#v-not-offered' $false
        Convert-VisibleCall '#1' $false
        $pending=Invoke-BridgeMethod $request ReserveVisibleArchiveAlias
        Convert-VisibleCall $pending $false
        Assert-Case (!(Invoke-BridgeMethod $request RegisterVisibleArchiveUnit @($origin.Unit,$ref))) 'Collision overwrote a prior handle'
        Assert-Case ((Get-VisiblePacket $context -WrongCarrier).Count -eq 0) 'Unowned quoted context accepted'
        Convert-VisibleCall $ref $false
        Assert-Case ((Get-VisiblePacket $context -Omit).Count -eq 0) 'Over-budget legend emitted'
        $fullMap=Get-VisiblePacket $context -Measure
        $cap=$script:visibleBytes-1
        $config.FinalOutboundMaxUtf8Bytes=$cap
        try {
            $partialMap=Get-VisiblePacket $context -Measure
            Assert-Case ($script:visibleBytes -le $cap -and $partialMap.Count -gt 0 -and
                $partialMap.Count -lt $fullMap.Count) 'No partial legend at a tight transport boundary'
            foreach ($label in $fullMap.Keys) {
                $null=Convert-VisibleCall $fullMap[$label] ($partialMap.ContainsKey($label))
            }
        } finally { $config.FinalOutboundMaxUtf8Bytes=0 }
        Assert-Case ((Get-VisiblePacket ($one.Block+$one.Block)).Count -eq 0) 'Duplicate carrier accepted'
        Assert-Case ((Get-VisiblePacket ($one.Block.Substring(0,$one.Block.Length-8))).Count -eq 0) 'Clipped material received a handle'
        if ($pieces -gt 1) {
            $subset=New-VisibleBlock $shown[0..($pieces-2)] lexical
            Assert-Case ((Get-VisiblePacket $subset.Block).Count -eq 0) 'A shorter prefix received the complete message handle'
        }
        $map=Get-VisiblePacket $context
        $ref=$map['关联原话2']
        $null=Invoke-BridgeMethod $request ResetRevisitToolContext
        Convert-VisibleCall $ref $false
        $later=Get-VisiblePacket $context
        Assert-Case ($later['关联原话2'] -cne $ref) 'Handle reused after transcript reset'
        $late=''
        if ($pieces -eq 1) {
            Set-ReadingBoundary '限制提及：旧袜子'
            Convert-VisibleCall $later['关联原话2'] $false
        } elseif ($pieces -eq 4) {
            Set-ReadingArchive $shown[1] 'changed-kind'
            Convert-VisibleCall $later['关联原话2'] $false
        } else {
            Set-ReadingBoundary ('更正原话：“'+$question.Text+'”→“那天是邻居家的。”')
            Convert-VisibleCall $later['关联原话1'] $false
        }
        Assert-Case (!(Invoke-BridgeMethod $memory TryUseExperienceTraversal @($detail,$query,$config,$accept))) 'Stale page remained deliverable'
        $ordinary=Convert-VisibleCall ''
        Assert-Case ($ordinary.Mode -ceq 'discover') 'Ordinary search unavailable'
        Set-BridgeProperty $request ReviewCurrentText '不要翻以前的聊天记录'
        Assert-Case ((Get-VisiblePacket $context).Count -eq 0) 'Refusal did not close the entry'
        Write-Output "PASS $pieces displayed parts, private tail, lookup, navigation, stale and omitted pointers"
    } finally { $request.Dispose() }
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('visible-'+[guid]::NewGuid().ToString('N').Substring(0,12))
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    if ($ReferenceRoot) {
        foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
            $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
        }
    }
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach ($n in 1,4,9) { Test-VisibleEntry $n }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^visible-[a-f0-9]{12}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
