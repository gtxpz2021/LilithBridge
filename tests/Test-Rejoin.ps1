#requires -Version 7.2
# Real store, reflection commits, request-scoped source bodies and B1 budgets.
# Synthetic history only. No network or game. Each run gets new scratch data.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(), [switch]$Baseline,
      [string]$MscorlibShim="$PSScriptRoot/../../runtime/deps/mscorlib.dll")
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
# The short locator rechecks the actual rendered packet. On .NET the
# plugin's existing Mono compatibility shim owns CryptographicOperations.
$shim=(Resolve-Path -LiteralPath $MscorlibShim).Path
Add-Type -Path "$PSScriptRoot/ObservationWire.cs"
$assembly=[ObservationLoader]::new($shim).LoadFromAssemblyPath((Resolve-Path -LiteralPath $AssemblyPath).Path)
$beforeRoot=$env:LILITH_BRIDGE_DATA_DIR
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('rejoin-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run

function Initialize-RejoinStore([string]$name) {
    $script:root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation'
    $script:config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.B1ContinuityEnabled=$config.B1ReflectionEnabled=$true
    $config.TraceEnabled=$config.SemanticRecallEnabled=$false
    $config.ReviewContextMode='on_demand'
    $config.ReviewContextSlimSchema=$config.EmbodiedVerbsEnabled=$true
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $script:memory=New-ReadingStore
}
function Get-RejoinPacket([string]$query,$row=$null,[string]$mode='direct') {
    $current=New-ReadingInput $query None
    $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    try {
        Set-BridgeProperty $owner ReviewStore $memory
        Set-BridgeProperty $owner ReviewDataRoot $root
        Set-BridgeProperty $owner ReviewConfigRoot $root
        Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        $null=Invoke-BridgeMethod $owner SelectNativeCarrier
        if ($mode -eq 'no-tools') {Set-BridgeProperty $owner SourceEnvelope $false}
        $list=$owner.GetType().GetProperty('B1HostFootprint',$members).GetValue($owner)
        $bodies=$null
        if ($null -ne $row) {
            $typed=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
            $typed[0]=$row.PSObject.BaseObject
            [string[]]$ids=if($mode -eq 'neighbour'){@('other')}else{@($row.EventId)}
            $view=Invoke-BridgeMethod MemoryStore RenderExperienceBodyView @($typed,'lexical',$ids,$null,$null,$false,$null,$false)
            $null=Invoke-BridgeMethod $owner BindContextSourceBodies @($view)
            $list.AddRange($typed)
            $material=if($mode -eq 'removed'){''}else{$view.Block}
            $bodies=$owner.GetType().GetMethod('ContextSourceBodiesFor',$members).Invoke($owner,@($material.PSObject.BaseObject))
            Assert-Case ($bodies.Count -eq [int]($mode -ne 'removed')) 'Not a real body'
        }
        $p=Invoke-BridgeMethod $memory CaptureB1 @($owner,$query,$list,$bodies,$null,$true)
        Assert-Case ((Invoke-BridgeMethod $memory B1PacketPermitted @($p,$query))) 'Unusable packet'
        Assert-Case ((Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($p,$query,$config))) 'Unusable natural packet'
        $keys=@($p.Materials|ForEach-Object {$_.Ref.Key})
        Assert-Case ($keys.Count -eq $p.ShortRefs.Count -and $keys.Count -eq @($keys|Select-Object -Unique).Count) 'Duplicate key'
        foreach($key in $keys){
            Assert-Case (@($p.Footprint|Where-Object {$_.Key -ceq $key}).Count -ge 1) 'Missing permission footprint'
            Assert-Case (@($p.Omissions|Where-Object {$_.Ref.Key -ceq $key}).Count -eq 0) 'False omission'
        }
        $citation=@($p.Materials|Where-Object DependencyRole -eq 'direct_citation').Count
        if ($citation -or $mode -in 'lookup','no-tools') {
            if ($null -eq $bodies) { $bodies=[array]::CreateInstance($assembly.GetType('LilithBridge.RequestSourceBody'),0) }
            $empty=[array]::CreateInstance($assembly.GetType('LilithBridge.ProjectedHistoryTurn'),0)
            $read=$assembly.GetType('LilithBridge.B1ReadableView').GetMethod('TryCreate',$members)
            [object[]]$fields=@($p.PSObject.BaseObject,$bodies,$empty,$query.PSObject.BaseObject,$null,$null)
            Assert-Case ($read.Invoke($null,$fields)) "Natural display failed $($fields[5])"
            $text=Get-BridgeProperty $fields[4] Text
            if ($citation) {Assert-Case ($text.Contains('当时引用了材料') -and $text.Contains('关联原话1') -and !$text.Contains($row.Text)) 'Missing or duplicated raw quotation'}
            $links=[regex]::Matches($text,'本条 (b1:材料[0-9]+)')
            $want=!$Baseline -and $mode -eq 'lookup'
            Assert-Case ($links.Count -eq [int]$want) "Wrong lookup count in $mode"
            if ($want) {
                $label=$links[0].Groups[1].Value
                $ref='b1:'+$versions[3]
                Assert-Case (!$text.Contains($versions[3]) -and !$text.Contains('my_thoughts')) 'Unneeded version id or call instruction'
                Set-BridgeProperty $owner B1Packet $p
                Set-BridgeProperty $owner ReadableB1 $fields[4]
                Assert-Case (!$text.Contains($versions[2]) -and !$text.Contains($ideas[2])) 'Exposed a missing item'
                $json=@{scope='my_thoughts';question='这份笔记怎么来的？';ref=$ref}|ConvertTo-Json -Compress
                [object[]]$arguments=@($json.PSObject.BaseObject,$owner.PSObject.BaseObject,$null,$null)
                $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
                    Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
                Assert-Case ($parser.Invoke($null,$arguments)) 'Not an existing tool address'
                $read=$arguments[2]
                Assert-Case ($read.Mode -eq 'read' -and $read.SourceRefs.Count -eq 1 -and $read.SourceRefs[0] -ceq $ref) 'Wrong path'
                function Parse-VisibleAddress($lane,$addr,$ok) {
                    $cmd=@{scope=$lane;question='我当初怎么想的？';ref=$addr}|ConvertTo-Json -Compress
                    [object[]]$argv=@($cmd.PSObject.BaseObject,$owner.PSObject.BaseObject,$null,$null)
                    Assert-Case ($parser.Invoke($null,$argv) -eq $ok) "parse $lane $addr"
                    if($ok){return $argv[2]}
                }
                $formation=Parse-VisibleAddress my_thoughts $label $true
                Assert-Case ($formation.SourceRefs[0] -ceq $ref) 'Short address opened a different note'
                $direct=Parse-VisibleAddress my_trail $label $true
                Assert-Case ($direct.ThoughtDomain -eq 'personal_links' -and $direct.ThoughtVersion -ceq $ref) 'Direct link changed'
                $history=Parse-VisibleAddress my_trail "history:$label" $true
                Assert-Case ($history.ThoughtDomain -eq 'trail_history' -and $history.ThoughtVersion -ceq $ref) 'History link changed'
                $trace=Invoke-BridgeMethod $memory ReadTrailHistory @($owner,$history.ThoughtVersion)
                $traceText=Get-BridgeProperty $trace Json
                Assert-Case ($traceText.Contains($ideas[2]) -and $traceText.Contains($ideas[3])) 'History did not reach the target'
                Parse-VisibleAddress my_trail 'history:b1:材料9999' $false
                Parse-VisibleAddress my_thoughts 'b1:材料1' $false
                Set-BridgeProperty $owner ReadableB1 $null
                Parse-VisibleAddress my_thoughts $label $false
                $page=Invoke-BridgeMethod $memory ReadExactB1 @($ref.Substring(3),0,$query,$config,$true)
                Write-Host "short ref $label history=$($traceText.Length) formation=$((Get-BridgeProperty $page Json).Length)"
                $answer=(Get-BridgeProperty $page Json)|ConvertFrom-Json
                $cameBack=@($answer.records | Where-Object {$_.type -ceq 'saved_formation_supply' -and $_.source_ref -ceq ('b1:'+$versions[2]) -and $_.text -ceq $ideas[2]})
                Assert-Case ($cameBack.Count -eq 1 -and !$answer.write_references_added) 'Read did not reach the real historical target'
            }
        }
        return $p
    } finally { $owner.Dispose() }
}
function Assert-Rejoin($p,[string]$version,[bool]$expected,[string]$case) {
    $actual=@($p.Materials|Where-Object {$_.Ref.Version -ceq $version}).Count
    Assert-Case ($actual -eq [int]$expected) "$case expected=$expected actual=$actual"
}
function Save-RejoinUpdate($version,$turns,[string]$what) {
    $target=if ($version){New-BridgeObject B1Ref @('b1',$version,'','history')}
    $step=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$target,[Threading.CancellationToken]::None,$turns,$null)
    try {
        $page=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)|ConvertFrom-Json
        $old=if($version){$page.target_source_ref}
        $note=if($what -in 'about','unbound'){
            $source=$page.recent_utterances[0].source_ref
            $about=@()
            if($what -eq 'about'){$about+=@($source)}
            @{v=3;text='也许她喜欢的是纸板的触感。';scope='这一次的手感';conditions='先不确定';nature='hypothesis';about=$about;sources=@($source);relation='';target=''}
        }elseif($what -eq 'settles'){@{settles=$old;why='先放下这件事。'}}else{
            @{maybe='也许她喜欢的是纸板的触感。';from=@($old,$page.recent_utterances[0].source_ref);revises=$old}
        }
        $raw=@{b1=$note}|ConvertTo-Json -Compress -Depth 5
        [object[]]$fields=@($raw.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)
        Assert-Case ($parser.Invoke($null,$fields)) 'Update parse'
        Assert-Case (Invoke-BridgeMethod $step Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Update accepted'
        $saved=Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
        Assert-Case ($saved.Saved) "Update failed $($saved.Outcome)"
        return $saved.Version
    } finally { $step.Dispose() }
}
try {
    Initialize-RejoinStore 'quote'
    $q='一整晚的雨停了，出门走走。'
    $first=New-ReadingExchange '纸盒的折边有一点毛刺。' None '摸起来会扎手吗？'
    $copy=New-ReadingExchange $first[0].Text None '换个角度看。'
    $note=Save-ReadingSeed $first '我猜她是在试探手指的感觉。'
    $memory=New-ReadingStore
    $joined=Get-RejoinPacket $q $first[0]
    Assert-Rejoin $joined $note (!$Baseline) 'direct quote'
    if(!$Baseline) {
        $item=@($joined.Materials|Where-Object {$_.Ref.Version -ceq $note})[0]
        Assert-Case ($item.DependencyRole -ceq 'direct_citation' -and $item.DiscoverySource.Version -ceq $first[0].EventId -and $item.Nature -ceq 'hypothesis') 'Wrong citation or certainty'
    }
    Assert-Rejoin (Get-RejoinPacket $q $copy[0]) $note $false 'same text on another occasion'
    Assert-Rejoin (Get-RejoinPacket $q $first[0] removed) $note $false 'not on wire'
    Assert-Rejoin (Get-RejoinPacket '你好' $first[0]) $note $false 'filler'
    Assert-Rejoin (Get-RejoinPacket '别提旧事。' $first[0]) $note $false 'opt out'
    $large='屋外吹来阵风'*998
    $full=Get-RejoinPacket $large $first[0]
    Assert-Rejoin $full $note $false 'no spare room'
    Assert-Case (@($full.Materials|Where-Object Text -ceq $large).Count -eq 1) 'Input displaced'
    $late=''
    Set-ReadingBoundary ('撤回判断：b1:'+$note)
    Assert-Rejoin (Get-RejoinPacket $q $first[0]) $note $false 'withdrawn'
    if(!$Baseline) {
        Assert-Case (!(Invoke-BridgeMethod $memory B1PacketPermitted @($joined,$q))) 'Withdrawn in flight'
        Assert-Case (!(Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($joined,$q,$config))) 'Withdrawn in natural view'
    }
    Write-Output 'quote, duplicate, removed, greeting, refusal and withdrawal PASS'

    foreach ($kind in 'about','unbound') {
        Initialize-RejoinStore $kind
        $row=New-ReadingExchange '摸摸这一层有很细的瓦楞。' None '是平的还是卷曲的？'
        $idea=Save-RejoinUpdate '' $row $kind
        $memory=New-ReadingStore
        Assert-Rejoin (Get-RejoinPacket $q $row[0] neighbour) $idea (!$Baseline -and $kind -eq 'about') "neighbour $kind"
        Assert-Rejoin (Get-RejoinPacket $q $row[0]) $idea (!$Baseline) "hit $kind"
    }
    Write-Output 'explicit object and unbound neighbour PASS'

    Initialize-RejoinStore 'chain'
    $words=@('琥珀书签压住了窗帘。','我拿走了昨天的收据。','桥那边今天有人发传单。','火炉旁边摆了软垫。')
    $ideas=@('也许琥珀书签压住了窗帘。','当时我以为是怕风吹走纸。','似乎还有别的用处。','这回我觉得也像是为了留个记号。')
    $versions=@()
    $prior=''
    for($i=0;$i -lt $words.Count;$i++) {
        $a=New-ReadingExchange $words[$i] None '看见了。'
        $prior=Save-ReadingSeed $a $ideas[$i] $prior
        $versions+=$prior
    }
    $memory=New-ReadingStore
    $chain=Get-RejoinPacket '琥珀书签压住了窗帘。'
    foreach($i in 0,2,3){Assert-Rejoin $chain $versions[$i] $true 'original selection'}
    Assert-Rejoin $chain $versions[1] (!$Baseline) 'middle of chain'
    if(!$Baseline) {
        $all=@($chain.Materials|Where-Object {$_.Ref.Kind -eq 'b1'}|ForEach-Object {$_.Ref.Version})
        Assert-Case (($all -join ',') -ceq ($versions -join ',')) 'Wrong order'
    }
    $extra=New-ReadingExchange '便当盒已经空了。' None '好。'
    $last=Save-ReadingSeed $extra '看起来是特意空出来的。' $versions[3]
    $memory=New-ReadingStore
    foreach ($mode in 'lookup','no-tools') {
        $long=Get-RejoinPacket '琥珀书签压住了窗帘。' $null $mode
        Assert-Rejoin $long $versions[2] $false 'unopened history'
        Assert-Rejoin $long $last $true 'latest retained'
    }
    Write-Output 'one step, longer chain with voluntary lookup, no tool route PASS'

    Initialize-RejoinStore 'update'
    $before=New-ReadingExchange '轮船靠岸时扔下来的纸盒子。' None '什么颜色？'
    $one=Save-ReadingSeed $before '也许她要收集这些旧箱子。'
    $later=New-ReadingExchange '我每次都摸一下瓦楞的纹路。' None '明白了。'
    $two=Save-RejoinUpdate $one $later revises
    $memory=New-ReadingStore
    $history=Get-RejoinPacket $q $before[0]
    Assert-Rejoin $history $one $false 'old quote does not resurrect an obsolete head'
    Assert-Rejoin $history $two $false 'revision did not cite the old words directly'
    $paired=Get-RejoinPacket $q $later[0]
    Assert-Rejoin $paired $two (!$Baseline) 'newer exact quote'
    Assert-Rejoin $paired $one (!$Baseline) 'history only with replacement'
    if(!$Baseline){
        $past=@($paired.Materials|Where-Object {$_.Ref.Version -ceq $one})[0]
        $latest=@($paired.Materials|Where-Object {$_.Ref.Version -ceq $two})[0]
        Assert-Case ($past.State -ceq 'historical_retained' -and $latest.Target -ceq $past.Ref.Key -and $latest.Relation -ceq 'revises') 'Old view presented as current'
    }
    $next=New-ReadingExchange '我得出发了。' None '慢走。'
    $null=Save-RejoinUpdate $two $next settles
    $memory=New-ReadingStore
    $quiet=Get-RejoinPacket $q $later[0]
    foreach ($v in $one,$two) {Assert-Rejoin $quiet $v $false 'shelved'}
    if(!$Baseline){Assert-Case (!(Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($paired,$q,$config))) 'Settled in flight'}
    Write-Output 'revision, reopen, and putting it aside PASS'
} finally { $env:LILITH_BRIDGE_DATA_DIR=$beforeRoot }

