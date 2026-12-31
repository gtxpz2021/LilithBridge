#requires -Version 7.2
# Fresh synthetic conversations, no provider. Exercise the actual projected
# context, menu, slim argument parser, source snapshots and visible traversal.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ScratchRoot=[IO.Path]::GetTempPath(),
    [string]$ReferenceRoot='', [switch]$Baseline, [switch]$Formation, [switch]$BeforeFormation)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function New-ReadingOwner {
    $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $null=Invoke-BridgeMethod $owner SelectNativeCarrier
    $owner
}

function Get-OfferedAlias($turn) {
    $typed=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $typed.SetValue($turn.PSObject.BaseObject,0)
    $view=Invoke-BridgeMethod MemoryStore RenderExperienceBodyView @($typed,'lexical',$null,$null,$null,$false,$null,$false)
    $null=Invoke-BridgeMethod $request BindContextSourceBodies @($view)
    $request.GetType().GetProperty('B1HostFootprint',$members).GetValue($request).AddRange($typed)
    $dynamic=Invoke-BridgeMethod DeepSeekClient BuildDynamicContext @($view.Block)
    $empty=[array]::CreateInstance($assembly.GetType('LilithBridge.ProjectedHistoryTurn'),0)
    $material=Invoke-BridgeMethod DialogueMaterialEnvelope Build @($dynamic,$empty,$query,$null,$false,$false,$false,'','')
    $carrier=[Collections.Generic.Dictionary[string,object]]::new()
    $carrier['role']='user'; $carrier['content']=$material
    Set-BridgeProperty $request VisibleArchiveCarrier (New-BridgeObject VisibleArchiveCarrier @($carrier,$material,$null))
    $payload=[Collections.Generic.Dictionary[string,object]]::new()
    $payload['messages']=[object[]]@(@{role='system';content='fixture'},$carrier,@{role='user';content=$query})
    [object[]]$offer=@($request.PSObject.BaseObject,$null)
    $payload['tools']=$clientType.GetMethod('NativeToolDefinitions',$members).Invoke($null,$offer)
    $wire=Invoke-BridgeMethod DeepSeekClient SerializeVisibleArchivePayload @($config,$payload,$request,$offer[1],$null)
    $packet=$wire|ConvertFrom-Json -Depth 40
    $menu=$packet.tools|ConvertTo-Json -Depth 40 -Compress
    Assert-Case ($menu.Contains('my_trail') -and $menu.Contains('archive_search')) 'Trail not offered'
    Assert-Case ($Baseline -or $menu.Contains('history:')) 'No route in menu'
    Assert-Case ($packet.messages[1].content -cmatch '关联原话1=(#v[a-f0-9]{8})') 'Missing visible locator'
    $Matches[1]
}

function Get-Step([string]$ref,[string]$scope='my_trail',[string]$search='') {
    $json=@{scope=$scope;question='我那时怎么想，后面又发生了什么？';ref=$ref;query=$search}|ConvertTo-Json -Compress
    [object[]]$fields=@($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    if($parse.Invoke($null,$fields)){$fields[2]}
}
function Open-Step([string]$ref,[string]$search='') {
    $step=Get-Step $ref my_trail $search
    Assert-Case ($null -ne $step) 'Read rejected'
    Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$request,$step,$memory,$derived,$null,[Threading.CancellationToken]::None)
}
function Read-Around([string]$ref) {
    $read=Get-Step $ref archive_search
    Assert-Case ($read.Traversal.ShownOnly -and $read.Traversal.Scope -in 'before','after') 'Lost visible traversal'
    $client=New-BridgeObject DeepSeekClient @($null,$null)
    try {
        $page=Invoke-BridgeMethod $client ExecuteExperienceTraversal @($config,$request,$read,$memory,[Threading.CancellationToken]::None,$derived,$null)
        Assert-Case (Invoke-BridgeMethod $page.SourceSnapshot TryUse @([Func[bool]]{$true})) 'Traversal changed'
        $page.Json
    } finally { $client.Dispose() }
}
function Save-Change([string]$prior,$later,[string]$text,[string]$relation) {
    $target=New-BridgeObject B1Ref @('b1',$prior,'','history')
    $window=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$target,[Threading.CancellationToken]::None,$later,$null)
    Assert-Case ($null -ne $window) 'No reflection window'
    try {
        $offer=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($window)|ConvertFrom-Json
        $choice=@{maybe=$text;from=@($offer.recent_utterances[0].source_ref);scope='关于那一次';conditions='没有问过她'}
        $choice[$relation]=$offer.target_source_ref
        $raw=@{b1=$choice}|ConvertTo-Json -Depth 5 -Compress
        [object[]]$fields=@($raw.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        Assert-Case ($clientType.GetMethod('TryParseB1ReflectionPayload',$members).Invoke($null,$fields)) 'Parse failed'
        Assert-Case (Invoke-BridgeMethod $window Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Choice rejected'
        $saved=Invoke-BridgeMethod $memory CommitB1Reconsideration @($window)
        Assert-Case ($saved.Outcome -ceq 'retained') "Not saved $($saved.Outcome)"
        $saved.Version
    } finally { $window.Dispose() }
}
function Initialize-Reading {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failed'
    $cfg=New-BridgeObject BridgeConfig
    $cfg.DataDirectory=$root
    $cfg.SemanticRecallEnabled=$false
    $cfg.EmbodiedRoomEnabled=$false
    $cfg.EmbodiedCodeEnabled=$false
    $cfg.TraceEnabled=$false
    $cfg.B1ContinuityEnabled=$true
    $cfg.B1ReflectionEnabled=$true
    $cfg.EmbodiedVerbsEnabled=$true
    $cfg.ReviewContextMode='on_demand'
    $cfg.ReviewContextSlimSchema=$true
    $cfg.ReviewMaxRecords=6
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($cfg)
    $null=Invoke-BridgeMethod ConfigStore Publish @($cfg)
    $cfg
}
function Test-TrailHistory([string]$case) {
    $root=(New-Item -ItemType Directory -Path "$run/$case").FullName
    $config=Initialize-Reading
    $memory=New-ReadingStore
    $query='那晚的事你还记得吗？'
    $prior=New-ReadingExchange '替我把底下那张纸压住。' None '拿镇纸了。'
    $old=New-ReadingExchange '我给你留了白边。' None '是怕我画出框吗？'
    $idea='我猜留白是怕我越界。'
    $seed=Save-ReadingSeed $old $idea
    $actual=New-ReadingExchange '借一枝铅笔。' None '我先在边上按个手印。'
    $memory=New-ReadingStore
    $repeat=New-ReadingExchange $old[0].Text None '这一张留给你的猫。'
    $later=New-ReadingExchange '那一圈是想让你写批注。' None '那我得挑支红笔。'
    $nextIdea='我想也许是邀请我一起作画。'
    $relation=if($case -in 'compare','qualify'){$case}else{'revises'}
    $next=Save-Change $seed $later $nextIdea $relation
    $memory=New-ReadingStore
    $current=New-ReadingInput $query None
    $request=New-ReadingOwner
    $late=''
    try {
        $alias=Get-OfferedAlias $old[0]
        $ref='history:'+$alias
        if($relation -ceq 'revises'){
            Assert-Case ((Open-Step $alias).Json.Contains('no_matching_retained_trail')) 'Current-only route changed'
            Assert-Case ((Open-Step ('b1:'+$seed)).Json.Contains('no_matching_retained_trail')) 'Old version promoted'
        }
        if($Baseline){
            Assert-Case ($null -eq (Get-Step $ref)) 'Unexpected history support'
            Assert-Case ((Open-Step '' $idea).Json -notmatch '#v[a-f0-9]{8}') 'Unexpected follow-up alias'
            return
        }
        if($case -eq 'query'){
            $outcome=Open-Step '' $idea
            Assert-Case (!$outcome.Json.Contains($actual[0].Text) -and $outcome.Json -cmatch '#v[a-f0-9]{8}') 'No independent place'
            $ref=$Matches[0]
        }else{
            $outcome=Open-Step $ref
            $page=$outcome.Json|ConvertFrom-Json
            Assert-Case ($page.status -ceq 'ok' -and $page.留下的想法.Count -eq 2) 'No two exact ideas'
            Assert-Case ($page.留下的想法[0].想法 -ceq $idea -and $page.留下的想法[1].想法 -ceq $nextIdea) 'Wrong progression'
            $label=@{compare='对照';qualify='补条件';revises='修订'}[$relation]
            Assert-Case ($page.留下的想法[1].关联 -ceq ($label+' b1:'+$seed)) 'Relation lost'
            Assert-Case ($page.留下的想法[0].所查发言列于来源 -and !$page.留下的想法[1].所查发言列于来源) 'Inherited quotation'
            if($relation -ceq 'revises'){
                Assert-Case ($page.留下的想法[0].用途 -ceq '历史版本' -and $page.留下的想法[1].版次 -eq 2) 'Edition status lost'
            }
            Assert-Case (!$outcome.Json.Contains($actual[0].Text) -and !$outcome.Json.Contains($repeat[1].Text)) 'Neighbours attached'
            $ref=($page.当时的提交|Where-Object 文字 -CEQ $old[0].Text).archive_search_ref
        }
        Assert-Case ($null -eq (Get-Step ('after:'+$ref) archive_search)) 'Unpublished alias usable'
        Assert-Case (Invoke-BridgeMethod $outcome.SourceSnapshot TryUse @([Func[bool]]{$true})) 'Read not valid'
        if($case -eq 'omitted'){
            Set-BridgeProperty $outcome InspectionBodiesOmitted $true
            $null=Invoke-BridgeMethod $request RegisterReviewOutcome @($outcome,[Action]{})
            Assert-Case ($null -eq (Get-Step ('after:'+$ref) archive_search)) 'Cut page acquired a locator'
            return
        }
        Assert-Case (Invoke-BridgeMethod $request RegisterReviewOutcome @($outcome,[Action]{})) 'No registration'
        switch ($case) {
          'before' {
            $real=Read-Around ('before:'+$ref)
            Assert-Case ($real.Contains($prior[0].Text) -and !$real.Contains($actual[0].Text)) 'Wrong preceding exchange'
          }
          {$_ -in 'query','revises'} {
            $real=Read-Around ('after:'+$ref)
            Assert-Case ($real.Contains($actual[0].Text) -and $real.Contains($actual[1].Text) -and !$real.Contains($repeat[1].Text) -and !$real.Contains($nextIdea) -and !$real.Contains($idea)) 'Wrong later scene'
          }
          'reverse' {
            $again=Open-Step ('history:b1:'+$next)
            Assert-Case ($again.Json.Contains($idea) -and $again.Json.Contains($old[0].Text)) 'Cannot go back from revision'
            Assert-Case ($null -eq (Get-Step ('history:'+$alias) my_trail '换个题')) 'Query mixed with reference'
            $original=$request
            $request=New-ReadingOwner
            try {Assert-Case ($null -eq (Get-Step ('history:'+$alias))) 'Cross-request locator'} finally {$request.Dispose();$request=$original}
          }
          'suppress' {Set-ReadingBoundary ('收起判断：b1:'+$next)}
          'withdraw' {Set-ReadingBoundary ('撤回判断：b1:'+$seed)}
          'restricted' {Set-ReadingBoundary ('限制提及：'+$old[0].Text)}
          'stale' {$newest=Save-Change $next $later '还可能是画外面才有意思。' revises}
          'cap' {
            $config.ReviewMaxRecords=1
            $single=Open-Step ('history:b1:'+$seed)
            Assert-Case (($single.Json|ConvertFrom-Json).留下的想法.Count -eq 1 -and !$single.Json.Contains($old[0].Text)) 'Exceeded cap'
          }
        }
        if($case -in 'withdraw','suppress'){
            $lost=if($case -ceq 'withdraw'){$seed}else{$next}
            Assert-Case ((Open-Step ('history:b1:'+$lost)).Json.Contains('no_matching_retained_trail')) 'Managed note reopened'
        }
        if($case -in 'withdraw','restricted','stale','cap','suppress'){
            Assert-Case (!(Invoke-BridgeMethod $outcome.SourceSnapshot TryUse @([Func[bool]]{$true}))) "Stale result $case"
        }
    }finally{$request.Dispose()}
}
$base=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run=Join-Path $base ('trail-history-'+[guid]::NewGuid().ToString('N'))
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
    if ($Formation -or $BeforeFormation) {
        . "$PSScriptRoot/TrailFormationCases.ps1"
        return
    }
    $cases=if($Baseline){'baseline'}else{'revises','before','query','reverse','compare','qualify','restricted','withdraw','stale','cap','omitted','suppress'}
    foreach($case in $cases){Test-TrailHistory $case;Write-Output "PASS history $case"}
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $run).Path
    if([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^trail-history-[0-9a-f]{32}$'){
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
