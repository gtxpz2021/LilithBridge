#requires -Version 7.2
# Continuations and missing dialogue against fresh synthetic stores.
# No game, semantic worker, model or user data. Run from a fresh pwsh process.
param(
    [Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot = [IO.Path]::GetTempPath()
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Get-RecallVector([object[]]$lines,[string[]]$excluded=@(),[double]$second=0.85) {
    # Inject search results only. Resolve eligibility, ordering and contents in the plugin.
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $hits=[Array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),$lines.Count)
    for ($i=0;$i -lt $lines.Count;$i++) {
        $item=$lines[$i]
        $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($item.Text)
        $score=if ($i -eq 0) {0.91} else {$second}
        $hit=New-BridgeObject SemanticRecallCandidate @($item.EventId,$digest,$score,0,0,'utterance','',($i+1))
        $hits.SetValue($hit,$i)
    }
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $result=New-BridgeObject SemanticRecallResult @('mock',$hash,$revision,'test',$hits,'',($name -ne "lost_index"),$root,'',$domain,1L,1L,1L)
    $trace=New-BridgeObject SemanticRecallTrace
    $call=$memory.GetType().GetMethod('SelectSemanticExperiences',$members)
    $rows=$call.Invoke($memory,@($query,$result,$excluded,$false,$trace))
    Assert-Case ($trace.Status -ceq $(if ($name -eq 'lost_index') {'available_partial_index'} else {'available'}) -and $rows.Units.Count -le 24) "Vector request failed in $name"
    foreach ($eventId in $rows.DirectHitEventIds) {
        Assert-Case ($trace.Anchors.Contains($eventId) -and !$trace.Rejections.Contains($eventId+':near_duplicate')) 'Inconsistent semantic trace'
    }
    return ,$rows
}

function Test-ReadingPassage([string]$name) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    if ($name -like 'run_*') {
        $query='我在画室摆摊用的那点家当，一趟拿得走吗？'
        $one=New-ReadingExchange '街口有个旧物集市，我选了门边的摊位。' None '那儿能听见风铃。'
        $two=New-ReadingExchange '准备带几本漫画和姐姐淘汰的画架。' None '书底下垫一张报纸吧。'
        if ($name -eq 'run_skip') {
            $null=New-ReadingExchange '我看见楼下那棵树开花了。' None '那边的花是粉色的吗？'
        }
        $three=New-ReadingExchange '还有一箱旧积木托我送给阿姨。' None '记得把盒子系好。'
        $four=New-ReadingExchange '三轮车车胎没气了，暂时得自己背过去。' None '东西多的话分两趟吧。'
        $lines=@($one[0],$four[0],$two[0],$three[0])
        if ($name -eq 'run_late') { $lines=@($one[0],$two[0],$three[0],$four[0]) }
        if ($name -eq 'run_large') {
            $lines+=(New-ReadingExchange '隔壁摊位还想借我家的大太阳伞。' None '外面确实很晒。')[0]
        }
        $late=''
        if ($name -eq 'run_private') { Set-ReadingBoundary '限制提及：书底下垫一张报纸' }
        $memory=New-ReadingStore
        $current=New-ReadingInput $query None
        $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
        try {
            $selection=Get-RecallVector $lines @($current.EventId)
            $ids=@($selection | ForEach-Object EventId)
            Assert-Case ($selection.DirectHitEventIds.Count -eq 2) "Direct quota changed in $name"
            Assert-Case ($selection.DirectHitEventIds.Contains($lines[0].EventId) -and
                $selection.DirectHitEventIds.Contains($lines[1].EventId)) "Wrong anchors in $name"
            if ($name -in 'run_gap','run_late') {
                $actual=@($selection | Where-Object Role -eq 'user' | ForEach-Object Text)
                $expected=@($one[0].Text,$two[0].Text,$three[0].Text,$four[0].Text)
                Assert-Case (($actual -join '|') -ceq ($expected -join '|')) "Incomplete chronological run in $name"
            } else {
                Assert-Case ($ids -notcontains $three[0].EventId -and $ids -notcontains $two[0].EventId) "Unexpected extension in $name"
            }
        } finally { $scope.Dispose() }
        return
    }
    $query='周三我和姑姑排练的时候，桌上要留点什么？'
    $first='姑姑说周三先在小剧场试一段，我把灯搬到侧门。'
    $last='周三好像停电，姑姑约我到花园唱一遍。'
    $reply='最好再找一张曲谱。'
    if ($name -in 'gap','supplied','closed','lost_index') {
        $query='我们俩给小布偶商量的造型，我该怎么缝呢？'
        $first='小布偶能试试戴一顶小帽子吗？'
        $reply='用那块格子布，帽檐加一枚木扣如何？'
        $last='就按你刚说的造型缝，我去找布。'
    }
    if ($name -eq 'unrelated') { $last='我顺路去车行给自行车打了点气。' }
    if ($name -eq 'one_word') {
        $query='合唱团排练得带些什么？'
        $first='合唱团说先在小剧场试一段，我把灯搬到侧门。'
        $last='合唱团的人都喜欢收集博物馆印章。'
    }
    if ($name -in 'both_lead','weak_second') {
        $query='明天我去和姑姑排练，桌上要留点什么？'
    }
    $one=New-ReadingExchange $first None $reply
    $two=New-ReadingExchange $last None '我先去洗个杯子。'
    if ($name -eq 'ambiguous') {
        $memory=New-ReadingStore
        $null=New-ReadingExchange '周三姑姑说要去附近的旧书店收一箱散文。' None '旁边还有卖旧画册的店。'
        $null=New-ReadingExchange '姑姑现在改到周三去另一家找诗集了。' None '希望能找到。'
    }
    $late=''
    if ($name -eq 'closed') { Set-ReadingBoundary '限制提及：格子布' }
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    [string[]]$excluded=@($current.EventId)
    if ($name -eq 'supplied') { $excluded+=$one[1].EventId }
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    try {
        if ($name -in 'gap','closed','supplied','lost_index') {
            $selection=Get-RecallVector @($two[0],$one[0]) $excluded
            $ids=@($selection | ForEach-Object EventId)
            Assert-Case ($ids -contains $one[0].EventId -and $ids -contains $two[0].EventId) "Endpoints missing in $name"
            if ($name -eq 'gap') {
                $i=$ids.IndexOf($one[1].EventId)
                Assert-Case ($i -gt 0 -and $ids[$i-1] -eq $one[0].EventId -and $ids[$i+1] -eq $two[0].EventId) 'Dialogue gap not filled in order'
                Assert-Case (!$selection.DirectHitEventIds.Contains($one[1].EventId)) 'Inserted answer became a direct hit'
            } else {
                Assert-Case ($ids -notcontains $one[1].EventId) "Unexpected answer in $name"
            }
        } elseif ($name -in 'ambiguous','room','discover') {
            $history=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
            $history[0]=$current
            $limit=if($name -eq 'room'){2}else{9}
            $call=$memory.GetType().GetMethod('GetContextExperiences',$members)
            $selection=$call.Invoke($memory,@($history,$query,$limit,$excluded,$false,'',$null,$null,$null,$null))
            Assert-Case ($selection.Count -le $limit) 'Lexical budget exceeded'
            if ($name -eq 'discover') {
                Assert-Case ($selection.Count -eq 3 -and $selection[2].EventId -ceq $two[0].EventId) 'Joint support missing'
                Assert-Case ($selection.DirectHitEventIds.Count -eq 0) 'Joint discovery promoted to direct'
            } else {
                Assert-Case ($selection.Count -eq 0) "Ambiguous or partial reading in $name"
            }
        } else {
            $selection=switch ($name) {
                both_lead {Get-RecallVector @($one[0],$two[0]) $excluded 0.38}
                weak_second {Get-RecallVector @($one[0],$two[0]) $excluded 0.21}
                default {Get-RecallVector @($one[0]) $excluded}
            }
            $ids=@($selection | ForEach-Object EventId)
            Assert-Case ($ids -contains $one[0].EventId) "Anchor missing in $name"
            Assert-Case (($ids -contains $two[0].EventId) -eq ($name -eq 'both_lead')) "Wrong evidence for $name"
        }
    } finally { $scope.Dispose() }
}

$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('passage-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $cases='run_gap','run_late','run_skip','run_large','run_private','gap','closed','supplied','lost_index','both_lead','weak_second','unrelated','one_word','discover','room','ambiguous'
    foreach ($name in $cases) { Test-ReadingPassage $name }
    Write-Output "PASS $($cases.Count) passage selection cases"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^passage-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
