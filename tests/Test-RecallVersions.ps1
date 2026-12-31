#requires -Version 7.2
# Production selection, rendering and source checks against fresh synthetic stores.
# No game, semantic worker, model or user data. Run from a fresh pwsh process.
param(
    [Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [string]$ReportPath
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Get-RecallLexical([int]$limit,[string[]]$excluded=@(),[string]$role='') {
    $call=$memory.GetType().GetMethod('GetExperienceCandidates',$members)
    $rows=$call.Invoke($memory,@($query,$limit,$excluded,$false,$role,$null,$null,$null,$null))
    Assert-Case ($rows.Units.Count -le $limit) "Over lexical budget in $name"
    return ,$rows
}

function Get-RecallVector([object[]]$lines,[string[]]$excluded=@(),[double]$second=0.85,[switch]$stale) {
    # Inject search results only. Resolve eligibility, ordering and contents in the plugin.
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $hits=[Array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),$lines.Count)
    for ($i=0;$i -lt $lines.Count;$i++) {
        $item=$lines[$i]
        $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($item.Text)
        if ($stale -and $i -eq 1) { $digest='0'*64 }
        $score=if ($i -eq 0) {0.91} else {$second}
        $hit=New-BridgeObject SemanticRecallCandidate @($item.EventId,$digest,$score,0,0,'utterance','',($i+1))
        $hits.SetValue($hit,$i)
    }
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $result=New-BridgeObject SemanticRecallResult @('mock',$hash,$revision,'test',$hits,'',$true,$root,'',$domain,1L,1L,1L)
    $trace=New-BridgeObject SemanticRecallTrace
    $call=$memory.GetType().GetMethod('SelectSemanticExperiences',$members)
    $rows=$call.Invoke($memory,@($query,$result,$excluded,$false,$trace))
    Assert-Case ($trace.Status -ceq 'available' -and $rows.Units.Count -le 24) "Vector request failed in $name"
    foreach ($eventId in $rows.DirectHitEventIds) {
        Assert-Case ($trace.Anchors.Contains($eventId) -and !$trace.Rejections.Contains($eventId+':near_duplicate')) 'Inconsistent semantic trace'
    }
    return ,$rows
}

function Confirm-RecallOrder($rows,[object[]]$expected) {
    $actual=@(foreach ($row in $rows) {$row.EventId})
    $wanted=@(foreach ($row in $expected) {$row.EventId})
    Assert-Case (($actual -join ',') -ceq ($wanted -join ',')) "Wrong source order or count in $name ($($actual.Count) instead of $($wanted.Count))"
    foreach ($entry in $expected) {
        Assert-Case ($rows.DirectHitEventIds.Contains($entry.EventId)) "Missing direct evidence in $name"
        Assert-Case (!$rows.SparkEventIds.Contains($entry.EventId)) "Marked as associative in $name"
    }
}

function Invoke-RecallVersionCase([string]$name,[string]$first,[string]$later) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.EmbodiedRoomEnabled=$false
    $config.EmbodiedCodeEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    if ($name -eq 'crowded') {$null=New-ReadingInput '石桥边有两排桃花。' None}
    if ($name -eq 'assistant') {
        $a=(New-ReadingExchange '今天要画什么？' None $first)[1]
    } else {$a=New-ReadingInput $first None}
    if ($name -eq 'crowded') {$null=New-ReadingInput '我在楼下等你。' None}
    Start-Sleep -Milliseconds 20
    $memory=New-ReadingStore
    $kind=if ($name -eq 'click') {'Clicked'} else {'None'}
    if ($name -eq 'assistant') {
        $b=(New-ReadingExchange '明天打算做什么？' None $later)[1]
    } else {$b=New-ReadingInput $later $kind}
    Assert-Case ($a.SessionId -cne $b.SessionId -and $a.Timestamp -lt $b.Timestamp) 'Fixture chronology failure'
    if ($name -in 'many','fragment') {Start-Sleep -Milliseconds 20}
    if ($name -eq 'many') {
        $memory=New-ReadingStore
        $last=New-ReadingInput '蓝色回形针放在抽屉第四格。' None
    }
    if ($name -eq 'fragment') {
        $memory=New-ReadingStore
        $last=New-ReadingInput '蓝色回形针' None
    }
    $query=$first.TrimEnd('。')+'吗？'
    $memory=New-ReadingStore
    if ($name -eq 'crowded') {
        $pair=Get-RecallLexical 2
        Confirm-RecallOrder $pair @($a,$b)
        $full=Get-RecallLexical 9
        Assert-Case ($full.Count -eq 4 -and $full.DirectHitEventIds.Count -eq 2) 'Ordinary adjacency lost or promoted'
        return [ordered]@{name=$name;lexical=@($pair | ForEach-Object Text);passed=$true}
    }
    if ($name -eq 'assistant') {
        $answers=Get-RecallLexical 2 @() 'assistant'
        Confirm-RecallOrder $answers @($a,$b)
        return [ordered]@{name=$name;lexical=@($answers | ForEach-Object Text);passed=$true}
    }
    $expected=switch ($name) {
        repeat {$b}
        different {$a}
        long {$a}
        many {$a;$last}
        default {$a;$b}
    }
    $rows=Get-RecallLexical 9
    Confirm-RecallOrder $rows @($expected)
    $one=if ($name -eq 'click') {$b} else {@($expected)[0]}
    Confirm-RecallOrder (Get-RecallLexical 1) @($one)
    Confirm-RecallOrder (Get-RecallLexical 2) @($expected)
    Confirm-RecallOrder (Get-RecallLexical 9 @() 'assistant') @()
    $block=Invoke-BridgeMethod MemoryStore BuildExperienceContext @(,$rows)
    foreach ($entry in $expected) {Assert-Case ($block.Contains($entry.Text)) "Incomplete source in $name"}
    if ($name -in 'negative','positive','drawer') {
        $discovery=@(Invoke-BridgeMethod $memory GetB1ExperienceDiscovery @($query,'test',3,$null))
        Assert-Case (($discovery.EventId -join ',') -ceq (@($a.EventId,$b.EventId) -join ',')) 'B1 discovery lost a source'
        Confirm-RecallOrder (Get-RecallLexical 9 @($a.EventId)) @($b)
        Confirm-RecallOrder (Get-RecallLexical 9 @($b.EventId)) @($a)
        Confirm-RecallOrder (Get-RecallVector @($a,$b)) @($a,$b)
        Confirm-RecallOrder (Get-RecallVector @($b,$a)) @($a,$b)
        Confirm-RecallOrder (Get-RecallVector @($a,$b) @($a.EventId)) @($b)
        Confirm-RecallOrder (Get-RecallVector @($a,$b) -stale) @($a)
        Confirm-RecallOrder (Get-RecallVector @($a,$b) -second 0.38) @($a)
    }
    if ($name -eq 'repeat') {Confirm-RecallOrder (Get-RecallVector @($a,$b)) @($a)}
    if ($name -eq 'many') {Confirm-RecallOrder (Get-RecallVector @($a,$b,$last)) @($a,$last)}
    if ($name -eq 'fragment') {Confirm-RecallOrder (Get-RecallVector @($a,$b,$last)) @($a,$b)}
    if ($name -eq 'click') {Assert-Case ($block.Contains('玩家点选')) 'Missing click attribution'}
    if ($name -in 'suppress','restrict') {
        $directive=if ($name -eq 'suppress') {'收起记忆：'+$later} else {'限制提及：第三格'}
        $command=New-ReadingInput $directive None
        $receipt=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($command)
        Assert-Case ($receipt -and $receipt.Succeeded) 'Restriction failed'
        $memory=New-ReadingStore
        $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$false)
        try {
            Confirm-RecallOrder (Get-RecallLexical 9) @($a)
            Confirm-RecallOrder (Get-RecallVector @($a,$b)) @($a)
        } finally { $scope.Dispose() }
    }
    [ordered]@{name=$name; lexicalBeforeRestriction=@($rows | ForEach-Object Text); passed=$true}
}

$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('recall-'+[guid]::NewGuid().ToString('N'))
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $yes='我愿意周六和你一起把八音盒的最后一小节写完。'
    $no='我不愿意周六和你一起把八音盒的最后一小节写完。'
    $two='蓝色回形针放在抽屉第二格。'
    $three='蓝色回形针放在抽屉第三格。'
    $cases=@(
        Invoke-RecallVersionCase negative $yes $no
        Invoke-RecallVersionCase positive $no $yes
        Invoke-RecallVersionCase repeat $yes $yes
        Invoke-RecallVersionCase click $yes $yes
        Invoke-RecallVersionCase different $yes '修好八音盒之前，得先给那张琴谱找个文件夹。'
        Invoke-RecallVersionCase drawer $two $three
        Invoke-RecallVersionCase crowded $two $three
        Invoke-RecallVersionCase many $two $three
        Invoke-RecallVersionCase fragment $two $three
        Invoke-RecallVersionCase assistant $yes $no
        Invoke-RecallVersionCase long $two ($two+('云'*513))
        Invoke-RecallVersionCase suppress $two $three
        Invoke-RecallVersionCase restrict $two $three
    )
    if ($ReportPath) {
        [ordered]@{sha256=(Get-FileHash -LiteralPath $AssemblyPath).Hash;cases=$cases} |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output "PASS $($cases.Count) recall cases including synthetic semantic hits"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    if ([IO.Path]::GetDirectoryName($run) -eq $base -and [IO.Path]::GetFileName($run) -match '^recall-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
