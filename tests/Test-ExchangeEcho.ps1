#requires -Version 7.2
# No provider, semantic worker or daily archive. Use -Baseline for return.
param([Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot=[IO.Path]::GetTempPath(),[switch]$Baseline)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Test-ExchangeEcho([string]$name){
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $late=""
    $original='上次在河西渡口，按了三下车铃，老许才把船划过来。'
    $guess='原来你和老许约了三声暗号。叮叮叮，我也学会啦。'
    $fresh='刚又碰到他了。我把你的点子讲给他听，这回真说定了。两声接我，三声别动。'
    $comment='第三下这是换了份差事。'
    $other='记得那三声车铃吗，今天的风比那天还大。'
    $question='河西渡口的老许又在对岸。风比上次还大。我把车停在岸边了。铃怎么按，你来指挥。'
    if($name -eq 'piano'){
        $original='南站候车室那架旧钢琴，我只弹了四个小节就让座了。'
        $guess='你把最后一段留给后面的小孩接呀。接力的规矩是谁定的？'
        $fresh='没接力，手疼而已。今天这个玩法倒是和小孩商量好了，碰拳才换人。'
        $comment='原来四个小节不管了，那我可以一直弹到天黑。'
        $other='四个小节都吹跑调了。'
        $question='南站候车室里，又是那架旧钢琴。轮到我弹了，后面那小孩也来了。你给我当裁判。'
    }
    if($name -eq 'pronouns'){
        $original='华山路的旧照相馆，我把门上的小广告撕了。'
        $guess='我跟你打赌还会再贴回来。'
        $fresh='我跟你说，舅妈那只猫产崽了。'
        $comment='我把纸盒改成猫窝怎么样？'
        $other='小广告上写着招租。'
        $question='华山路的旧照相馆还亮着灯。'
    }
    if($name -eq 'oneway'){$fresh='刚又碰到他了。我说今天想过河。'}
    if($name -eq 'noreply'){$comment='难怪会这样啊。'}
    $first=New-ReadingExchange $original None $guess
    $memory=New-ReadingStore
    if($name -notin 'piano','pronouns'){
        $null=New-ReadingExchange '没约。头两下隔着风他听不见。我喜欢你那声叮叮叮倒是真的。' None '原来是风没把前两下送过去，白给第三下派了个重要活儿。'
        $memory=New-ReadingStore
    }
    $kind=switch($name){click {'Clicked'};unknown {'Unknown'};file {'File'};page {'Page'};default{'None'}}
    $second=New-ReadingExchange $fresh $kind $comment
    $memory=New-ReadingStore
    $diversion=New-ReadingExchange $other None '这下得把帽子按紧。'
    if($name -eq 'hidden'){Set-ReadingBoundary '限制提及：两声接我'}
    if($name -eq 'removed'){Set-ReadingBoundary ('删除记忆：'+$fresh)}
    if($name -eq 'decline'){$question='别翻历史记录。'+$question}
    $memory=New-ReadingStore
    $current=New-ReadingInput $question None
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($question,$true)
    try{
        $window=$memory.GetType().GetMethod('GetRequestHistorySelection',$members).Invoke($memory,@($config,$null))
        [string[]]$ids=@($window|ForEach-Object EventId)
        if($name -eq 'covered'){$ids+=$second[0].EventId}
        if($name -eq 'fragment'){$ids+=$second[1].EventId}
        if($name -eq 'noanchor'){$ids+=$first[1].EventId}
        $prev=$name -eq 'previous'
        if($name -eq 'strict'){
            $sel=$memory.GetType().GetMethod('GetContextExperiences',$members).Invoke($memory,@($window,$question,9,$ids,$prev,'',$null,$null,$null,$null))
        }else{
            $sel=$memory.GetType().GetMethod('GetDialogueExperiences',$members).Invoke($memory,@($window,$question,$ids,$prev,$null,$null))
        }
        $picked=@($sel|ForEach-Object EventId)
        $spark=@(if($sel.Count){$sel.SparkEventIds})
        $extra=@(if($sel.Count){Get-BridgeProperty $sel FollowUpEventIds})
        $wanted=(!$Baseline -and $name -in 'ordinary','previous','piano')
        $count=@($second | Where-Object { $_.EventId -cin $extra }).Count
        Assert-Case ($count -eq (2*[int]$wanted)) "Unexpected context in $name, count=$count"
        if($sel.Count){
            Assert-Case ($sel.Units.Count -le 9 -and $picked.Count -eq @($picked|Sort-Object -Unique).Count) "Budget $name"
            if($name -in 'ordinary','previous','piano','strict','pronouns','oneway'){
                Assert-Case ($first[0].EventId -cin $sel.DirectHitEventIds -and $diversion[0].EventId -cin $spark) "Primary or spark changed in $name"
                foreach($part in $second){
                    Assert-Case ($part.EventId -cnotin $sel.DirectHitEventIds -and ($part.EventId -cin $picked) -eq $wanted) "Wrong supply in $name"
                }
            }
        }
        Write-Output "PASS $name additions=$count"
    }finally{$scope.Dispose()}
}
$old=$env:LILITH_BRIDGE_DATA_DIR
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('exchange-echo-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory $run
try{
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach($case in 'ordinary','previous','strict','oneway','noreply','pronouns','piano','click','file','page','unknown',
        'covered','fragment','noanchor','hidden','removed','decline'){Test-ExchangeEcho $case}
}finally{$env:LILITH_BRIDGE_DATA_DIR=$old}
