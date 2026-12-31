#requires -Version 7.2
# Fresh data, synthetic words/choices. No Unity, providers or user archive.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)

function Submit-Reading($step,$note) {
    $json=@{b1=$note}|ConvertTo-Json -Compress -Depth 6
    [object[]]$fields=@($json.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
    Assert-Case ($parser.Invoke($null,$fields)) "Parser failed in $case"
    Assert-Case (Invoke-BridgeMethod $step Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Staging failed'
    Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
}
function Open-Reading($version) {
    $target=New-BridgeObject B1Ref @('b1',$version,'','history')
    $step=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$target,
        [Threading.CancellationToken]::None,$later,$null)
    Assert-Case (!!$step) "No packet for $case"
    $step
}
function Page($step) {
    Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)|ConvertFrom-Json
}
function Test-AnotherPass($version,$action) {
    $step=Open-Reading $version
    try{
        $page=Page $step
        $old=$page.target_source_ref
        $pair=@($old,$page.prior_source_anchor.source_ref)
        $note=@{maybe='也许有人把围巾落在那里了。';from=$pair}
        if($action -eq 'revises'){
            $note=@{maybe='他说这回只是去取围巾。';from=@($old,$page.recent_utterances[0].source_ref);revises=$old}
        }
        if($action -eq 'settles'){$note=@{settles=$old;why='暂时想不到更多。'}}
        Submit-Reading $step $note
    } finally {$step.Dispose()}
}
function Test-Scenario([string]$case) {
    $root=Join-Path $ScratchRoot ('same-event-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.B1ContinuityEnabled=$config.B1ReflectionEnabled=$true
    $config.SemanticRecallEnabled=$false
    $config.ReviewContextMode='on_demand'
    $config.EmbodiedVerbsEnabled=$true
    $config.ReviewMaxRecords=6
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $text=if($case -eq 'reported'){'林姐说：老车站的灯还亮着。'}else{'老车站的灯还亮着。'}
    $kind=if($case -in 'Clicked','Unknown','Attachment'){$case}else{'None'}
    $before=New-ReadingExchange $text $kind '我也看见那盏灯了。'
    if($case -eq 'ownReply'){
        $owner=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),
            $null,[Threading.CancellationToken]::None,$before,$null)
        try{
            $body=Page $owner
            $mine=@{maybe='我那时把路灯看成了值班室的灯。';from=@($body.recent_utterances[1].source_ref)}
            $seed=(Submit-Reading $owner $mine).Version
        }finally{$owner.Dispose()}
    }else{$seed=Save-ReadingSeed $before '也许老车站还有末班车。'}
    $memory=New-ReadingStore
    $late='我去老车站取围巾。'
    $later=New-ReadingExchange $late None '取到了吗？'
    $step=Open-Reading $seed
    try{
        $page=Page $step
        $old=$page.target_source_ref
        $word=$page.prior_source_anchor.source_ref
        $now=$page.recent_utterances[0].source_ref
        Assert-Case ($word -and $old -and $now) 'No anchor in synthetic packet'
        $note=@{maybe='也许是值班室忘了关灯。';from=@($word,$old);scope='那天晚上';conditions='还没问过'}
        switch($case){
          'reverse' {$note.from=@($old,$word)}
          'claimOnly' {$note.from=@($old)}
          'wordOnly' {$note.from=@($word)}
          'wrong' {$note.from=@($word,'not-in-this-packet')}
          'inference' {$note.Remove('maybe');$note.inference='那天有人值班。'}
          'question' {$note.Remove('maybe');$note.question='那天有人值班吗？';$note.from=@($word)}
          'recent' {$note.from=@($now)}
          'qualify' {$note.qualify=$old}
          'restricted' {Set-ReadingBoundary '限制提及：老车站'}
          'none' {$note=$null}
        }
        $result=Submit-Reading $step $note
    } finally {$step.Dispose()}
    $memory=New-ReadingStore
    $doc=Invoke-BridgeMethod $memory ReadB1Storage @($true,$false)
    if($case -in 'ownReply','claimOnly','wordOnly','wrong','inference','reported','Clicked','Attachment','restricted','none'){
        Assert-Case (!$result.Saved -or ($case -eq 'none' -and $result.Outcome -ceq 'no_retention')) "Unexpected write in $case"
        Assert-Case ($doc.Entries.Count -eq 1) "Changed records in $case"
        return
    }
    Assert-Case ($result.Outcome -ceq 'retained') "No result in $case"
    if($case -in 'qualify','recent','question'){return}
    $entry=$doc.Entries[-1]
    $v=$entry.Version
    Assert-Case ($entry.Nature -ceq 'hypothesis' -and $entry.Relation -ceq '' -and $entry.Target -ceq '' -and
        $entry.Text -ceq $note.maybe -and $entry.Scope -ceq $note.scope -and $entry.Conditions -ceq $note.conditions -and
        $entry.AnchorStatus -ceq 'unbound_limited' -and $entry.ObjectAnchors.Count -eq 0 -and
        $entry.Sources.Count -eq 2 -and $doc.Current.Count -eq 2) 'Transformed intent or target'
    $null=Invoke-BridgeMethod $memory BeginB1Read @($false)
    $origins=Invoke-BridgeMethod $memory B1Origins @($doc,$entry)
    Assert-Case ($origins -ceq ('u'+$before[0].EventId)) 'Secondary citation multiplied evidence'
    $request=New-BridgeObject DialogueRequest @($config,'current',$null,'原来说过什么？',$null,'dialogue',$true)
    try{
        Set-BridgeProperty $request ReviewStore $memory
        Set-BridgeProperty $request ReviewDataRoot $root
        Set-BridgeProperty $request ReviewConfigRoot $root
        Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        $catalog=Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
        $unit=Invoke-BridgeMethod $catalog FindByEvent @($before[0].EventId)
        $key=Invoke-BridgeMethod $request RegisterVisibleArchiveUnit @($unit,$null)
        $trail=Invoke-BridgeMethod $memory ReadCitationTrail @($request,$key)
        $shown=Get-BridgeProperty $trail Json|ConvertFrom-Json
        $use=[Func[bool]]{$true}
        Assert-Case ($shown.原话.Count -eq 1 -and $shown.直接引用.Count -eq 2 -and
            $shown.直接引用.我的想法 -ccontains $note.maybe -and
            (Invoke-BridgeMethod $memory TryUseThoughtTrail @($trail,'',$config,$use))) 'Wrong trail'
        if($case -in 'revoke','correct'){
            if($case -eq 'revoke'){Set-ReadingBoundary ('撤回判断：b1:'+$seed)}
            else{Set-ReadingBoundary '更正原话：“老车站的灯还亮着。”→“我说的是新站。”' source_corrected}
            Assert-Case (!(Invoke-BridgeMethod $memory TryUseThoughtTrail @($trail,'',$config,$use))) 'Stale page'
            Assert-Case (!(Invoke-BridgeMethod $memory ReadCitationTrail @($request,('b1:'+$v)))) 'Stale independent hypothesis'
        }
        if($case -in 'settle','revise'){
            foreach($id in @($seed,$v)){
                $again=Test-AnotherPass $id 'repeat'
                Assert-Case (!$again.Saved) 'Grew another hypothesis from same event'
            }
            if($case -eq 'settle'){
                $closed=Test-AnotherPass $v 'settles'
                Assert-Case ($closed.Outcome -ceq 'settled') 'Could not set it aside'
            }else{
                $revised=Test-AnotherPass $v 'revises'
                Assert-Case ($revised.Outcome -ceq 'retained') 'New source could not change hypothesis'
            }
            $memory=New-ReadingStore
            $final=Invoke-BridgeMethod $memory ReadB1Storage @($true,$false)
            Assert-Case ($final.Current[$doc.Entries[0].LogicalId] -ceq $seed) 'Replaced unrelated head'
            if($case -eq 'revise'){
                $null=Invoke-BridgeMethod $memory BeginB1Read @($false)
                $roots=(Invoke-BridgeMethod $memory B1Origins @($final,$final.Entries[-1])).Split([char]31)
                Assert-Case ($final.Current[$entry.LogicalId] -ceq $revised.Version -and $roots.Count -eq 2 -and
                    $roots -ccontains ('u'+$later[0].EventId)) 'Wrong roots after revision'
            }
            $again=Test-AnotherPass $seed 'repeat'
            Assert-Case (!$again.Saved) 'Same old sources resurrected a former reading'
        }
    }finally{$request.Dispose()}
}
$previous=$env:LILITH_BRIDGE_DATA_DIR
try {
    foreach($case in 'reverse','Unknown','settle','revise','revoke','correct','ownReply','claimOnly','wordOnly','wrong','inference','reported','Clicked','Attachment','restricted','none','question','recent','qualify'){
        Test-Scenario $case
        "PASS $case"
    }
}finally{$env:LILITH_BRIDGE_DATA_DIR=$previous}
