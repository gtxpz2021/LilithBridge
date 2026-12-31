#requires -Version 7.2
# Synthetic. No provider or game. Run from a fresh process.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$read=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)
function Read-Relation([string]$json,[bool]$good=$true) {
    [object[]]$a=@($json.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
    Assert-Case ($read.Invoke($null,$a) -eq $good) "Unexpected parsing: $json"
    $a[2]
}
$base='{"b1":{"maybe":"雾散了。","from":["a","b"],'
foreach($link in 'compare','qualify','revises'){
    $short=Read-Relation ($base+'"'+$link+'":"z"}}')
    $full=Read-Relation ($base+'"relation":"'+$link+'","target":"z"}}')
    foreach($k in 'Nature','Text','Scope','Relation','Target','Conditions','Sources','About'){
        Assert-Case (((Get-BridgeProperty $full $k) -join '|') -ceq ((Get-BridgeProperty $short $k) -join '|')) "Changed $k"
    }
}
foreach($bad in @(
    '"target":"z"','"relation":"compare"','"relation":"settles","target":"z"',
    '"relation":"compare","target":""','"relation":"compare","target":null',
    '"relation":"compare","target":"x","target":"z"',
    '"relation":"qualify","target":"x","compare":"x"',
    '"relation":"qualify","target":"x","nature":"fact"',
    '"relation":"qualify","target":"x","inference":"a"',
    '"relation":"qualify","target":"x","about":[]',
    '"relation":"qualify","target":"x","v":3',
    '"relation":"compare","target":"z","copy":"w"','"nature":"question"'
)){ $null=Read-Relation ($base+$bad+'}}') $false }
$null=Read-Relation '{"b1":{"inference":"甲","nature":"question","from":["a"],"relation":"qualify","target":"z"}}' $false
$null=Read-Relation '{"b1":{"maybe":"甲","from":[],"relation":"qualify","target":"z"}}' $false
$old=$env:LILITH_BRIDGE_DATA_DIR
try {
    foreach($mode in 'ok','wrong_target','wrong_citation','revoked'){
        $root=Join-Path $ScratchRoot ('relation-'+[guid]::NewGuid().ToString('N'))
        $null=New-Item -ItemType Directory -Path $root
        $env:LILITH_BRIDGE_DATA_DIR=$root
        $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
        $config=New-BridgeObject BridgeConfig
        $config.DataDirectory=$root
        $config.B1ContinuityEnabled=$config.B1ReflectionEnabled=$true
        $config.SemanticRecallEnabled=$false
        $config.ReviewContextMode='on_demand'
        $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
        $null=Invoke-BridgeMethod ConfigStore Publish @($config)
        $memory=New-ReadingStore
        $before=New-ReadingExchange '旧码头的雾很大。' None '要不要等雾散了？'
        $seed=Save-ReadingSeed $before '他不想走旧码头，大概是怕雾。'
        $memory=New-ReadingStore
        $late='旧码头的雾很大，但我喜欢雾。只是不喜欢绕远路。'
        $later=New-ReadingExchange $late None '我猜错了。'
        $prep=Invoke-BridgeMethod $memory PrepareReflection @($later,1L)
        $step=Invoke-BridgeMethod $memory SelectB1Reflection @($config,$prep,'')
        Assert-Case (!!$step) 'No automatic selection'
        try {
            $page=(Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step))|ConvertFrom-Json
            $target=$page.target_source_ref
            $earlier=$page.prior_source_anchor.source_ref
            $now=$page.recent_utterances[0].source_ref
            Assert-Case ($target -and $earlier -and $now) 'Missing source identities'
            $note=@{maybe='原来他喜欢雾，犹豫的是绕路。';nature='inference';scope='说到旧码头时';conditions='还不清楚是否每次都一样'
                from=@($earlier,$now);relation='qualify';target=$target}
            if($mode -eq 'wrong_target'){$note.target=$now}
            if($mode -eq 'wrong_citation'){$note.from=@('outside-this-packet')}
            $a=Read-Relation (@{b1=$note}|ConvertTo-Json -Depth 6 -Compress)
            Assert-Case ((Get-BridgeProperty $a Nature) -ceq 'inference') 'Lost explicit nature'
            Assert-Case (Invoke-BridgeMethod $step Accept @($a,'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Did not stage'
            if($mode -eq 'revoked'){Set-ReadingBoundary '限制提及：旧码头'}
            $result=Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
            Assert-Case ((Get-BridgeProperty $result Saved) -eq ($mode -eq 'ok')) "Wrong authority $mode"
            if($mode -ne 'ok'){continue}
            $version=Get-BridgeProperty $result Version
        } finally { $step.Dispose();$prep.Dispose() }
        $memory=New-ReadingStore
        $doc=Invoke-BridgeMethod $memory ReadB1Storage @($true,$false)
        $entry=@($doc.Entries|Where-Object Version -CEQ $version)[0]
        Assert-Case ($entry.Target -ceq ('b1:'+$seed) -and $entry.Relation -ceq 'qualify' -and $entry.Nature -ceq 'inference') 'Wrong saved relation'
        $links=@(Invoke-BridgeMethod $memory ReadPersonalLinks @($later[0].EventId,'',$config,3))
        Assert-Case ($links.Count -eq 1 -and (Get-BridgeProperty $links[0] NoteVersion) -ceq $version) 'Missing after reopen'
    }
    Write-Output 'PASS relations: equivalent spellings, malformed forms, automatic selection, exact citations, withdrawal, reopen'
}finally{$env:LILITH_BRIDGE_DATA_DIR=$old}
