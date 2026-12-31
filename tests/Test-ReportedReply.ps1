#requires -Version 7.2
# Real store, reflection commits, request-scoped source bodies and B1 budgets.
# Synthetic history only. No network or game. Each run gets new scratch data.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(), [switch]$Baseline,[switch]$Together,[switch]$OriginalReply,
      [string]$MscorlibShim="$PSScriptRoot/../../runtime/deps/mscorlib.dll")
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
# The short locator rechecks the actual rendered packet. On .NET the
# plugin's existing Mono compatibility shim owns CryptographicOperations.
# The integrated plugin links the cited note. Earlier fixtures can still opt out.
if (!$PSBoundParameters.ContainsKey('Together')) { $Together = !$Baseline -and !$OriginalReply }
$shim=(Resolve-Path -LiteralPath $MscorlibShim).Path
Add-Type -Path "$PSScriptRoot/ObservationWire.cs"
$assembly=[ObservationLoader]::new($shim).LoadFromAssemblyPath((Resolve-Path -LiteralPath $AssemblyPath).Path)
$beforeRoot=$env:LILITH_BRIDGE_DATA_DIR
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('reported-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run

function Initialize-ReportedStore([string]$name) {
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
function Save-ReportedNote($turns,[int[]]$indices,[string]$text) {
    $step=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$null,[Threading.CancellationToken]::None,$turns,$null)
    Assert-Case ($null -ne $step) 'No reflection window'
    try {
        $page=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step) | ConvertFrom-Json
        $refs=@(foreach ($i in $indices) { $page.recent_utterances[$i].source_ref })
        $note=@{maybe=$text;from=$refs;scope='我当时的猜测';conditions='也许只是巧合'}
        $raw = @{b1=$note} | ConvertTo-Json -Compress -Depth 5
        [object[]] $fields = @($raw.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)
        Assert-Case ($parser.Invoke($null,$fields)) 'Unexpected parse failure'
        Assert-Case (Invoke-BridgeMethod $step Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Not accepted'
        $saved = Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
        Assert-Case ((Get-BridgeProperty $saved Outcome) -ceq 'retained') 'Unexpected note outcome'
        Get-BridgeProperty $saved Version
    } finally { $step.Dispose() }
}


function Get-Supply([string]$query,[string]$mode='ordinary') {
    $current=New-ReadingInput $query None
    $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    try {
        Set-BridgeProperty $owner ReviewStore $memory
        Set-BridgeProperty $owner ReviewDataRoot $root
        Set-BridgeProperty $owner ReviewConfigRoot $root
        Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        $null=Invoke-BridgeMethod $owner SelectNativeCarrier
        if ($mode -eq 'no-tools') {Set-BridgeProperty $owner SourceEnvelope $false}
        $list=$owner.GetType().GetProperty("B1HostFootprint",$members).GetValue($owner)
        $bodies=[array]::CreateInstance($assembly.GetType('LilithBridge.RequestSourceBody'),0)
        if ($mode.StartsWith('vector')) {
            # Inject a worker result, never contact a provider. The old answer
            # is actually rendered, with a real context locator in the same request.
            $typed=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
            $typed[0]=$first[1]
            $msg=Invoke-BridgeMethod (Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog) FindByEvent @($first[1].EventId)
            $hits=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),1)
            $strength=if($mode -eq 'vector-weak'){0.4}elseif($mode -eq 'vector-middle'){0.6}else{0.82}
            $hits[0]=New-BridgeObject SemanticRecallCandidate @($msg.Key,$msg.TextHash,$strength,0,0,'message',$msg.VersionFingerprint,1)
            $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
            $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
            if ($mode -eq 'vector-other') { $hash='stale' }
            $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
            $vector=New-BridgeObject SemanticRecallResult @('fixture',$hash,$revision,'test',$hits,'',$true,$root,'',$domain,1L,1L,1L)
            $sem=New-BridgeObject SemanticRequestMaterial @('fixture',1L,$query,$root)
            $sem.GetType().GetField('Result',$members).SetValue($sem,$vector.PSObject.BaseObject)
            Set-BridgeProperty $owner SemanticMaterial $sem
            $view=Invoke-BridgeMethod MemoryStore RenderExperienceBodyView @($typed,'semantic',[string[]]@($first[1].EventId),$null,$null,$false,$null,$false)
            $null=Invoke-BridgeMethod $owner BindContextSourceBodies @($view)
            $list.AddRange($typed)
            $supply=if($mode -eq 'vector-cut'){''}else{$view.Block}
            $bodies=$owner.GetType().GetMethod('ContextSourceBodiesFor',$members).Invoke($owner,@($supply.PSObject.BaseObject))
            Assert-Case ($bodies.Count -eq [int]($mode -ne 'vector-cut')) 'Missing host locator'
        }
        $p=Invoke-BridgeMethod $memory CaptureB1 @($owner,$query,$list,$bodies,$null,$true)
        Assert-Case (Invoke-BridgeMethod $memory B1PacketPermitted @($p,$query)) 'Permission'
        Assert-Case (Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($p,$query,$config)) 'Natural permission'
        $keys=@($p.Materials|ForEach-Object {$_.Ref.Key})
        Assert-Case ($keys.Count -eq $p.ShortRefs.Count -and $keys.Count -eq @($keys|Select-Object -Unique).Count) 'Duplicate'
        foreach($key in $keys){
            Assert-Case (@($p.Footprint|Where-Object {$_.Key -ceq $key}).Count -ge 1) 'No permission footprint'
        }
        $empty=[array]::CreateInstance($assembly.GetType('LilithBridge.ProjectedHistoryTurn'),0)
        $read=$assembly.GetType('LilithBridge.B1ReadableView').GetMethod('TryCreate',$members)
        [object[]]$fields=@($p.PSObject.BaseObject,$bodies,$empty,$query.PSObject.BaseObject,$null,$null)
        Assert-Case ($read.Invoke($null,$fields)) "Natural display failed $($fields[5])"
        $text=Get-BridgeProperty $fields[4] Text
        $raw=@($p.Materials|Where-Object DependencyRole -eq 'returned_speech')
        $notes=@($p.Materials|Where-Object DependencyRole -eq 'direct_citation')
        foreach ($word in $raw) {
            $folded=$mode.StartsWith('vector') -and $word.Ref.Version -eq $first[1].EventId
            Assert-Case (($text.Split([string]$word.Text,[StringSplitOptions]::None).Count-1) -eq [int](!$folded)) "Wrong copies in $mode"
        }
        if($notes.Count){
            $match=[regex]::Match($text,'本条 (b1:材料[0-9]+)')
            Assert-Case ($match.Success -and (Get-BridgeProperty $p FormationLookupKey) -eq ('b1:'+$version)) 'Missing formation address'
            Set-BridgeProperty $owner B1Packet $p
            Set-BridgeProperty $owner ReadableB1 $fields[4]
            $json=@{scope='my_trail';question='我当时依据了哪几句？';ref=$match.Groups[1].Value}|ConvertTo-Json -Compress
            [object[]]$argv=@($json.PSObject.BaseObject,$owner.PSObject.BaseObject,$null,$null)
            $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
                Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
            Assert-Case ($parser.Invoke($null,$argv) -and $argv[2].ThoughtVersion -ceq ('b1:'+$version)) 'Wrong or unusable trail'
            Assert-Case ($text.Contains('当时引用了材料') -and $text.Contains($idea) -and $notes[0].DiscoverySource.Version -ceq $first[0].EventId) 'Incorrect attribution'
        }
        return @{p=$p;raw=$raw.Count;notes=$notes.Count;text=$text}
    } finally { $owner.Dispose() }
}

try {
    $q='收件人发来一张照片。我写下借一片松涛，她却把信折成小飞机，放在琴盖上。照片还拍到了那只跛脚的乌鸦。'
    $other='她读完了，把那一页做成纸飞机搁在了钢琴旁边，我想起来告诉你一声。'
    $prompt='给外婆寄本空白册子，扉页写点啥？'
    $line='试着题上“借一片松涛”，她在林场工作过，听着亲切。等信送到了，看看她会怎么回。'
    $idea='我猜她惦念的是旧时的同事。'
    $late=''
    foreach($case in 'return','no-note','near','noun','switched','duplicate','restricted','gesture','no-tools','budget','vector','vector-note','vector-paraphrase','vector-ambiguous','correction-before','correction-after','vector-weak','vector-cut','vector-other','vector-middle','repeat','decline','present-only','note-tight','note-lost'){
        Initialize-ReportedStore $case
        $first=New-ReadingExchange $prompt $(if($case -eq 'gesture'){'Attachment'}else{'None'}) $line
        $second=New-ReadingExchange '她住林场旁边，在码头做会计。' None '噢，那我想错了，原来隔着一条河。'
        $null=New-ReadingExchange '树上的猫跑哪儿去了？' None '跳到对面的屋顶了。'
        if ($case -eq 'repeat') {$null=New-ReadingExchange $q None '已经折好了吗？'}
        if ($case -in 'duplicate','vector-ambiguous') {$null=New-ReadingExchange '明信片怎么题字？' None '可题上“借一片松涛”，再压一枚印章。'}
        if ($case -in 'return','vector-note','vector-paraphrase','present-only','note-tight','note-lost') {
            $turns=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),4)
            $first.CopyTo($turns,0);$second.CopyTo($turns,2)
            [int[]]$indices=if ($case -eq 'present-only') {2} else {0,2}
            $version=Save-ReportedNote $turns $indices $idea
        }
        $memory=New-ReadingStore
        $correct='更正原话：“'+$prompt+'”→“说的是外公。”'
        if($case -eq 'correction-before') {Set-ReadingBoundary $correct source_corrected}
        if($case -eq 'restricted'){Set-ReadingBoundary '限制提及：林场'}
        $word=switch ($case) {
            near {$q.Replace('松涛','松涛声')}
            noun {$q.Replace('我写下','我听见')}
            switched {$q+'换个话题吧。'}
            decline {'不要翻以前的聊天记录。'+$q}
            budget {$q+'南风'*2950}
            'note-tight' {$q+'岚'*(6000-$q.Length-$prompt.Length-$line.Length-$second[0].Text.Length)}
            'note-lost' {$q+'岚'*(6000-$q.Length-$prompt.Length-$line.Length)}
            'vector-paraphrase' {'我写下愿借远山一阵风，她读完就把那一页做成纸飞机搁在了钢琴旁边。'; break}
            'vector-ambiguous' {$q; break}
            { $_.StartsWith('vector') } {$other}
            default {$q}
        }
        $result=Get-Supply $word $case
        $want=!$Baseline -and $case -in 'return','no-note','present-only','vector','vector-note','vector-paraphrase','correction-after'
        $linked=$Together -and $case -in 'return','vector-note','vector-paraphrase'
        Write-Host "$case added=$($result.raw) note=$($result.notes) pieces=$($result.p.Materials.Count)"
        $expected=if ($Baseline) {0} elseif ($case.StartsWith('note-')) {
            if ($OriginalReply){2}elseif ($case -eq 'note-tight'){3}else{0}
        } elseif ($linked -or ($want -and !$OriginalReply)){4}elseif($want){2}else{0}
        Assert-Case ($result.raw -eq $expected) "Wrong raw supply in $case"
        if ($expected -ge 3) {Assert-Case ($result.text.Contains($second[0].Text)) "Missing other speaker in $case"}
        Assert-Case ($result.notes -eq [int]$linked) "Wrong note in $case"
        if($want){Assert-Case ($result.text.Contains($prompt)) 'Wrong question'}
        if($linked){
            Assert-Case ($result.text.Contains($second[0].Text) -and $result.text.Contains($second[1].Text)) 'No correction'
            Set-ReadingBoundary ('撤回判断：b1:'+$version)
            Assert-Case (!(Invoke-BridgeMethod $memory B1PacketPermitted @($result.p,$word))) 'Withdrawn in flight'
            Assert-Case (!(Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($result.p,$word,$config))) 'Readable withdrawal'
        }
        if ($case -eq 'correction-after' -and $want) {
            Set-ReadingBoundary $correct source_corrected
            Assert-Case (!(Invoke-BridgeMethod $memory B1PacketPermitted @($result.p,$word))) 'Correction in flight'
            Assert-Case (!(Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($result.p,$word,$config))) 'Readable correction'
        }
        if ($case -eq 'no-note' -and $want) {
            Set-ReadingBoundary '限制提及：林场'
            Assert-Case (!(Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($result.p,$word,$config))) 'Revoked raw speech'
        }
    }
    if (!$Baseline) {
        # New activity. No note, restart, one of two guesses answered.
        $prompt='搬家时翻出来一串旧铜管，一直没想好放哪儿。'
        $line='先把风铃挂到窗边试试？我猜邻居会嫌响，猫倒会守着它。'
        $update='其实隔壁担心的是刮风掉下去。猫会不会来，还说不准。'
        $response='是我想错了。那先看看绳结牢不牢。'
        $news='风铃总算挂好了，午后窗台上多了几个脚印。'
        $pair=$prompt.Length+$line.Length
        foreach ($case in 'other','switch','same','two','gap','blocked','ordinary','tight','lost','later','other-object') {
            Initialize-ReportedStore ('wind-'+$case)
            $offer=if ($case -eq 'other-object') {'要不要挂张画配那串风铃？'}else{$line}
            $first=New-ReadingExchange $prompt None $offer
            if ($case -eq 'gap') { $null=New-ReadingExchange '桌上的萝卜蔫了。' None '喝口水吧。' }
            $second=New-ReadingExchange $update None $response
            if ($case -eq 'two') { $null=New-ReadingExchange '门上的装饰呢？' None '要不把风铃挂在店门口？' }
            $null=New-ReadingExchange '午后巷口的野花开了。' None '什么颜色？'
            $memory=New-ReadingStore
            if ($case -eq 'blocked') { Set-ReadingBoundary '限制提及：隔壁' }
            $word=switch ($case) {
                other {'侄子拿风铃当话筒学广播。'}
                same {'风铃终于修好了，声音好清脆。'}
                switch {$news+'换个话题吧。'}
                tight {$news+'岚'*(6000-$news.Length-$pair-$update.Length)}
                lost {$news+'岚'*(6000-$news.Length-$pair)}
                default {$news}
            }
            $result=Get-Supply $word $case
            Write-Host "wind-$case added=$($result.raw) chars=$($result.p.SuppliedChars)"
            $n=if ($OriginalReply){0}elseif ($case -eq 'gap'){2}elseif ($case -eq 'tight'){3}elseif ($case -in 'ordinary','later'){4}else{0}
            Assert-Case ($result.raw -eq $n -and !$result.notes) "Wrong passage in $case"
            if ($n -ge 3) {
                Assert-Case ($result.text.Contains($line) -and $result.text.Contains($update)) 'Lost an expectation or the update'
            }
            if ($case -eq 'later' -and $n) {
                Set-ReadingBoundary '限制提及：隔壁'
                Assert-Case (!(Invoke-BridgeMethod $memory B1PacketPermitted @($result.p,$word))) 'In flight'
                Assert-Case (!(Invoke-BridgeMethod $memory ReadableB1SourcesPermitted @($result.p,$word,$config))) 'Readable in flight'
            }
        }
    }
    Write-Output 'Reported exchange PASS'
} finally { $env:LILITH_BRIDGE_DATA_DIR=$beforeRoot }


