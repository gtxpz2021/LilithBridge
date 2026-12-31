#requires -Version 7.2
# Synthetic stores only. Inject just the lexical rows and worker hits.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$SupportRoot=$PSScriptRoot,
    [string]$ScratchRoot=[IO.Path]::GetTempPath(),[string]$ReferenceRoot='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$SupportRoot/BridgeTestSupport.ps1"
. "$SupportRoot/ReadingTestSupport.ps1"

function Convert-Turns([object[]]$rows) {
    $typed=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$rows.Count)
    for ($i=0;$i -lt $rows.Count;$i++) { $typed[$i]=$rows[$i].PSObject.BaseObject }
    return ,$typed
}
function New-Hit($target,[bool]$complete) {
    $hits=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),1)
    $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($target.Text)
    $hits[0]=New-BridgeObject SemanticRecallCandidate @($target.EventId,$digest,0.91,0,0,'utterance','',1)
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    New-BridgeObject SemanticRecallResult @('fixture',$hash,$revision,'test',$hits,'',$complete,$root,'',$domain,1L,1L,1L)
}
function New-Basis([string]$name) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.ReflectionEnabled=$false
    $config.ReviewContextMode='on_demand'
    $config.ReviewContextSlimSchema=$true
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $query='清早出门，路过桥边的摊位，换了块粉色招牌。'
    $one=New-ReadingExchange '我表妹周日去河岸边卖花。' None '就在桥头那排吗？'
    if ($name -eq 'separate') { $memory=New-ReadingStore }
    $two=New-ReadingExchange '嗯，她把招牌放在柳树下了。' None '小心下雨呀。'
    $three=New-ReadingInput '我给自己留了三朵金盏花。' None
}

function Test-Join {
    . New-Basis 'order'
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    $request=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    try {
        Set-BridgeProperty $request ReviewDataRoot $root
        Set-BridgeProperty $request ReviewConfigRoot $root
        Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        Set-BridgeProperty $request ReviewStore $memory
        $state=New-BridgeObject SessionState
        $lex=$assembly.GetType('LilithBridge.LogicalDialogueSelection').GetMethod('FromRecords',$members).Invoke($null,@((Convert-Turns @($one[0],$one[1],$three)),$null,[string[]]@($three.EventId)))
        $result=New-Hit $two[0] $true
        $trace=New-BridgeObject SemanticRecallTrace
        $sb=[Text.StringBuilder]::new()
        $supplied=$request.GetType().GetProperty('B1HostFootprint',$members).GetValue($request)
        $empty=Convert-Turns @()
        $call=$assembly.GetType('LilithBridge.ContextBuilder').GetMethod('AppendExperienceAndReflectionMaterial',$members)
        $bind=$request.GetType().GetMethod('BindContextSourceBodies',$members).CreateDelegate($call.GetParameters()[15].ParameterType,$request)
        $null=Invoke-BridgeMethod ContextBuilder AppendExperienceAndReflectionMaterial @($sb,$memory,$state,$config,$supplied,$empty,$empty,$query,
            (Convert-Turns @($current)),$false,$null,$lex,$result,$trace,$true,$bind,$null,$true,$null,$true,$false,$null)
        $context=$sb.ToString()
        $scope.Dispose();$scope=$null
        Test-Originals
        Write-Output 'PASS joined order, roles, spark, B1 labels, outgoing archive handles and clipping'
    } finally { if ($null -ne $scope) { $scope.Dispose() };$request.Dispose() }
}
function Test-Originals {
    $expected=[ordered]@{'关联原话1'=$one[0];'关联原话2'=$one[1];'语义原话1'=$two[0];'语义原话2'=$two[1];'关联原话3'=$three}
    $bodies=@(Invoke-BridgeMethod $request ContextSourceBodiesFor @($context))
    Assert-Case ($bodies.Count -eq 5) 'Missing B1 source body'
    $labels=@([regex]::Matches($context,'\[((?:关联|语义)原话\d+) \|') | ForEach-Object { $_.Groups[1].Value })
    Assert-Case (($labels -join ',') -ceq ($expected.Keys -join ',')) 'Wrong cross-path order or numbering'
    Assert-Case ($context.Contains('[联想碎片][关联原话3') -and !$context.Contains('记录不连续')) 'Lost spark or spurious gap'
    $null=Invoke-BridgeMethod $request SelectNativeCarrier
    $dynamic=Invoke-BridgeMethod DeepSeekClient BuildDynamicContext @($context)
    $history=[array]::CreateInstance($assembly.GetType('LilithBridge.ProjectedHistoryTurn'),0)
    $material=Invoke-BridgeMethod DialogueMaterialEnvelope Build @($dynamic,$history,$query,$null,$false,$false,$false,'','')
    $carrier=[Collections.Generic.Dictionary[string,object]]::new()
    $carrier['role']='user'
    $carrier['content']=$material
    Set-BridgeProperty $request VisibleArchiveCarrier (New-BridgeObject VisibleArchiveCarrier @($carrier,$material,$null))
    $payload=[Collections.Generic.Dictionary[string,object]]::new()
    $payload['messages']=[object[]]@($carrier,@{role='user';content=$query})
    [object[]]$offerArgs=@($request.PSObject.BaseObject,$null)
    $payload['tools']=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('NativeToolDefinitions',$members).Invoke($null,$offerArgs)
    $json=Invoke-BridgeMethod DeepSeekClient SerializeVisibleArchivePayload @($config,$payload,$request,$offerArgs[1],$null)
    $out=($json | ConvertFrom-Json -Depth 40).messages[0].content
    Assert-Case ($out.StartsWith($material,[StringComparison]::Ordinal)) 'Envelope changed'
    $map=@{}
    foreach ($m in [regex]::Matches($out.Substring($material.Length),'((?:关联|语义)原话\d+)=(#v[a-f0-9]{8})')) {
        $map.Add($m.Groups[1].Value,$m.Groups[2].Value)
    }
    Assert-Case ($map.Count -eq 5) 'Lost archive handles'
    foreach ($key in $expected.Keys) {
        $turn=$expected[$key]
        $role=if ($turn.Role -eq 'user') {'玩家当时说  '} else {'你（莉莉丝）当时说  '}
        $body=@($bodies | Where-Object { $_.EventId -ceq $turn.EventId })
        Assert-Case ($body.Count -eq 1 -and (Get-BridgeProperty $body[0] ExperienceLabel) -ceq $key) "Wrong B1 label $key"
        $line=Get-BridgeProperty $body[0] ExperienceLine
        Assert-Case ($line.EndsWith($role+$turn.Text) -and $context.Contains($line)) "Wrong attribution $key"
        [object[]]$fields=@($map[$key],$null)
        Assert-Case ($request.GetType().GetMethod('TryGetVisibleArchiveUnit',$members).Invoke($request,$fields) -and
            $fields[1].AnchorEventId -ceq $turn.EventId -and $fields[1].Text -ceq $turn.Text) "Wrong archive pointer $key"
    }

    # Follow the actual outgoing alias to a displayed assistant reply.
    $alias=$map['语义原话2']
    $json=@{scope='archive_search';question=$query;ref=$alias} | ConvertTo-Json -Compress
    [object[]]$args4=@($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
        Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    Assert-Case ($parser.Invoke($null,$args4) -and $args4[2].Traversal.ShownOnly) 'Lost display-only restriction'
    $read=$args4[2]
    $page=Invoke-BridgeMethod $memory CaptureExperienceTraversal @($query,$read.Message.Reference,$config,$read.Traversal,[Threading.CancellationToken]::None,$null)
    $origin=$page.Graph.Nodes | Where-Object Reference -CEQ $page.Graph.Anchor
    Assert-Case ($origin.Unit.Role -ceq 'assistant' -and $origin.Unit.Text -ceq $two[1].Text -and
        $origin.Unit.SourceEventId -ceq $two[0].EventId) 'Read the wrong question or reply'
    $late=''
    Set-ReadingBoundary '限制提及：小心下雨'
    Assert-Case (!$parser.Invoke($null,$args4)) 'Restricted stale handle was accepted'
    Assert-Case (@(Invoke-BridgeMethod $request ContextSourceBodiesFor @($context+$context)).Count -eq 0) 'Ambiguous block accepted'
    Assert-Case (@(Invoke-BridgeMethod $request PrepareVisibleArchive @($context.Substring(0,$context.Length-8))).Count -eq 0) 'Clipped block received a pointer'
}

function Test-Previous([string]$name) {
    . New-Basis $name
    $late=''
    if ($name -eq 'private') { Set-ReadingBoundary '限制提及：桥头那排' }
    if ($name -eq 'removed') { Set-ReadingBoundary ('删除记忆：'+$one[0].Text) }
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    try {
        $result=New-Hit $two[0] ($name -ne 'partial')
        $trace=New-BridgeObject SemanticRecallTrace
        [string[]]$excluded=@($current.EventId)
        if ($name -eq 'supplied') { $excluded+=$one[1].EventId }
        $selection=$memory.GetType().GetMethod('SelectSemanticExperiences',$members).Invoke($memory,@($query,$result,$excluded,$false,$trace))
        $ids=@($selection | ForEach-Object EventId)
        Assert-Case ($ids -ccontains $two[0].EventId) "Missing hit in $name"
        if ($name -eq 'open') {
            Assert-Case ((Invoke-BridgeMethod $memory SemanticSupplyPermitted @($trace,$query))) 'Valid selection rejected'
            Assert-Case (($ids[0..2] -join ',') -ceq (@($one[0].EventId,$one[1].EventId,$two[0].EventId) -join ',')) 'Wrong exchange ordering'
            Assert-Case ($selection.DirectHitEventIds.Count -eq 1 -and $selection.DirectHitEventIds[0] -ceq $two[0].EventId) 'Promoted a neighbour'
        } else {
            Assert-Case ($ids -cnotcontains $one[0].EventId -and $ids -cnotcontains $one[1].EventId) "Leaked previous exchange in $name"
        }
    } finally { $scope.Dispose() }
}
function Test-Clock {
    . New-Basis 'clock'
    $t=[DateTimeOffset]::UtcNow
    $a=Invoke-BridgeMethod $one[1] Copy
    $b=Invoke-BridgeMethod $one[1] Copy
    $b.EventId=$a.EventId.Substring(0,$a.EventId.Length-1)+'1'
    $b.Text='边上那盏灯还亮着。'
    $b.Sequence=$a.Sequence+1
    $a.Timestamp=$b.Timestamp=$t
    $u=Invoke-BridgeMethod $two[0] Copy
    $u.Sequence=$b.Sequence+1
    $u.Timestamp=$t
    function Join-Source {
        Invoke-BridgeMethod RecallPassage TryJoin @((Convert-Turns @($u)),(Convert-Turns @($a,$b)))
    }
    $pass=Join-Source
    Assert-Case ($null -ne $pass) 'Same-clock exchange was refused'
    foreach ($kind in 'lexical','semantic') {
        $rows=if ($kind -eq 'lexical') { Convert-Turns @($u) } else { Convert-Turns @($a,$b) }
        $null=Invoke-BridgeMethod MemoryStore RenderDialogueExperienceView @($rows,$null,$kind,$null,$null,$null,$false,$null,$false,$pass)
    }
    $line=Invoke-BridgeMethod $pass Body
    Assert-Case ($line.StartsWith('- [语义原话1') -and $line.Contains($a.Text+$b.Text) -and
        $line.Contains('关联原话1') -and !$line.Contains('记录不连续')) 'Tie not resolved by source order'
    $u.SessionId='another'
    Assert-Case ($null -eq (Join-Source)) 'Tied sessions joined'
    $u.SessionId=$a.SessionId
    $u.Sequence=$b.Sequence
    Assert-Case ($null -eq (Join-Source)) 'Overlapping sequences joined'
    $u.Sequence=$b.Sequence+1
    $u.Timestamp=$t.AddSeconds(-1)
    Assert-Case ($null -eq (Join-Source)) 'Conflicting clock and sequence joined'
    $u.Timestamp=[DateTimeOffset]::MinValue
    Assert-Case ($null -eq (Join-Source)) 'Missing timestamp joined'
    Write-Output 'PASS sequence ties, split reply, ambiguous sessions and fallback'
    $u.Timestamp=$t.AddSeconds(45)
    $b.Timestamp=$t.AddMinutes(1)
    $overlap=$null -ne (Join-Source)
    $b.Timestamp=$t.AddSeconds(-15)
    $reverse=$null -ne (Join-Source)
    Assert-Case (!$overlap -and !$reverse) "Multi-bubble clock fallback failed (past next=$overlap, reversed=$reverse)"
    Write-Output 'PASS multi-bubble clock checks'
}

$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('seq-'+[guid]::NewGuid().ToString('N'))
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    if ($ReferenceRoot) {
        foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
            $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
        }
    }
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    Test-Join
    foreach ($case in 'open','partial','private','supplied','removed','separate') { Test-Previous $case }
    Write-Output 'PASS preceding exchange and 5 exclusions'
    Test-Clock
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^seq-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
