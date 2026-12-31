#requires -Version 7.2
# Synthetic records and responses only. No game, service or vector worker.
# -Baseline reproduces the missing-spark failure on B7EEE9AD.
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [switch] $Baseline,
    [string] $ReportPath,
    [switch] $PrepareChild
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$dll=(Resolve-Path -LiteralPath $AssemblyPath).Path
$base=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run=Join-Path $base ('test-spark-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
$initial=$env:LILITH_BRIDGE_DATA_DIR

function New-ExampleResult ($prep,$oldTurn,[string] $query) {
    $id=Get-BridgeProperty $prep Id
    $session=Get-BridgeProperty $prep SessionId
    $qid=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $candidates=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),0)
    $domains=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'All')
    $result=New-BridgeObject SemanticRecallResult @($id,$qid,$revision,'probe:1',$candidates,'',$true,$root,$session,$domains,0L,0L,1L)
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($oldTurn.Text)
    $spark=New-BridgeObject SemanticGeometrySpark @($oldTurn.EventId,$hash,1.0,1.0,'',0.0,'')
    $sparks=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticGeometrySpark'),1)
    $sparks.SetValue($spark.PSObject.BaseObject,0)
    Set-BridgeProperty $result BridgeSparks $sparks
    $result
}


function New-SparkConfig {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Root mismatch'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.EmbodiedRoomEnabled=$false
    $config.EmbodiedCodeEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.B1ContinuityEnabled=$true
    $config.B1ReflectionEnabled=$true
    $config.NoteSupplementEnabled=$true
    $config.ReviewContextMode='on_demand'
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)

    $config
}

function Invoke-SparkRecovery([string] $name, [string] $expected, [string] $material, [bool] $cite) {
    $state=Invoke-BridgeMethod $memory ReadB1ReflectionJournal
    $work=$state.Work
    Assert-Case ($null -ne $work) "Missing work in $name"
    $items=@(Invoke-BridgeMethod $memory B1ReflectionRecoveryWindow @($work))
    $window=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$items.Count)
    for($i=0;$i -lt $items.Count;$i++){ $window.SetValue($items[$i].PSObject.BaseObject,$i) }
    $next=Invoke-BridgeMethod $memory PrepareReflection @($window,2L)
    $recovered=$null
    try {
        if ($next) { $recovered=Invoke-BridgeMethod $memory RecaptureB1Reflection @($config,$next,$work) }
        if ($expected -eq 'invalidated') {
            Assert-Case ($null -eq $recovered) "Unexpected recovery in $name"
            # As in TryQueueB1Reflection, interrupted dispatch and revocation
            # terminate without treating either as the model choosing null.
            if (!$work.Accepted -or (Invoke-BridgeMethod $memory B1ReflectionWasInvalidated @($work.OperationId))) {
                $result=if ($work.Accepted) {'invalidated_prior_owner'} else {'interrupted_without_accepted_response'}
                $null=Invoke-BridgeMethod $memory EndB1ReflectionWork @($work.OperationId,$result)
            } else {
                $reason=if ($next) {'source'} else {'opportunity'}
                $null=Invoke-BridgeMethod $memory InvalidateB1Reflection @($work.OperationId,$reason,$root)
                $result='invalidated_'+$reason
            }
        } else {
            Assert-Case ($null -ne $recovered) "Lost work in $name"
            Assert-Case ((Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($recovered)) -ceq $material) "Resumed different material in $name"
            Assert-Case (Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($recovered)) "Source not current in $name"
            $applied=Invoke-BridgeMethod $memory ApplyB1ReflectionAccepted @($recovered,$work,$next)
            $result=Get-BridgeProperty $applied Outcome
            Assert-Case ((Get-BridgeProperty $applied Saved) -and $result -ceq $expected) "Expected $expected, got $result in $name"
            Assert-Case (Invoke-BridgeMethod $memory EndB1ReflectionWork @($work.OperationId,$result)) 'Journal close failed'
        }
        $final=Invoke-BridgeMethod $memory ReadB1ReflectionJournal
        Assert-Case ($null -eq $final.Work -and $final.NormalTurnDue -and $final.LastOutcome -ceq $result) 'Journal did not close'
        Assert-Case (!(Invoke-BridgeMethod $memory B1ReflectionMaySelect @((New-BridgeObject ReflectionWindowCursor)))) 'Unexpected repeat opportunity'
        $doc=Invoke-BridgeMethod $memory ReadB1Storage @($false,$false)
        $count=if($recovered){1}else{0}
        if ($work.Accepted) {
            $matching=@($doc.Receipts | Where-Object AttemptId -CEQ $work.Accepted.AttemptId)
            Assert-Case ($matching.Count -eq $count) "Wrong number of receipts in $name"
            $entries=@($doc.Entries | Where-Object AttemptId -CEQ $work.Accepted.AttemptId)
            Assert-Case ($entries.Count -eq $count) "Wrong number of notes in $name"
            if ($count -and !$Baseline -and $work.Spark) {
                Assert-Case ((@($entries[0].Sources | Where-Object Version -CEQ $work.Spark.Version).Count -eq 1) -eq $cite) 'Citation changed'
            }
        }
        [ordered]@{name=$name;spark=($null -ne ($material | ConvertFrom-Json).latent_spark_candidate);
            cited=$cite;recaptured=($null -ne $recovered);outcome=$result}
    } finally {
        if($recovered){$recovered.Dispose()}
        if($next){$next.Dispose()}
    }
}

function Invoke-SparkCase([string] $name,[string] $mode='cached',[switch] $UserOnly,[switch] $SameSession,
    [switch] $Cite,[switch] $Cold,[switch] $Target,[switch] $Duplicate,[switch] $Reject) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $config=New-SparkConfig
    $memory=New-ReadingStore
    $inputText='台阶上的蒲公英长得很快。'
    $oldText=if($duplicate){$inputText}else{'上个月我在湖边找到了一个玻璃瓶。'}
    $old=New-ReadingExchange $oldText None '瓶子里有纸条吗？'
    # Queue an explicit boundary before capture, apply it afterwards without
    # changing the input stamp. Only the permission check can stop this row.
    if($name -eq 'permission'){ $limit=New-ReadingInput '限制提及：玻璃瓶' None }
    if($name -eq 'other-id'){ $other=New-ReadingExchange $oldText None '第二个瓶子。' }
    if($target){
        $prior=New-ReadingExchange '我记得那座旧楼的台阶上也有蒲公英。' None '我听见了。'
        $null=Save-ReadingSeed $prior '台阶上的蒲公英是被谁带到这里来的？'
    }
    if(!$SameSession){$memory=New-ReadingStore}
    $latest=New-ReadingExchange $inputText None '它也在找下一片泥土。'
    $spark=if($name -eq 'assistant'){$old[1]}else{$old[0]}
    $window=$latest
    if($userOnly){
        $window=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
        $window.SetValue($latest[0],0)
    }
    $prep=Invoke-BridgeMethod $memory PrepareReflection @($window,1L)
    $query=Get-BridgeProperty $prep Query
    if($mode -eq 'prepared'){
        $sem=New-ExampleResult $prep $old[0] $query
        Assert-Case (Invoke-BridgeMethod $prep Accept @($sem,'probe')) 'Synthetic result not accepted'
    }
    if($mode -eq 'cached'){
        $sem=New-ExampleResult $prep $spark $latest[0].Text
        $method=$memory.GetType().GetMethods($members) | Where-Object {$_.Name -eq 'CaptureB1View' -and $_.GetParameters()[0].ParameterType -eq [string]}
        $purpose=[Enum]::Parse($assembly.GetType('LilithBridge.B1ReadQueryPurpose'),'HistoricalQuery')
        $null=$method.Invoke($memory,@('fixture',$latest[0].EventId,$sem.PSObject.BaseObject,$latest[0].Text,$window,$false,$config.PSObject.BaseObject,$true,$purpose,$null,$null,$false))
        Assert-Case ($null -ne $memory.GetType().GetField('_lastDialogueSemanticRecall',$members).GetValue($memory)) 'Dialogue projection did not cache'
    }
    $step=Invoke-BridgeMethod $memory SelectB1Reflection @($config,$prep,'')
    Assert-Case ($null -ne $step) "No selection $name"

    try {
        if($name -like 'paper-*'){
            $papers=New-BridgeObject PaperTraceStore @($root)
            $note=Invoke-BridgeMethod $papers RecordDelivered @('橡树下的蓝花。','','reply',$null,'','',$null)
            $null=Invoke-BridgeMethod $step OfferPaperForRevision @($note)
        }
        $material=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)
        $body=$material | ConvertFrom-Json
        if($name -like 'paper-*'){Assert-Case ($body.unopened_paper.text -ceq $note.Text) 'Paper not offered'}
        $present=$null -ne $body.latent_spark_candidate
        if($present){Assert-Case ($body.latent_spark_candidate.text -ceq $spark.Text) 'Unexpected spark'}
        $cursor=New-BridgeObject ReflectionWindowCursor
        Assert-Case (Invoke-BridgeMethod $memory BeginB1ReflectionWork @($prep,$step,$cursor)) 'Journal start failed'
        $operation=Get-BridgeProperty $prep Id
        $work=(Invoke-BridgeMethod $memory ReadB1ReflectionJournal).Work
        $from=@($body.recent_utterances[0].source_ref)
        if($Cite){ Assert-Case $present 'No spark to cite'; $from+=$body.latent_spark_candidate.source_ref }
        $raw=@{b1=@{maybe='她在意离开原处的东西吗？';from=$from}} | ConvertTo-Json -Depth 5 -Compress
        [object[]] $fields=@($raw.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)
        Assert-Case ($parser.Invoke($null,$fields)) 'Parsing failed'
        $accepted=New-BridgeObject B1ReflectionAccepted @($operation,[guid]::NewGuid().ToString('N'),1,'accepted',$raw,$fields[2],$true,$work.ControlGeneration,'',$false,$null)
        if($name -ne 'no-response'){
            Assert-Case (Invoke-BridgeMethod $memory SaveB1ReflectionAccepted @($operation,$accepted)) 'Accepted response not saved'
        }
        $work=(Invoke-BridgeMethod $memory ReadB1ReflectionJournal).Work
        Assert-Case (($work.Target.Version.Length -gt 0) -eq [bool]$Target) "Wrong target in $name"
        if(!$Baseline){
            Assert-Case ($work.MaterialHash.Length -eq 64 -and ($null -ne $work.Spark) -eq $present) 'Recovery fields missing'
            if($present){
                Assert-Case ($work.Spark.Version -ceq $spark.EventId -and $work.Spark.Kind -ceq 'utterance' -and
                    $work.Spark.Sha256 -ceq (Invoke-BridgeMethod MemoryStore B1Hash @($spark.Text)) -and
                    $work.PermissionIds -ccontains $spark.EventId) 'Recovery source missing'
            }
            $stored=$work | ConvertTo-Json -Depth 12
            Assert-Case (!$stored.Contains($spark.Text) -and !$stored.Contains($inputText) -and !$stored.Contains('橡树下')) 'Source body in journal'
        }
        if($PrepareChild){ return [ordered]@{run=$run;material=$material} }
        if($name -eq 'replay'){
            $saved=Invoke-BridgeMethod $memory ApplyB1ReflectionAccepted @($step,$work,$prep)
            Assert-Case ((Get-BridgeProperty $saved Outcome) -ceq 'retained') 'Initial commit failed'
        }
    } finally { $step.Dispose();$prep.Dispose() }
    switch($name) {
        'permission' {
            $receipt=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($limit)
            Assert-Case ($receipt -and (Get-BridgeProperty $receipt Succeeded)) 'Boundary failed'
            Assert-Case ((Invoke-BridgeMethod $memory B1ReflectionInputStamp) -ceq $work.InputStamp) 'Boundary changed stamp'
        }
        'mode-cycle' {
            $config.B1ReflectionEnabled=$false
            $null=Invoke-BridgeMethod ConfigStore Publish @($config)
            $config.B1ReflectionEnabled=$true
            $null=Invoke-BridgeMethod ConfigStore Publish @($config)
            Assert-Case (Invoke-BridgeMethod $memory B1ReflectionWasInvalidated @($operation)) 'No revocation marker'
        }
        'new-input' { $null=New-ReadingInput '还有一句。' None }
        'changed' {
            $path=Join-Path $root ('sessions/experiences-v1/session-'+$spark.SessionId+'.jsonl')
            $lines=[IO.File]::ReadAllLines($path)
            $row=[Text.Json.Nodes.JsonNode]::Parse($lines[0])
            Assert-Case ($row['EventId'].ToString() -ceq $spark.EventId) 'Wrong row'
            $row['Text']=[Text.Json.Nodes.JsonValue]::Create('换过的原话。')
            $lines[0]=$row.ToJsonString()
            [IO.File]::WriteAllLines($path,$lines)
        }
        'paper-read' { Assert-Case ((Invoke-BridgeMethod $papers MarkAllUnreadAsRead @([DateTimeOffset]::UtcNow)) -eq 1) 'Paper not read' }
        'paper-newer' { $null=Invoke-BridgeMethod $papers RecordDelivered @('另一张纸。','','reply',$null,'','',$null) }
        'paper-disabled' { $config.NoteSupplementEnabled=$false }
        'bad-operation' { $work.OperationId=[guid]::NewGuid().ToString('N') }
        'bad-digest' { $work.MaterialHash='F'*64 }
        'bad-sha' { $work.Spark.Sha256='F'*64 }
        'bad-kind' { $work.Spark.Kind='message' }
        'bad-permissions' { $work.PermissionIds=[string[]]@($work.WindowIds) }
        'bad-window' { [array]::Reverse($work.WindowIds) }
        'other-id' { $work.Spark.Version=$other[0].EventId }
        'no-id' { $work.Spark=$null }
        'no-digest' { Set-BridgeProperty $work MaterialHash $null }
        {$_ -like 'legacy-*'} { Set-BridgeProperty $work MaterialHash $null; $work.Spark=$null }
    }
    if($name -like 'bad-*' -or $name -like 'legacy-*' -or $name -in 'no-id','no-digest','other-id'){
        $state=Invoke-BridgeMethod $memory ReadB1ReflectionJournal
        $state.Work=$work
        Assert-Case (Invoke-BridgeMethod $memory WriteB1ReflectionJournal @($state)) 'Fixture write failed'
    }
    if($Cold){$memory=New-ReadingStore}
    $expected=if($Reject -or ($Baseline -and $present)){'invalidated'}elseif($name -eq 'replay'){'already_committed_retained'}else{'retained'}
    Invoke-SparkRecovery $name $expected $material $Cite
}

try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom($dll)
    if($PrepareChild){
        Invoke-SparkCase 'process' -Target -Cite | ConvertTo-Json -Depth 4 -Compress
        return
    }
    $cases=@(
        Invoke-SparkCase 'baseline' none
        Invoke-SparkCase 'joint-query' prepared
        Invoke-SparkCase 'user-query' prepared -UserOnly -Cite
        Invoke-SparkCase 'cached-uncited'
        Invoke-SparkCase 'cached-cited' -Cite
        Invoke-SparkCase 'same-session' -SameSession -Cite
        Invoke-SparkCase 'reopen-control' none -Cold -Target
        Invoke-SparkCase 'reopen-target' -Cite -Cold -Target
        Invoke-SparkCase 'reopen-formation' -Cite -Cold
        Invoke-SparkCase 'same-text' -Cold -Duplicate
        Invoke-SparkCase 'invalidate-target' -Cite -Cold -Target
        Invoke-SparkCase 'invalidate-uncited' -Cold
    )
    Assert-Case ($cases.Count -eq 12 -and @($cases | Where-Object {$_.spark}).Count -eq 9) 'Unexpected count'
    if(!$Baseline){
        $cases+=@(
            foreach ($name in 'assistant','paper-newer','replay'){ Invoke-SparkCase $name -Cold -Cite }
            Invoke-SparkCase 'legacy-window' none -Cold -Target
            foreach ($name in 'permission','mode-cycle','new-input','changed','no-response','paper-read','paper-disabled',
                  'bad-operation','bad-digest','bad-sha','bad-kind','bad-permissions','bad-window','other-id','no-id','no-digest','legacy-spark'){
                Invoke-SparkCase $name -Cold -Reject
            }
        )
        # The writer exits with an accepted journal and no live owner to fall back to.
        $child=& (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File $PSCommandPath -AssemblyPath $dll -ScratchRoot $run -PrepareChild
        Assert-Case ($LASTEXITCODE -eq 0) 'Child process failed'
        $fixture=($child | ConvertFrom-Json)
        Assert-Case ([IO.Path]::GetDirectoryName($fixture.run) -ceq $run) 'Child escaped test root'
        $root=Join-Path $fixture.run 'process'
        $config=New-SparkConfig
        $memory=New-ReadingStore
        $cases+=Invoke-SparkRecovery 'process' 'retained' $fixture.material $true
    }
    $report=[ordered]@{sha256=(Get-FileHash -LiteralPath $dll).Hash;baseline=$Baseline.IsPresent;cases=$cases}
    if ($ReportPath) { $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
    Write-Output "PASS $($cases.Count) interrupted reflection cases"
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$initial
    if(!$PrepareChild -and [IO.Path]::GetDirectoryName($run) -eq $base -and [IO.Path]::GetFileName($run) -match '^test-spark-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
