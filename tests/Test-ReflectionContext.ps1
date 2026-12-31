#requires -Version 7.2
# Local synthetic probe only. Inject a retrieval result, never start a worker.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ReportPath)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$assemblyPath=(Resolve-Path -LiteralPath $AssemblyPath).Path
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
function New-InjectedRecall($from,[string]$query,[string]$kind) {
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $hits=[Array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),0)
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'All')
    $rev=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $result=New-BridgeObject SemanticRecallResult @('synthetic-recall',$hash,$rev,'synthetic:1',$hits,'',$true,$root,$latest[0].SessionId,$domain,1L,1L,1L)
    $sparks=[Array]::CreateInstance($assembly.GetType('LilithBridge.SemanticGeometrySpark'),$from.Count)
    for($k=0;$k -lt $from.Count;$k++){
        $sha=Invoke-BridgeMethod MemoryStore SemanticTextHash @($from[$k].Text)
        if ($kind -eq 'stale' -and $k -eq 0) {$sha='0'*64}
        $item=New-BridgeObject SemanticGeometrySpark @($from[$k].EventId,$sha,0.77,2.1,'',0.0,'')
        $sparks.SetValue($item,$k)
    }
    Set-BridgeProperty $result BridgeSparks $sparks
    $result
}
function Invoke-DistantCase([int]$n,[string]$kind,[bool]$unlinked=$false){
    $root=Join-Path $run "$n-$kind-$unlinked"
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
    $config.ReviewContextMode='on_demand'
    $config.B1ContinuityEnabled=$true
    $config.B1ReflectionEnabled=$true
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $actual='仓库那回只印了四张票，门却要撕到第五张才开。'
    $lure='仓库那张发车时刻表贴歪了，最末一行有个墨点。'
    $late='发车时刻表排了四班，等第五班走后才鸣笛。'
    $old='发车时刻表要用什么颜色印刷？'
    $voice='我在月台上看看。'
    $a=New-ReadingExchange $actual $(if($kind -eq 'clicked'){'Clicked'}else{'None'}) '票根我先留着。'
    $b=New-ReadingExchange $lure None '纸有点薄。'
    $memory=New-ReadingStore
    $initial=New-ReadingExchange $old None '还有一点靛蓝。'
    $idea='我在想发车时刻表是不是还要印刷。'
    $seed=Save-ReadingSeed $initial $idea
    $texts=@('刚才水壶盖子掉啦。','车站的树开花了。')
    $notes=@('壶嘴也有缺口吗？','花开时也许会飘到台阶上。')
    for($i=0;$i -lt $n;$i++) {
        $episode=New-ReadingExchange $texts[$i] None '后来呢？'
        $prior=if($unlinked -and $i -eq 1){''}else{$seed}
        $null=Save-ReadingSeed $episode $notes[$i] $prior $false
    }
    $memory=New-ReadingStore
    if ($kind -eq 'restricted') {Set-ReadingBoundary '限制提及：四张票'}
    $latest=New-ReadingExchange $late None $voice
    Assert-Case ($a[0].SessionId -ne $latest[0].SessionId) 'No session gap'
    $candidates=switch($kind){
        empty {}
        lure {$b[0]}
        window {$latest[0]}
        stale {$a[0]; $b[0]}
        second {$b[0]; $a[0]}
        default {$a[0]}
    }
    $q=if($kind -eq 'mismatch'){'我在看晴雨表。'}else{$late}
    $recall=New-InjectedRecall @($candidates) $q $kind
    $cache=$memory.GetType().GetField('_lastDialogueSemanticRecall',$members)
    $cache.SetValue($memory,$recall)
    $prep=Invoke-BridgeMethod $memory PrepareReflection @($latest,1L)
    $step=Invoke-BridgeMethod $memory SelectB1Reflection @($config,$prep,'')
    try {
        Assert-Case ($null -ne $step) 'No selection'
        $body=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)
        $paired=Get-BridgeProperty $step OriginalWordsOnly
        $current=Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step)
        Assert-Case ($current -and $body.Contains($late) -and $body.Contains($old)) "Bad current or wrong thread $n $kind"
        $target=New-BridgeObject B1Ref @('b1',$seed,'','history')
        # Separate reconstruction of the ordinary packet. Only the earlier body was actually selected.
        $ref=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$target,[Threading.CancellationToken]::None,$latest,$(if($kind -ne 'mismatch'){$recall}))
        try {
            $diagnostic=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($ref)
            $diag=($diagnostic|ConvertFrom-Json).latent_spark_candidate
            $candidate=if(!$diag){'none'}elseif($diag.text -ceq $actual){'actual'}elseif($diag.text -ceq $lure){'lure'}else{'unexpected'}
            $expected=if($kind -in 'empty','mismatch','window','restricted'){'none'}elseif($kind -in 'second','lure','stale'){'lure'}else{'actual'}
            $out=if($body.Contains($actual)){'actual'}elseif($body.Contains($lure)){'lure'}else{'none'}
            Assert-Case ($body.Length -le 8000 -and $candidate -eq $expected -and $paired -eq ($n -ge 2 -and !$unlinked -and $expected -eq 'none') -and $out -eq $(if($paired){'none'}else{$expected})) "Unexpected $n $kind $candidate $paired $out"
            Assert-Case ($body.Contains($voice) -ne $paired -and $body.Contains($idea) -ne $paired) 'Wrong reply/idea'
            if ($kind -eq 'clicked'){Assert-Case $diag.speaker_label.Contains('点选') 'Lost source label'}
            if ($kind -eq 'actual' -and !$paired){
                Set-ReadingBoundary '限制提及：四张票'
                $blocked=!(Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step))
                Assert-Case $blocked 'A stale selection survived a new instruction'
            } else {$blocked=$null}
            [ordered]@{laterPages=$n;secondWithoutSeed=$unlinked;scenario=$kind;ordinaryRebuilt=$candidate;automatic=if($paired){'pair'}else{'ordinary'};seen=$out;reply=$body.Contains($voice);afterRestrictionBlocked=$blocked;body=$body|ConvertFrom-Json}
        } finally {$ref.Dispose()}
    } finally {$step.Dispose();$prep.Dispose()}
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$run=Join-Path ([IO.Path]::GetTempPath()) ('lilith-research-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom($assemblyPath)
    $data=@(foreach($n in 0,1,2){foreach($kind in 'empty','actual','lure','second','stale','mismatch','clicked','restricted','window'){Invoke-DistantCase $n $kind}})
    $data+=@(foreach($kind in 'empty','actual','lure'){Invoke-DistantCase 2 $kind $true})
    Assert-Case ($data.Count -eq 30) 'Incomplete result'
    if($ReportPath){ConvertTo-Json -Depth 18 -InputObject $data | Set-Content -Encoding utf8 -LiteralPath $ReportPath}
    Write-Output "PASS 30 reflection selections, label and revocation checks"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $path=(Resolve-Path -LiteralPath $run).Path
    if([IO.Path]::GetDirectoryName($path) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and [IO.Path]::GetFileName($path) -cmatch '^lilith-research-[a-f0-9]{32}$'){Remove-Item -LiteralPath $path -Recurse -Force}
}
