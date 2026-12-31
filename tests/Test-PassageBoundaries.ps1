#requires -Version 7.2
# Synthetic conversations only. The semantic candidate is injected locally.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Get-PassageVector {
    $hits=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),1)
    $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($first.Text)
    $hits[0]=New-BridgeObject SemanticRecallCandidate @($first.EventId,$digest,0.91,0,0,'utterance','',1)
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $result=New-BridgeObject SemanticRecallResult @('fixture',$hash,$revision,'test',$hits,'',$true,$root,'',$domain,1L,1L,1L)
    $call=$memory.GetType().GetMethod('SelectSemanticExperiences',$members)
    return ,$call.Invoke($memory,@($query,$result,$excluded,$false,$trace))
}

function Test-Passage([string]$name) {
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
    $first=New-ReadingInput '周六我和姐姐打算去老码头画船，她已经把折叠凳都翻出来了。' None
    $query='我正收拾周六跟姐姐写生用的包，带点什么好？'
    $parts=@('可以找个看','得见船','头的地方坐。')
    if ($name -eq 'single') { $parts=@($parts -join '') }
    $id=[guid]::NewGuid().ToString('N')
    $source=if ($name -eq 'wrong_source') {[guid]::NewGuid().ToString('N')} else {$first.EventId}
    $shown=@(for ($i=0; $i -lt $parts.Count; $i++) {
        $index=switch($name) {
            headless { $i+1 }
            gap { @(0,2,3)[$i] }
            reversed { @(0,2,1)[$i] }
            default { $i }
        }
        $at=[DateTimeOffset]::UtcNow
        if ($name -eq 'clock' -and $i -eq 1) { $at=$first.Timestamp.AddHours(1) }
        Invoke-BridgeMethod $memory AddHistory @('assistant',$parts[$i],($id+':'+$index),'chat',$source,$false,$at,$true)
    })
    if ($name -eq 'split_session') { $memory=New-ReadingStore }
    $after='姐姐刚来电话，说周六要下雨。我们改成在她家画窗台上的水仙了。'
    # The ordinary adjacent answer must respect a restriction even when
    # there is no relevant continuation to complete.
    if ($name -in 'closed_reply','late_reply') {
        $query='周六我和姐姐打算去老码头画船，要带什么？'
        $after='我去接杯水。'
    }
    $last=if ($name -eq 'long_pause') {
        Invoke-BridgeMethod $memory AddHistory @('user',$after,'','chat','',$false,$first.Timestamp.AddHours(2),$false)
    } else { New-ReadingInput $after None }
    $late=''
    switch ($name) {
        tail {
            $null=Invoke-BridgeMethod $memory AddHistory @('assistant','另有一句。',($id+':3'),'chat',$source,$false,[DateTimeOffset]::UtcNow,$true)
            Set-ReadingBoundary '限制提及：另有一句'
        }
        removed { Set-ReadingBoundary ('删除记忆：'+$last.Text) }
        {$_ -in 'restricted','closed_reply'} { Set-ReadingBoundary '限制提及：看得见船头' }
        scope { $query+=' 只查编号 AB429。' }
        decline { $query='不要翻历史记录。'+$query }
    }
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $history=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $history[0]=$current
    [string[]]$excluded=@($current.EventId)
    if ($name -eq 'supplied') { $excluded+=$shown[1].EventId }
    if ($name -eq 'seen_last') { $excluded+=$last.EventId }
    $trace=New-BridgeObject SemanticRecallTrace
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
    try {
        $call=$memory.GetType().GetMethod('GetContextExperiences',$members)
        $lex=$call.Invoke($memory,@($history,$query,9,$excluded,$false,'',$null,$null,$null,$null))
        $vector=Get-PassageVector
    } finally { $scope.Dispose() }
    foreach ($path in 'lexical','semantic') {
        $rows=$lex
        if ($path -eq 'semantic') { $rows=$vector }
        $ids=@($rows | ForEach-Object EventId)
        Assert-Case (!@($ids | Where-Object {$_ -in $excluded}).Count) "Repeated supplied event in $path/$name"
        if ($name -in 'single','multiple') {
            $expected=@($first.EventId)+@($shown.EventId)+@($last.EventId)
            Assert-Case (($ids -join ',') -ceq ($expected -join ',')) "Wrong order or source set in $path/$name"
            Assert-Case ($rows.Units.Count -eq 3 -and $rows.Units[1].Text -ceq ($parts -join '')) "Display layout changed memory in $path/$name"
            Assert-Case (!$rows.DirectHitEventIds.Contains($last.EventId)) 'Continuation was promoted to direct evidence'
        } elseif ($name -in 'closed_reply','late_reply') {
            Assert-Case ($ids -ccontains $first.EventId) "Missing permitted anchor in $path/$name"
            $count=@($ids | Where-Object {$_ -cin $shown.EventId}).Count
            $want=if ($name -eq 'closed_reply') {0} else {$parts.Count}
            Assert-Case ($count -eq $want) "Wrong display coverage in $path/$name"
        } elseif ($name -in 'scope','decline') {
            Assert-Case ($ids.Count -eq 0) "Unexpected recall in $path/$name"
        } else {
            Assert-Case ($ids -cnotcontains $last.EventId) "Unqualified continuation in $path/$name"
        }
    }
    if ($name -in 'multiple','late_reply') {
        Assert-Case (Invoke-BridgeMethod $memory SemanticSupplyPermitted @($trace,$query)) 'Fresh selection refused'
        $topic=if ($name -eq 'late_reply') {'看得见船头'} else {'水仙'}
        Set-ReadingBoundary ('限制提及：'+$topic)
        $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
        try {
            Assert-Case (!(Invoke-BridgeMethod $memory SemanticSupplyPermitted @($trace,$query))) "Old selection survived withdrawal in $name"
        } finally { $scope.Dispose() }
    }
}

$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('passage-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $cases='single','multiple','wrong_source','headless','gap','reversed','tail','split_session',
        'removed','restricted','supplied','seen_last','scope','decline','long_pause','closed_reply','late_reply','clock'
    foreach ($name in $cases) { Test-Passage $name }
    Write-Output "PASS $($cases.Count) lexical and semantic passage boundary cases"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^passage-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
