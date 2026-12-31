#requires -Version 7.2
# No provider, semantic worker or daily archive. Use -Baseline for visit.
param([Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot=[IO.Path]::GetTempPath(),[switch]$Baseline)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Test-SparkOwner([string]$name){
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $late=''
    $memory=New-ReadingStore
    $first='上次在河西渡口，按了三下车铃，老许才把船划过来。'
    $question='河西渡口的老许又在对岸。风比上次还大。我把车停在岸边了。铃怎么按，你来指挥。'
    $second='没约。头两下隔着风他听不见。后来才定了，两声接我，三声别动。'
    $words=@('原来是风没把前两下送过去，','白给第三下派了个重要活儿。')
    if($name -in 'music','unrelated'){
        $first='我在南站候车室听到有人用口琴吹小夜曲。'
        $question='又到南站候车室了，还是那把口琴。'
        $second='是小提琴手先起的头。'
        $words=@('难怪小夜曲中间突然有一段拨弦。')
        if($name -eq 'unrelated'){$words=@('窗外那场雨还没停啊。')}
    }
    $original=New-ReadingExchange $first None '那阵仗我也想看看。'
    $memory=New-ReadingStore
    $before=New-ReadingExchange '中午想吃煎饺。' None '要拿醋吗？'
    $kind=switch($name){click {'Clicked'};unknown {'Unknown'};own {'TableFlipped'};file {'File'};page {'Page'};default{'None'}}
    $target=New-ReadingInput $second $kind
    $owner=if($name -eq 'wrong'){$before[0].EventId}else{$target.EventId}
    $id=[guid]::NewGuid().ToString('N')
    $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($target.EventId,$id)
    $shown=@(for($i=0;$i -lt $words.Count;$i++){
        $k=if($name -eq 'gap' -and $i -gt 0){$i+1}else{$i}
        Invoke-BridgeMethod $memory AddHistory @('assistant',$words[$i],($id+':'+$k),'chat',$owner,$false,[DateTimeOffset]::UtcNow,$true)
    })
    $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($target.EventId,$id,'completed',$true,$shown[-1].EventId,$words.Count,[DateTimeOffset]::UtcNow)
    $after=New-ReadingExchange '我的手机只剩百分之十八的电。' None '调低亮度吧。'
    switch($name){
        hidden {Set-ReadingBoundary '限制提及：两声接我'}
        removed {Set-ReadingBoundary ('删除记忆：'+$second)}
        decline {$question='别翻历史记录。'+$question}
        speaker {
            $question='你上次说过什么关于河西渡口的老许的事？'
            Assert-Case ((Invoke-BridgeMethod MemorySemantics RequestedHistorySpeaker @($question)) -ceq 'assistant') 'Invalid speaker fixture'
        }
    }
    $memory=New-ReadingStore
    $current=New-ReadingInput $question None
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($question,$true)
    try{
        $window=$memory.GetType().GetMethod('GetRequestHistorySelection',$members).Invoke($memory,@($config,$null))
        [string[]]$ids=@($window|ForEach-Object EventId)
        if($name -eq 'covered'){$ids+=$target.EventId}
        if($name -eq 'fragment'){$ids+=$shown[0].EventId}
        $prev=$name -eq 'previous'
        if($name -eq 'strict'){
            $sel=$memory.GetType().GetMethod('GetContextExperiences',$members).Invoke($memory,@($window,$question,9,$ids,$prev,'',$null,$null,$null,$null))
        }else{
            $sel=$memory.GetType().GetMethod('GetDialogueExperiences',$members).Invoke($memory,@($window,$question,$ids,$prev,$null,$null))
        }
        $picked=@($sel|ForEach-Object EventId)
        $spark=@(if($sel.Count){$sel.SparkEventIds})
        $extra=@(if($sel.Count){Get-BridgeProperty $sel FollowUpEventIds})
        if($name -in 'restart','previous','music','strict','covered'){
            foreach($bubble in $shown){Assert-Case ($bubble.EventId -cin $spark) "Lost spark in $name"}
            Assert-Case ($original[0].EventId -cin $sel.DirectHitEventIds) "Lost direct input in $name"
        }
        if(!$Baseline -and $name -in 'restart','previous','music','own'){
            Assert-Case ($extra.Count -eq 1 -and $extra[0] -ceq $target.EventId) "Wrong owner in $name"
            Assert-Case ($target.EventId -cnotin $sel.DirectHitEventIds -and $target.EventId -cnotin $spark) "False hit in $name"
            Assert-Case ($picked.IndexOf($target.EventId)+1 -eq $picked.IndexOf($shown[0].EventId)) "Wrong order in $name"
            Assert-Case ($picked.Count -eq @($picked|Sort-Object -Unique).Count -and $sel.Units.Count -le 9) "Budget in $name"
        }else{
            Assert-Case ($target.EventId -cnotin $extra) "Crossed boundary in $name"
            Assert-Case ($target.EventId -cnotin $picked) "Unexpected input in $name"
        }
        foreach($other in ($before+$after)){Assert-Case ($other.EventId -cnotin $picked) "Unrelated neighbour in $name"}
        Write-Output "PASS $name spark=$($spark.Count) pairedInput=$($target.EventId -cin $extra)"
    }finally{$scope.Dispose()}
}
$old=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('spark-input-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory $run
try{
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach($case in 'restart','previous','music','unrelated','strict','covered','fragment','gap','wrong',
        'click','unknown','own','file','page','hidden','removed','decline','speaker'){Test-SparkOwner $case}
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$old
    $full=(Resolve-Path -LiteralPath $run).Path
    if([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^spark-input-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
