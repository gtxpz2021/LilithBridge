#requires -Version 7.2
# Synthetic transactions on a fresh archive; no provider.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ReferenceRoot='', [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
function New-SequenceOwner([bool]$quiet=$false) {
    $owner=if ($quiet) {
        New-BridgeObject DialogueRequest @($config,'',$null,'',$null,'dialogue',$false)
    } else {
        New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    }
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    if ($quiet) {
        Set-BridgeProperty $owner IsAutonomousImpulse $true
        Set-BridgeProperty $owner PersonalTime $true
        Set-BridgeProperty $owner IsEmbodiedParticipation $true
    }
    $null=Invoke-BridgeMethod $owner SelectNativeCarrier
    $owner
}
function Get-Read([string]$ref,[string]$cue,[string]$scope='my_replies') {
    $json=@{scope=$scope;question='我俩说了什么？';ref=$ref;query=$cue}|ConvertTo-Json -Compress
    [object[]]$fields=@($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    if ($parse.Invoke($null,$fields)) { return $fields[2] }
}
function Read-Page([string]$ref,[string]$cue,[string]$scope='my_replies',[switch]$Omitted) {
    $args1=Get-Read $ref $cue $scope
    Assert-Case ($null -ne $args1) "parse $scope"
    Assert-Case (Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$args1)) 'budget'
    $page=Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$request,$args1,$memory,$derived,$null,[Threading.CancellationToken]::None)
    if ($page.SourceSnapshot) {
        Assert-Case (Test-Current $page) 'stale immediately'
        if ($Omitted){ Set-BridgeProperty $page InspectionBodiesOmitted $true }
        Assert-Case (Invoke-BridgeMethod $request RegisterReviewOutcome @($page,[Action]{})) 'not registered'
    }
    $page
}
function Test-Current($page) {
    Invoke-BridgeMethod $page.SourceSnapshot TryUse @([Func[bool]]{$true})
}
function New-Config {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'scratch mismatch'
    $cfg=New-BridgeObject BridgeConfig
    $cfg.DataDirectory=$root
    $cfg.SemanticRecallEnabled=$false
    $cfg.EmbodiedRoomEnabled=$false
    $cfg.EmbodiedCodeEnabled=$false
    $cfg.TraceEnabled=$false
    $cfg.B1ContinuityEnabled=$true
    $cfg.B1ReflectionEnabled=$true
    $cfg.EmbodiedVerbsEnabled=$true
    $cfg.EmbodiedIdleLifeEnabled=$true
    $cfg.InterventionInquiryEnabled=$true
    $cfg.ReviewContextMode='on_demand'
    $cfg.ReviewContextSlimSchema=$true
    $cfg.ReviewMaxRecords=6
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($cfg)
    $null=Invoke-BridgeMethod ConfigStore Publish @($cfg)
    $cfg
}
function Test-Reading([string]$case){
    $root=(New-Item -ItemType Directory -Path "$run/$case").FullName
    $config=New-Config
    $memory=New-ReadingStore
    $late=''
    $pre=New-ReadingExchange '他桌上一直放着两副手套。' None '一副是小号。'
    $one=New-ReadingExchange '他看见我来就摘了一只。' None '我猜他想跟你握手。'
    if ($case -eq 'trail') { $v=Save-ReadingSeed $one '那也许是他习惯的礼节。' }
    if ($case -notin 'same','hole') { $memory=New-ReadingStore }
    $two=New-ReadingExchange '他在摸口袋里的车钥匙。' None '那还挺实用。'
    if ($case -eq 'hidden') { Set-ReadingBoundary ('限制提及：'+$two[0].Text) }
    $memory=New-ReadingStore
    $three=New-ReadingExchange '店长把留言本转过来了。' None '是想听听你的意见吗？'
    $four=New-ReadingExchange '我写了句谢谢，他说自己想听点批评。' None '我那会儿还猜对了一点。'
    $memory=New-ReadingStore
    if ($case -eq 'cap') { $config.ReviewMaxRecords=3 }
    if ($case -eq 'small') { $config.ReviewMaxRecords=4 }
    if ($case -eq 'disabled') { $config.InterventionInquiryEnabled=$false }
    if ($case.StartsWith('turn-')) {
        $later=New-ReadingExchange '他又摘了一只手套。' None '这回想握手？'
        $memory=New-ReadingStore
        if ($case -eq 'turn-denied'){ Set-ReadingBoundary ('限制提及：'+$one[0].Text) }
    }
    $query='现在来看看。'
    $current=New-ReadingInput $query None
    if ($case -eq 'hole') { Set-ReadingArchive $two[0] 'unreadable' }
    $request=New-SequenceOwner ($case -eq 'quiet')
    try {
        Assert-Case ($null -eq (Get-Read '#v00000000' '留言本')) 'unoffered handle'
        if ($case -eq 'disabled') {Assert-Case ($null -eq (Get-Read 'both' '握手')) 'disabled route';return}
        if ($case.StartsWith('turn-')) {
            $mode=if ($case -eq 'turn-basic'){''}else{'both'}
            $page=Read-Page $mode '握手' -Omitted:($case -eq 'turn-omitted')
            Assert-Case ($page.Json.Contains($later[1].Text)) 'lost newest on first read'
            $focus='both'
            $cue='摘了一只 握手'
            if ($case -eq 'turn-pin'){
                $focus=($page.Json|ConvertFrom-Json).来回[0].my_replies_ref
                $cue=''
            }
            if ($case -eq 'turn-only'){ $cue='这回想' }
            if ($case -eq 'turn-reset'){
                $request.Dispose()
                $request=New-SequenceOwner
            }
            $next=Read-Page $focus $cue
            $entry=($next.Json|ConvertFrom-Json).来回[0]
            $moved=$case -eq 'turn-reword'
            $expected=if($moved){$one[1].Text}else{$later[1].Text}
            Assert-Case ($entry.我的答话.原话 -ceq $expected) "wrong second focus $case"
            Assert-Case ($next.Json.Contains('这里翻到另一处') -eq $moved) 'wrong scope'
            if ($case -eq 'turn-pin'){
                # Only handles can expire on the last permitted call. Pinning
                # must bring both speakers and the same adjacent words back.
                $first=($page.Json|ConvertFrom-Json).来回[0]
                $then=$first|Select-Object -ExcludeProperty my_replies_ref,my_trail_ref|ConvertTo-Json -Depth 20 -Compress
                $now=$entry|Select-Object -ExcludeProperty my_replies_ref,my_trail_ref|ConvertTo-Json -Depth 20 -Compress
                Assert-Case ($then -ceq $now) 'pinned page lost context'
            }
            if ($moved) {
                Assert-Case ($entry.接下去.提交.原话 -ceq $two[0].Text) 'lost subsequent input'
                Set-ReadingBoundary ('限制提及：'+$two[0].Text)
                Assert-Case (!(Test-Current $next) -and (Test-Current $page)) 'withdrawal after second read'
            }
            return
        }
        if ($case -eq 'missing') {
            $res=Read-Page both '摘了一只 车钥匙'
            Assert-Case (($res.Json|ConvertFrom-Json).status -ceq 'unavailable') 'stitched clues across turns'
            return
        }
        $q=if($case -eq 'input'){'摘了一只'}elseif($case -eq 'live'){'猜对了'}elseif($case -eq 'blank'){''}else{'摘 一只 握手'}
        $page=Read-Page both $q -Omitted:($case -eq 'omitted')
        $view=$page.Json|ConvertFrom-Json
        Assert-Case ($view.status -ceq 'ok' -and $view.来回.Count -eq 1) "no page $case"
        $row=$view.来回[0]
        if ($case -eq 'live'){
            Assert-Case (!$row.接下去 -and !$page.Json.Contains($query)) 'current input recounted'
            return
        }
        if ($case -eq 'blank'){
            Assert-Case ($row.接下去.提交.原话 -ceq $four[0].Text) 'default page skipped a complete turn'
            return
        }
        Assert-Case ($row.收到.原话 -ceq $one[0].Text -and $row.我的答话.原话 -ceq $one[1].Text) 'anchor lost'
        if ($case -in 'hole','hidden'){
            Assert-Case (!$row.接下去 -and !$page.Json.Contains($two[1].Text) -and !$page.Json.Contains($three[0].Text)) 'skipped gap'
            return
        }
        Assert-Case ($row.接下去.提交.原话 -ceq $two[0].Text) 'lost next submission'
        if ($case -eq 'cap'){
            Assert-Case (!$row.此前 -and !$row.接下去.我的答话) 'cap failed to protect following input'
            return
        }
        if($case -ne 'small'){
            Assert-Case ($row.此前.提交.原话 -ceq $pre[0].Text -and $row.此前.我的答话.原话 -ceq $pre[1].Text) 'previous turn lost'
        }
        Assert-Case ($row.接下去.位置.Contains('换场') -eq ($case -ne 'same') -and $row.接下去.我的答话.原话 -ceq $two[1].Text) 'false boundary'
        switch ($case) {
            'omitted' {Assert-Case ($null -eq (Get-Read $row.my_replies_ref '留言本')) 'omitted handle usable'}
            'trail' {
                $out=Read-Page $row.my_trail_ref '' my_trail
                Assert-Case (!$page.Json.Contains('习惯的礼节') -and $out.Json.Contains('习惯的礼节')) 'did not keep opinions optional'
            }
            'stale' {
                Set-ReadingArchive $two[0] 'changed'
                Assert-Case (!(Test-Current $page)) 'kept changed event'
            }
            'revoke' {
                Set-ReadingBoundary ('限制提及：'+$pre[1].Text)
                Assert-Case (!(Test-Current $page)) 'restricted previous survives'
            }
            'scope' {
                $first=$request
                $request=New-SequenceOwner
                try {Assert-Case ($null -eq (Get-Read $row.my_replies_ref '留言本')) 'wrong request'}
                finally {$request.Dispose();$request=$first}
            }
            'quiet' {Assert-Case ((Get-BridgeProperty (Get-BridgeProperty $page LogicalMessage) ProgramRead) -and !(Get-BridgeProperty $request CanTakeAgain)) 'granted a retake'}
            {$_ -in 'small','overlap','compare','sameOrigin'} {
                $cue=if ($case -eq 'overlap') {'车钥匙'} elseif ($case -eq 'sameOrigin') {'手套'} else {'店长 意见'}
                $paired=Read-Page $row.my_replies_ref $cue
                $book=$paired.Json|ConvertFrom-Json
                if ($case -eq 'compare'){
                    Assert-Case ($book.来回.Count -eq 2 -and $book.来回[1].接下去.提交.原话 -ceq $four[0].Text) 'lost second result'
                    Assert-Case (!$book.来回[0].my_replies_ref -and !$paired.Json.Contains($pre[0].Text)) 'dropped budget'
                    Set-ReadingBoundary ('限制提及：'+$four[0].Text)
                    Assert-Case (!(Test-Current $paired) -and (Test-Current $page)) 'incomplete or overbroad withdrawal'
                }else{
                    Assert-Case ($book.来回.Count -eq 1 -and $book.来回[0].接下去.提交.原话 -ceq $two[0].Text) 'duplicate or cutoff'
                }
            }
        }
    } finally { $request.Dispose() }
}
$base=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run=Join-Path $base ('sides-'+[guid]::NewGuid().ToString('N'))
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$null=New-Item -ItemType Directory -Path $run
try{
    $env:LILITH_BRIDGE_DATA_DIR=$run
    if($ReferenceRoot){foreach($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll'){
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
    }}
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path $AssemblyPath).Path)
    $clientType=$assembly.GetType('LilithBridge.DeepSeekClient')
    $parse=$clientType.GetMethods($members)|Where-Object {$_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4}
    $derived=[Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    foreach($case in 'same','input','blank','live','missing','small','cap','overlap','sameOrigin','compare','scope','omitted','trail','stale','revoke','hidden','hole','quiet','disabled','turn-reword','turn-basic','turn-pin','turn-omitted','turn-only','turn-denied','turn-reset'){
        Test-Reading $case
        Write-Output "PASS sides $case"
    }
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^sides-[0-9a-f]{32}$'){
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}