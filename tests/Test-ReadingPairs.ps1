#requires -Version 7.2
# Paired passages compete with exact echoes. Never use a player data root.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Get-ReadingPage([string]$search,[string]$cursor='') {
    $opt = New-BridgeObject ContextDiscoveryOptions @($cursor,8192,$null)
    Set-BridgeProperty $opt Reading $true
    Set-BridgeProperty $opt CurrentInputId $current.EventId
    Invoke-BridgeMethod $memory CaptureContextDiscovery @($query,$search,$config,$null,$opt,[Threading.CancellationToken]::None,$null)
}
function Get-ReadingAuto([string]$text,[string]$role='') {
    $call=$memory.GetType().GetMethod('GetExperienceCandidates',$members)
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($text,$true)
    try { $rows=$call.Invoke($memory,@($text,9,[string[]]@($current.EventId),$false,$role,$null,$null,$null,$null)) }
    finally { $scope.Dispose() }
    Assert-Case ($rows.Units.Count -le 9) 'Lexical capacity changed'
    return ,$rows
}
function Get-Direction([string]$ref,[bool]$expect=$true) {
    $json=@{scope='archive_search';question=$query;ref=$ref} | ConvertTo-Json -Compress
    [object[]]$arguments=@($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
        Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    Assert-Case ($parser.Invoke($null,$arguments) -eq $expect) 'Wrong short handle decision'
    if ($expect) { $arguments[2] }
}
function Test-ReadingDirection($target,[string]$direction,[string]$expected) {
    $handle=Invoke-BridgeMethod $request RegisterReviewHandle @('discover',$target.Reference,'',$target.Unit.VersionFingerprint)
    $read=Get-Direction ("$direction"+":"+$handle)
    Assert-Case ($read.Traversal.Scope -eq $direction -and $read.Message.Reference -ceq $target.Reference) 'Wrong direction'
    $page=Invoke-BridgeMethod $memory CaptureExperienceTraversal @($query,$read.Message.Reference,$config,$read.Traversal,[Threading.CancellationToken]::None,$null)
    Assert-Case ((Get-BridgeProperty $page Json).Contains($expected)) 'Neighbour missing from page'
    Set-BridgeProperty $read.Traversal AnchorVersion ('b'*64)
    $changed=Invoke-BridgeMethod $memory CaptureExperienceTraversal @($query,$read.Message.Reference,$config,$read.Traversal,[Threading.CancellationToken]::None,$null)
    Assert-Case ($null -eq $changed) 'Stale locator still resolved'
}
function Test-ReadingLayout($offer,$later) {
    # Same people, order, time, words and owner. Only the UI segmentation changes.
    $build=$assembly.GetType('LilithBridge.LogicalDialogueCatalog').GetMethods($members) |
        Where-Object { $_.Name -eq 'Build' -and $_.GetParameters().Count -eq 1 }
    $read=$assembly.GetType('LilithBridge.MemoryStore').GetMethod('ReadTogether',$members)
    $tokens=$assembly.GetType('LilithBridge.MemorySemantics').GetMethod('MatchingTokens',$members).Invoke($null,@('周日'))
    $text='岸边放盏灯。睡帽渡口夜里也会亮。'
    $reference=$null
    foreach ($pieces in 1,4,9) {
        $rows=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$pieces+2)
        $rows[0]=$offer[0].Copy()
        $rows[0].Sequence=1
        for ($i=0;$i -lt $pieces;$i++){
            $row=$offer[1].Copy()
            $row.EventId=$row.EventId.Split(':')[0]+':'+$i
            $row.Sequence=$i+2
            $start=[int][math]::Floor($i*$text.Length/$pieces)
            $end=[int][math]::Floor(($i+1)*$text.Length/$pieces)
            $row.Text=$text.Substring($start,$end-$start)
            $rows[1+$i]=$row
        }
        $rows[-1]=$later[0].Copy()
        $rows[-1].Sequence=$pieces+2
        $catalog=$build.Invoke($null,(,$rows))
        Assert-Case ($catalog.Units.Count -eq 3 -and $catalog.Units[1].Text -ceq $text) 'Changed speech after segmentation'
        $pair=$read.Invoke($null,@($catalog,$tokens,$catalog.Units,$null,$null))
        Assert-Case ($null -ne $pair) 'No paired speech to compare'
        $observed=@($pair.First.Key,$pair.Second.Key,$catalog.Units[1].Key,$pair.Fit) -join '|'
        if ($pieces -eq 1) { $reference=$observed }
        Assert-Case ($reference -ceq $observed) 'Display segmentation changed recall identity or weight'
    }
    # A missing middle part leaves one owner with a gap. Conflicting
    # evidence cannot create multiple independent candidate answers.
    $rows[3]=$null
    $gap=$build.Invoke($null,(,$rows))
    Assert-Case ($gap.Units.Count -eq 3 -and $gap.Units[1].HasGaps) 'Gap became separate memories'
    $rows[4].Sequence=$rows[2].Sequence
    $conflict=$build.Invoke($null,(,$rows))
    Assert-Case ($conflict.Units.Count -eq 2 -and $conflict.Omissions.Count -ge 1) 'Ambiguous owner voted independently'
    Write-Output 'PASS same rank and logical identity for 1/4/9 parts, gap and collision'
}
function Test-Pair([string]$case) {
    $root=Join-Path $run $case
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Unexpected archive'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.PreviousSessionOnDemandEnabled=$true
    $config.SemanticRecallEnabled=$false
    $config.ReviewContextMode='on_demand'
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $query='刚打开日历。上次说周日一起做什么来着？'
    $prior=New-ReadingInput $query None
    foreach ($noun in @('小卖部','风车','景区','海边','公园','书摊','邮局','集市','镇上','车站','药房','茶室','咖啡馆','教室')) {
        $null=New-ReadingInput "上次说周日一起去$($noun)，后来去了吗？" None
    }
    $null=New-ReadingInput '上次说好一起读书的两个人已经吵散啦。' None
    $null=New-ReadingInput '上次说周日要一起排练的那几个人已经演完啦。' None
    $null=New-ReadingInput '周日一起去看露天电影吧。' None
    $memory=New-ReadingStore
    $null=New-ReadingExchange '杯子里插了两朵小雏菊。' None '有一朵还没开。'
    $offer=New-ReadingExchange '刚在车票背面画了个很丑的码头，叫睡帽渡口。周日咱俩接着画吧。你想在岸边放点什么？' None '岸边放盏灯。'
    if ($case -eq 'split') { $memory=New-ReadingStore }
    $change=if($case -eq 'keep') {'咱俩周日还是照旧接着画吧。'} else {'咱俩周日先不接着画了。'}
    $later=New-ReadingExchange "我想了想，$($change)你要是想自己另写个小故事就随你，别再提醒我来看这幅画。" None '我去翻翻以前的小故事。'
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $auto=Get-ReadingAuto $query
    $body=@($auto | ForEach-Object { $_.Text })
    Assert-Case ($body -ccontains $offer[0].Text -and $body -ccontains $later[0].Text) "Automatic pair lost in $case"
    Assert-Case (@($auto | Where-Object EventId -eq $current.EventId).Count -eq 0) 'Current input added'
    $only=Get-ReadingAuto $query assistant
    Assert-Case (@($only | Where-Object Role -ne assistant).Count -eq 0) 'Speaker filter widened'
    $page=Get-ReadingPage $query
    $one=@($page.Items | Where-Object Text -ceq $offer[0].Text)
    $two=@($page.Items | Where-Object Text -ceq $later[0].Text)
    Assert-Case ($one.Count -eq 1 -and $two.Count -eq 1) "Pair missed first page in $case"
    $call=[Func[bool]] { $true }
    Assert-Case (Invoke-BridgeMethod $memory TryUseContextDiscovery @($page,$query,$config,$call)) 'Dispatch rejected'
    $seen=[Collections.Generic.HashSet[string]]::new()
    $p=$page
    while ($true) {
        Assert-Case ([Text.Encoding]::UTF8.GetByteCount((Get-BridgeProperty $p Json)) -le 8192) 'Over byte limit'
        foreach ($row in $p.Items) { Assert-Case ($seen.Add($row.Reference)) 'Duplicate on next page' }
        if (!$p.NextCursor) { break }
        $p=Get-ReadingPage $query $p.NextCursor
    }
    Assert-Case ($seen.Count -eq $page.CandidateCount -and $seen.Contains('utterance/'+$prior.EventId) -and
        !$seen.Contains('utterance/'+$current.EventId)) 'Candidate lost or ownership wrong'
    if ($case -eq 'pause') {
        Test-ReadingLayout $offer $later
        $request=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
        try {
            Test-ReadingDirection $one[0] after $later[0].Text
            Test-ReadingDirection $two[0] before $offer[0].Text
            Get-Direction 'after:#999999' $false
        } finally { $request.Dispose() }
    }
    # A name in the last displayed answer may help locate an original.
    # An unsupplied or text-altered answer must not sponsor the same lookup.
    $memory=New-ReadingStore
    $priorAnswer=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),5)
    $priorAnswer[0]=New-ReadingInput $query None
    $rid=[guid]::NewGuid().ToString('N')
    $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($priorAnswer[0].EventId,$rid)
    $parts='车票背面的睡帽渡','口。那时天还亮着。','我还想着，','岸边的灯亮了么？'
    for($i=0; $i -lt 4; $i++){
        $priorAnswer[$i+1]=Invoke-BridgeMethod $memory AddHistory @('assistant',$parts[$i],($rid+':'+$i),
            'chat',$priorAnswer[0].EventId,$false,[DateTimeOffset]::UtcNow,$true)
    }
    $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($priorAnswer[0].EventId,$rid,'completed',
        $true,$priorAnswer[4].EventId,4,[DateTimeOffset]::UtcNow)
    $question='我当时具体是怎么说的？还有那个渡口的名字是谁想的？'
    $next=New-ReadingInput $question None
    $excluded=[string[]]@($priorAnswer.EventId + $next.EventId)
    $method=$memory.GetType().GetMethod('GetContextExperiences',$members)
    $both=$method.Invoke($memory,@($priorAnswer.PSObject.BaseObject,$question,9,$excluded,$false,'',$null,$null,$null,$null))
    $ids=@($both | ForEach-Object { $_.EventId })
    Assert-Case ($ids -contains $offer[0].EventId -and $ids -contains $later[0].EventId) 'Missing original in follow-up'
    $partial=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),2)
    $partial[0]=$priorAnswer[0]
    $partial[1]=$priorAnswer[4]
    $incomplete=$method.Invoke($memory,@($partial.PSObject.BaseObject,$question,9,$excluded,$false,'',$null,$null,$null,$null))
    $priorAnswer[1]=$priorAnswer[1].Copy()
    $priorAnswer[1].Text+='这句是后来添的。'
    $altered=$method.Invoke($memory,@($priorAnswer.PSObject.BaseObject,$question,9,$excluded,$false,'',$null,$null,$null,$null))
    $without=$method.Invoke($memory,@($null,$question,9,$excluded,$false,'',$null,$null,$null,$null))
    Assert-Case ((@($incomplete | ForEach-Object { $_.EventId }) -join ',') -ceq
        (@($without | ForEach-Object { $_.EventId }) -join ',')) 'Missing bubble reinserted'
    Assert-Case ((@($altered | ForEach-Object { $_.EventId }) -join ',') -ceq
        (@($without | ForEach-Object { $_.EventId }) -join ',')) 'Unverified text affected lookup'
    $late=''
    Set-ReadingBoundary '限制提及：睡帽渡口'
    Assert-Case (!(Invoke-BridgeMethod $memory TryUseContextDiscovery @($page,$query,$config,$call))) 'Old page survived restriction'
    $fresh=Get-ReadingPage '周日'
    Assert-Case (!(Get-BridgeProperty $fresh Json).Contains('睡帽渡口')) 'Restricted partner resurfaced'
    Assert-Case (@((Get-ReadingAuto $query) | Where-Object Text -ceq $offer[0].Text).Count -eq 0) 'Auto supplied restricted source'
    Write-Output "PASS $case, lexical pair, first page, full pagination, speaker, source permission"
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=(Resolve-Path -LiteralPath $ScratchRoot).Path
$run=Join-Path $base ('read-pairs-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
try {
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach($case in 'pause','keep','split') { Test-Pair $case }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($full) -cmatch '^read-pairs-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $full -Force -Recurse
    }
}
