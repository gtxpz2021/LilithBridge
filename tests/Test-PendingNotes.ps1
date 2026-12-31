#requires -Version 7.2
# Actual production DLL. The reply tool selection and the native image save
# are controlled here. Never opens the game's inbox or contacts a provider.
param([Parameter(Mandatory)][string]$AssemblyPath,[Parameter(Mandatory)][string]$ReferenceRoot,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(), [string]$Case='', [switch]$SameSession, [string]$ReportPath)
if (!$Case) {
    $ErrorActionPreference='Stop'
    $run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('notes-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $run
    $rows=[ordered]@{}
    foreach($branch in 'seed','continue','decline','partial','silent','wrong','interrupted','changed','restricted','empty','direct','retry','locked','disabled','latefailure','mixed','conflicting','inherited','defer','rechoose','rethink','bad_extra','source','foreign','no_history','read_only','later_read','later_unread') {
        $optional=@(if ($branch -eq 'direct') {'-SameSession'})
        $raw=& pwsh -NoProfile -File $PSCommandPath -Case $branch -AssemblyPath $AssemblyPath -ReferenceRoot $ReferenceRoot -ScratchRoot $run @optional
        if($LASTEXITCODE){throw "Failed $branch"}
        $rows[$branch]=$raw | ConvertFrom-Json
        if ($branch -notin 'seed','direct' -and ($rows[$branch].ids -join ',') -cne ($rows.seed.queue -join ',')){throw 'Mismatched branch origin'}
        Write-Output "ok $branch"
    }
    if($ReportPath){$rows|ConvertTo-Json -Depth 8|Set-Content -LiteralPath $ReportPath -Encoding utf8}
    Write-Output "PASS $run"
    return
}
if ($Case -notin 'seed','continue','decline','partial','silent','wrong','interrupted','changed','restricted','empty','direct','retry','locked','disabled','latefailure','mixed','conflicting','inherited','defer','rechoose','rethink','bad_extra','source','foreign','no_history','read_only','later_read','later_unread') {throw 'Unknown case'}
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$tests=$PSScriptRoot
$dll=(Resolve-Path -LiteralPath $AssemblyPath).Path
. "$tests/BridgeTestSupport.ps1"
. "$tests/ReadingTestSupport.ps1"
function New-Turn($Workspace, $Line = $null, [switch] $Quiet) {
    $turn = New-BridgeObject DialogueRequest @($config, '', $null, '', $null, 'dialogue', $false)
    Set-BridgeProperty $turn ReviewStore $memory
    Set-BridgeProperty $turn EncounterWorkspace $Workspace
    $lineType = $assembly.GetType('LilithBridge.SessionState+PrivateLine')
    $slotType = $assembly.GetType('LilithBridge.SessionState+LineSlot')
    $slot = $slotType.GetConstructor(@($lineType)).Invoke(@(,$null))
    if ($null -ne $Line) { Set-BridgeProperty $slot Value $Line }
    Set-BridgeProperty $turn LineAtStart $slot
    if ($Quiet) {
        Set-BridgeProperty $turn IsAutonomousImpulse $true
        Set-BridgeProperty $turn PersonalTime $true
        Set-BridgeProperty $turn IsEmbodiedParticipation $true
        Set-BridgeProperty $turn PrivateLinePermission ([Func[bool]]{ $true })
    }
    Assert-Case (Get-BridgeProperty $turn CanUseEncounterText) 'Encounter tool missing from fixture'
    return $turn
}
function Read-ToolArguments($Fields) {
    Invoke-BridgeMethod EncounterTextTool TryParse @(($Fields | ConvertTo-Json -Compress), $null)
}
function Invoke-Encounter($Turn, $Fields) {
    $parsed = Read-ToolArguments $Fields
    Assert-Case ($null -ne $parsed) "Rejected arguments for $($Fields.action)"
    $workspace = Get-BridgeProperty $Turn EncounterWorkspace
    Invoke-BridgeMethod EncounterTextTool Execute @($workspace, $parsed, $Turn) | ConvertFrom-Json
}

$basePath=(Resolve-Path -LiteralPath $ScratchRoot).Path
$root=Join-Path $basePath $Case
if ($Case -eq 'seed' -or $SameSession) { $null=New-Item -ItemType Directory -Path $root }
else {
    Assert-Case (!(Test-Path -LiteralPath $root)) 'Branch exists'
    Copy-Item -LiteralPath (Join-Path $basePath 'seed') -Destination $root -Recurse
}
$env:LILITH_BRIDGE_DATA_DIR=$root
foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
    $null=[Reflection.Assembly]::LoadFrom("$ReferenceRoot/$file")
}

$assembly=[Reflection.Assembly]::LoadFrom($dll)
Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failed'
$config=New-BridgeObject BridgeConfig
$config.DataDirectory=$root
$config.ResetShortTermOnStart=$false
foreach ($key in 'TraceEnabled','SemanticRecallEnabled','VisionEnabled','EmbodiedVerbsEnabled','EmbodiedRoomEnabled','EmbodiedCodeEnabled','NoteSupplementNotifyNativeInbox','PreviousStoryEnabled','ExperimentalPublicFinalStream'){$config.$key=$false}
$config.NoteSupplementEnabled=$true
$config.NoteSupplementCooldownSeconds=180
$config.ApiKey='no-provider-in-this-check'
$config.BaseUrl='http://127.0.0.1:1'
$config.ModelProvider='deepseek'
$config.B1MaterialPresentation='json'
$config.DialogueThinkingMode='high'
$config.DialogueAutoThinkingEnabled=$false
$config.RuntimeContextSeparateMessage=$true
$config.DialogueSourceEnvelopeEnabled=$true
$config.DialogueNativeToolsEnabled=$true
$config.ReviewContextSlimSchema=$true
$config.Depth1PostureAnchorEnabled=$false
$config.RuntimeContextAfterPlayer=$false
$config.HistoryWindowInMessages=$true
$config.HistoryArrangementMode='preserve_turns'
$config.ReviewContextMode='on_demand'
# The real controller refreshes config on the clock. Publish the same inert
# provider identity in each scratch folder. The HTTP handler has no forwarding path.
if ($SameSession -or $Case -eq 'seed') {
    @{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl};memory=@{}} | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $root 'config.json') -Encoding UTF8
}
$null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
$null=Invoke-BridgeMethod ConfigStore Publish @($config)
$memory=New-ReadingStore
$type=$assembly.GetType('LilithBridge.BridgeController',$true)
$controller=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
[GC]::SuppressFinalize($controller)
function Set-ControllerField($key,$value){$type.GetField($key,$members).SetValue($controller,$value.PSObject.BaseObject)}
$session=New-BridgeObject SessionState
$papers=New-BridgeObject PaperTraceStore @($root)
$session.PaperTraces=$papers
$pending=[Activator]::CreateInstance($type.GetField('_pendingPaperTexts',$members).FieldType)
Set-ControllerField '_pendingPaperTexts' $pending
Set-ControllerField '_paperTraces' $papers
Set-ControllerField '_sessionState' $session
Set-ControllerField '_memory' $memory
Set-ControllerField '_config' $config
Set-ControllerField '_reflectionWindow' (New-BridgeObject ReflectionWindowCursor)
Set-ControllerField '_saveStatus' (New-BridgeObject NativeSaveStatus)
Set-ControllerField '_lastAiNoteAt' ([float]0)
Set-ControllerField '_nextPaperSaveRetryAt' ([float]::NegativeInfinity)
$script:clock=[float]5
$script:saves=[Collections.Generic.List[string]]::new()
Set-BridgeProperty $controller PaperClockForTests ([Func[single]]{return $script:clock})
Set-BridgeProperty $controller PaperNativeSaveForTests ([Func[string,bool,string]]{param($body,$notify)
    $script:saves.Add($body)
    return ('stub-'+$script:saves.Count+'.png')
})
$title='河湾明信片'
$line='桥上的灯，一盏盏亮了。'
$prior='咱们把河湾明信片写完吧。我写桥的这一句，你来写天的那一句。写好了记得叫我看。'
$answer='好，天那句我来写。'
$ask='有空了来看看河湾明信片吧。'
$other='小熊饼干还剩两块。'
$ws=New-BridgeObject SealedEncounterWorkspace @($root)
function Read-PaperLog {Get-Content -LiteralPath "$root/v4-ai-papers.json" -Encoding UTF8 -Raw | ConvertFrom-Json}
if($Case -eq 'seed' -or $SameSession){
    $turns=New-ReadingExchange $prior None $answer
    $writer=New-Turn $ws
    $saved=Invoke-Encounter $writer @{action='write_draft';target=$title;content=$line}
    Assert-Case ($saved.status -ceq 'saved' -and $saved.revision -eq 1) 'No draft'
    $src=Invoke-BridgeMethod $memory CapturePaperSources @($turns,$session.RecentEvents,$prior,$true)
    foreach($text in $ask,$other) {
        $note=New-BridgeObject ApiResult
        $note.NoteSupplement.Add($text)
        if($text -ceq $ask){Set-BridgeProperty $note PaperSources $src}
        $ok=Invoke-BridgeMethod $controller TryDeliverReplyPaper @($note,'reply')
        Assert-Case (!$ok) 'Unexpected early save'
    }
    $doc=Read-PaperLog
    Assert-Case ($pending.Count -eq 2 -and $doc.Pending.Count -eq 2 -and !$script:saves.Count -and $doc.Pending[0].SourceProof.State -eq 'tracked') 'Queue did not persist'
    if($Case -eq 'seed'){
        [ordered]@{case=$Case;queue=@($doc.Pending.Id);trackedSources=$doc.Pending[0].SourceProof.Records.Count;attempts=$script:saves.Count} | ConvertTo-Json
        exit
    }
}
$before=Read-PaperLog
function Restore-Queue {
    $pending.Clear()
    $script:papers=New-BridgeObject PaperTraceStore @($root)
    Set-ControllerField '_paperTraces' $papers
    $session.PaperTraces=$papers
    $null=Invoke-BridgeMethod $controller RestorePendingPapers
}
if(!$SameSession){Restore-Queue}
$jobs=[Collections.Concurrent.ConcurrentQueue[Action]]::new()
Set-ControllerField '_mainThread' $jobs
$script:clock=[float]179
$query=if($Case -eq 'continue'){'我先去吃饭，河湾明信片照旧提醒我来看吧。'}else{'我先去吃饭，河湾明信片别再提醒我来看了。'}
if($Case -eq 'restricted'){
    $command=New-ReadingInput '限制提及：河湾明信片' None
    Assert-Case (Invoke-BridgeMethod $controller TryHandleMemoryCommand @($command)) 'No restriction'
    $query='我去吃饭。'
}
if($Case -eq 'empty'){$pending.Clear()}
if($Case -eq 'inherited'){$query='我去吃饭了。'}
$after='后来换成了竖版，两行字够了。'
$laterBinding=$Case -in 'later_read','later_unread'
$readCase=$Case -in 'source','foreign','no_history','read_only','later_read'
$extraCase=$Case -in 'defer','rechoose','rethink','bad_extra'
if($readCase -or $laterBinding){
    $laterTurns=New-ReadingExchange $after None '好，先用竖版。'
    $query='我准备出门了。'
    if ($Case -eq 'no_history'){$config.PreviousSessionOnDemandEnabled=$false}
}
$current=New-ReadingInput $query None
Assert-Case (!(Invoke-BridgeMethod $controller TryHandleMemoryCommand @($current))) 'Managed free speech'
Add-Type -TypeDefinition @'
using System.Net; using System.Net.Http; using System.Text; using System.Threading; using System.Threading.Tasks;
public sealed class HeldPaperRequest : HttpMessageHandler {
    public int Calls;
    public string Second, Third, Next;
    public TaskCompletionSource<string> Wire = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Respond = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){
        int i=Interlocked.Increment(ref Calls);
        string json=await r.Content.ReadAsStringAsync(t).ConfigureAwait(false);
        if(i==1) Wire.TrySetResult(json); else if (i==2) Second=json; else Third=json;
        string body=await Respond.Task.WaitAsync(t).ConfigureAwait(false);
        if(i==2 && Next!=null)body=Next;
        else if(i!=1 || body=="")body="{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"stub\"}}]}";
        return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
    }
}
'@
$capture=[HeldPaperRequest]::new()
$client=New-BridgeObject DeepSeekClient @($capture,$null)
$mention=Invoke-BridgeMethod $memory BeginMentionRequest @($query,$true)
try { $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config)) }
finally { $mention.Dispose() }
if($laterBinding){
    # A one-turn window leaves the later qualification accessible only via #n.
    $history=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $history.SetValue($current.PSObject.BaseObject,0)
}
$owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$false)
Set-BridgeProperty $owner ReviewDataRoot $root
Set-BridgeProperty $owner ReviewConfigRoot $root
Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
Set-BridgeProperty $owner ReviewStore $memory
Set-BridgeProperty $owner ReviewCurrentText $query
Set-BridgeProperty $owner PaperTraces $papers
if ($Case -eq 'mixed' -or $extraCase){Set-BridgeProperty $owner EncounterWorkspace $ws}
$null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
Set-ControllerField '_requestPending' $true
Set-ControllerField '_activeDialogue' $owner
if($Case -in 'retry','locked','disabled'){
    $reader=$null
    if($Case -eq 'locked' -and $IsWindows){$reader=[IO.File]::OpenRead("$root/v4-ai-papers.json")}
    if($Case -eq 'disabled'){$config.NoteSupplementEnabled=$false}
    try {$null=Invoke-BridgeMethod $controller PreparePendingNotes @($owner)}
    finally {if($reader){$reader.Dispose()}}
    if($Case -eq 'disabled' -or $reader){
        Assert-Case ($null -eq (Get-BridgeProperty $owner PendingNotes)) 'Offered uncommitted or disabled tool'
    }
    if($reader){Assert-Case (Test-Path -LiteralPath "$root/v4-ai-papers.json.hold") 'No fallback after failed hold'}
    $config.NoteSupplementEnabled=$true
    Set-ControllerField '_requestPending' $false
    Restore-Queue
    $script:clock=[float]181
    $null=Invoke-BridgeMethod $controller TryDeliverPendingPaper
    Assert-Case (!$script:saves.Count -and $pending.Count -eq 2) 'Restart after silence or failed hold released notes'
    $owner.Dispose()
    $current=New-ReadingInput '我回来了。' None
    $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$current.Text,$null,'dialogue',$false)
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewCurrentText $current.Text
    Set-BridgeProperty $owner PaperTraces $papers
    Set-ControllerField '_activeDialogue' $owner
    Set-ControllerField '_requestPending' $true
    $query=$current.Text
    $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config))
}
$null=Invoke-BridgeMethod $controller PreparePendingNotes @($owner)
Assert-Case (!(Test-Path -LiteralPath "$root/v4-ai-papers.json.hold")) 'Recovery still blocked'
$block=Invoke-BridgeMethod $papers BuildContextBlock @($memory,3)
$task=Invoke-BridgeMethod $client SendAsync @($config,$query,$block,$null,[Threading.CancellationToken]::None,$history,$false,$null,$true,$null,$true,
    'dialogue',(Get-BridgeProperty $owner Id),$true,$owner,$memory,$null,$null,$null,$null,$null,$null)
if([Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($capture.Wire.Task,$task),8000) -ne 0){
    if($task.IsCompleted){throw ('No intercepted request: '+$task.GetAwaiter().GetResult().Error)}
    throw 'No local capture'
}
$packet=$capture.Wire.Task.Result | ConvertFrom-Json -Depth 60
$messages=$packet.messages
$body=$messages.content -join "`n"
$offered=@($packet.tools | Where-Object {$_.function.name -ceq 'decide_pending_notes'}).Count
Assert-Case ($messages[-1].content -ceq $query -and $messages[-1].role -eq 'user') 'New text changed'
Assert-Case (!$body.Contains($before.Pending[0].Id)) 'Storage id disclosed'
if($Case -eq 'empty'){
    Assert-Case (!$offered -and !$body.Contains($ask)) 'Spurious capability'
} else {
    Assert-Case ($offered -eq 1 -and $body.Contains($other)) "No pending tool or missing data in $Case"
    if($Case -eq 'restricted'){Assert-Case (!$body.Contains($ask)) 'Restricted paper leaked'}
    elseif($laterBinding){
        Assert-Case ($body.Contains($ask) -and !$body.Contains($after) -and !$body.Contains($laterTurns[1].Text)) 'Later exchange already in opening request'
    }
    else {
        Assert-Case ($body.Contains($ask) -and $body.Contains($prior) -and $body.Contains($answer)) 'Missing evidence'
    }
}
$script:clock=[float]181
$null=Invoke-BridgeMethod $controller TryDeliverPendingPaper
Assert-Case (!$script:saves.Count -and !$task.IsCompleted) 'Early delivery'
$wantTool=$Case -notin 'empty','silent','restricted'
if($wantTool){
    $handles=@([regex]::Matches($body,'#n[0-9a-f]{6}-[12]') | ForEach-Object Value)
    Assert-Case ($handles.Count -eq 2) 'Missing or duplicate note reference'
    $a,$b=$handles
    if ($Case -in 'retry','locked','disabled'){
        Assert-Case ($body.Contains('此前暂存') -or $Case -eq 'locked') 'Earlier hold indistinguishable from first pause'
    }
    $batch=Get-BridgeProperty $owner PendingNotes
    $valid=@{withdraw=@($a);resume=@($b)}
    foreach($bad in '{}','{"withdraw":"oops"}','{"other":[]}',("{`"withdraw`":[`"$a`"],`"resume`":[`"$a`"]}"),
        ("{`"withdraw`":[`"$a`",`"$a`"]}"),("{`"withdraw`":[`"$a`"],`"withdraw`":[`"$b`"]}"),
        ("{`"withdraw`":[`"$a`",`"unknown`"]}")){
        Assert-Case ($null -eq (Invoke-BridgeMethod $batch Parse @($bad))) 'Bad arguments accepted'
    }
    if($Case -eq 'continue'){$valid=@{resume=@($a,$b)}}
    if($Case -eq 'partial'){$valid=@{resume=@($b)}}
    if($Case -eq 'wrong'){$valid=@{withdraw=@($a,'stale');resume=@($b)}}
    $call=@{id='call_paper';type='function';function=@{name='decide_pending_notes';arguments=($valid|ConvertTo-Json -Compress)}}
    $batchCalls=@($call)
    if ($Case -eq 'mixed'){
        $batchCalls+=@{id='second';type='function';function=@{name='encounter_text';arguments='{"action":"list_state"}'}}
    }
    if ($Case -eq 'conflicting'){
        $batchCalls+=@{id='second';type='function';function=@{name='decide_pending_notes';arguments=(@{resume=@($a)}|ConvertTo-Json -Compress)}}
    }
    if ($extraCase -or $readCase){
        if($extraCase){
            $main=@{id='save';type='function';function=@{name='encounter_text';arguments='{"action":"write_draft","target":"路上的灯","content":"灯亮了。"}'}}
            $extra=$call.Clone()
            if($Case -eq 'bad_extra'){$extra.function=@{name='decide_pending_notes';arguments='{"resume":["#n000000-x"]}'}}
            $batchCalls=@($main,$extra)
        } else {
            $locator=if($Case -eq 'foreign'){'#n000000-x'}else{$a}
            $read=@{scope='archive_search';ref=$locator;question='当时说过哪些话？'}
            $main=@{id='read';type='function';function=@{name='review_context';arguments=($read | ConvertTo-Json -Compress)}}
            $batchCalls=@($main)
        }
        if ($Case -in 'rechoose','rethink','source','later_read'){
            if($Case -eq 'rethink'){$valid=@{resume=@($b)}}
            $next=@{id='choose_again';type='function';function=@{name='decide_pending_notes';arguments=($valid|ConvertTo-Json -Compress)}}
            $again=@{role='assistant';content='';reasoning_content='';tool_calls=@($next)}
            $capture.Next=@{choices=@(@{index=0;finish_reason='tool_calls';message=$again})}|ConvertTo-Json -Depth 10 -Compress
        }
    }
    $msg=@{role='assistant';content='';reasoning_content='';tool_calls=$batchCalls}
    $capture.Respond.SetResult((@{choices=@(@{index=0;finish_reason='tool_calls';message=$msg})}|ConvertTo-Json -Depth 10 -Compress))
}else{$capture.Respond.SetResult('')}
$wait=[Diagnostics.Stopwatch]::StartNew()
while(!$task.IsCompleted -and $wait.Elapsed.TotalSeconds -lt 10){
    $job=$null
    if($jobs.TryDequeue([ref]$job)){
        if($Case -eq 'interrupted'){$owner.Cancel()}
        if($Case -eq 'changed'){Set-ControllerField '_paperTraces' (New-BridgeObject PaperTraceStore @($root))}
        $reader=$null
        if($Case -eq 'latefailure' -and $IsWindows){$reader=[IO.File]::OpenRead("$root/v4-ai-papers.json")}
        try {$job.Invoke()} finally {if($reader){$reader.Dispose()}}
    } else {Start-Sleep -Milliseconds 5}
}
Assert-Case $task.IsCompleted 'Stuck tool'
$receipt=''
if($Case -notin 'interrupted','changed'){
    $reply=$task.GetAwaiter().GetResult()
    Assert-Case ($reply.Text -ceq 'stub') "No final text in $Case ($($reply.Error))"
    if($extraCase -or $readCase){
        $wire2=$capture.Second|ConvertFrom-Json -Depth 60
        $toolReply=@($wire2.messages|Where-Object role -eq 'tool')
        $ack=$toolReply[0].content | ConvertFrom-Json
        Assert-Case ($toolReply.Count -eq $batchCalls.Count -and $toolReply[0].tool_call_id -ceq $main.id) 'Lost original tool receipt'
        if($extraCase){
            Assert-Case ($ack.status -ceq 'saved' -and $ack.revision -eq 1) 'Failed first action'
            $second=$toolReply[1].content|ConvertFrom-Json
            Assert-Case ($toolReply[1].tool_call_id -ceq $call.id -and $second.status -ceq 'not_executed') 'Second call applied silently'
            $receipt=$second.reason
            if($Case -eq 'bad_extra'){Assert-Case ($receipt -eq 'outside_read_batch') 'Issued receipt for invalid proposal'}
            else{
                Assert-Case ($receipt -ceq 'separate_note_decision' -and $second.proposed.withdraw[0] -ceq $a -and $second.proposed.resume[0] -ceq $b -and !$second.queued.Count -and !$second.withdrawn.Count) 'Misstated proposed actions'
            }
            $checkDraft=Invoke-Encounter (New-Turn $ws) @{action='read_draft';target='路上的灯'}
            Assert-Case ($checkDraft.revision -eq 1) 'Replayed first write'
        } else{
            $receipt=$ack.status
            if ($Case -in 'source','read_only','later_read'){
                $past=$ack.messages.text -join ' '
                Assert-Case ($past.Contains($prior) -and $past.Contains($answer) -and $past.Contains($after) -and !$past.Contains($query)) 'Wrong pending conversation'
                Assert-Case ($ack.messages[0].relation_to_note -ceq '写纸条所用材料里的交谈' -and $ack.messages[-1].relation_to_note -ceq '写纸条之后的交谈') 'Timeline not preserved'
            }else{Assert-Case (!$toolReply[0].content.Contains($prior) -and !$toolReply[0].content.Contains($after)) 'Unpermitted source supplied'}
        }
        if ($Case -in 'rechoose','rethink','source','later_read'){
            Assert-Case ($capture.Calls -eq 3) 'Expected separate decision'
            $wire3=$capture.Third|ConvertFrom-Json -Depth 60
            $last=@($wire3.messages|Where-Object role -eq 'tool')[-1]
            $applied=$last.content|ConvertFrom-Json
            Assert-Case ($last.tool_call_id -ceq 'choose_again' -and $applied.status -ceq 'applied' -and ($applied.withdrawn -join ',') -ceq (@($valid['withdraw']) -join ',')) 'New choice failed'
            $receipt+=' -> applied'
        }else{Assert-Case ($capture.Calls -eq 2) 'Unrequested retry'}
    }elseif($wantTool){
        Assert-Case ($capture.Calls -eq 2) 'Missing receipt request'
        $wire2=$capture.Second|ConvertFrom-Json -Depth 60
        $toolReply=@($wire2.messages|Where-Object role -eq 'tool')
        Assert-Case ($toolReply.Count -eq $batchCalls.Count -and $toolReply[0].tool_call_id -eq $call.id) 'Wrong receipt'
        if ($batchCalls.Count -gt 1){
            $second=$toolReply[1].content|ConvertFrom-Json
            Assert-Case ($toolReply[1].tool_call_id -ceq 'second' -and $second.status -ceq 'not_executed') 'Extra action performed'
        }
        $ack=$toolReply[0].content | ConvertFrom-Json
        $receipt=$ack.status
        if($receipt -eq 'applied'){
            Assert-Case (($ack.withdrawn -join ',') -ceq (@($valid['withdraw']) -join ',') -and ($ack.queued -join ',') -ceq ($valid.resume -join ',')) 'Incorrect receipt'
        }
        Assert-Case (($receipt -ceq 'applied') -eq ($Case -notin 'wrong','conflicting' -and !($Case -eq 'latefailure' -and $IsWindows))) "Unexpected outcome $receipt"
    }else{Assert-Case ($capture.Calls -eq 1) 'Unexpected follow-up'}
}
if($laterBinding){
    # Same archive, current input, decision, new note and subsequent withdrawal.
    # Only later_read actually opened the intervening exchange before deciding.
    $opened=$Case -eq 'later_read'
    $fresh=Invoke-BridgeMethod $memory CapturePaperSources @($history,$session.RecentEvents,$query,$true)
    $null=Invoke-BridgeMethod SubmittedMaterialBinding Apply @($reply,$owner,$fresh,$null,$null)
    $derived=Get-BridgeProperty $reply PaperSources
    $newBody='过会儿给你留个小惊喜。'
    $reply.NoteSupplement.Add($newBody)
    Assert-Case (!(Invoke-BridgeMethod $controller TryDeliverReplyPaper @($reply,'reply'))) 'New note saved during the turn'
    $queued=Read-PaperLog
    Assert-Case ($queued.Pending.Count -eq 2 -and $queued.Pending[1].Text -ceq $newBody) 'New note not queued'
    $newId=$queued.Pending[1].Id
    $proofIds=@($queued.Pending[1].SourceProof.Records.EventId)
    foreach($event in $laterTurns){
        Assert-Case ($before.Pending[0].SourceProof.Records.EventId -cnotcontains $event.EventId) 'Old note already cited later material'
        Assert-Case (($proofIds -ccontains $event.EventId) -eq $opened) 'Pending read did not bind exactly the supplied exchange'
    }
    Assert-Case ($proofIds -ccontains $current.EventId -and $proofIds -ccontains $before.Pending[0].SourceProof.Records[0].EventId) 'Lost current or original source'
    # Apply the archive operation below the UI cleanup hook so the restart
    # must revalidate persisted evidence while the note is still on disk.
    $command=New-ReadingInput ('收起记忆：'+$after) None
    $outcome=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($command)
    Assert-Case ($null -ne $outcome -and (Get-BridgeProperty $outcome Succeeded)) 'Could not retract later input'
    $check=$memory.GetType().GetMethod('PaperSourcesPermitted',$members,$null,[type[]]@($fresh.GetType()),$null)
    Assert-Case ($check.Invoke($memory,@($fresh))) 'Current input unexpectedly restricted'
    Assert-Case ($check.Invoke($memory,@($derived)) -eq (!$opened)) 'In-memory source check missed or invented a dependency'
    Assert-Case ((Read-PaperLog).Pending.Id -ccontains $newId) 'New note removed before restore'
}
if($Case -eq 'inherited'){
    # The current exchange has no mention of the subject. Only the withdrawn
    # note carried this dependency. The new note does not quote it either.
    $turns=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $turns.SetValue($current.PSObject.BaseObject,0)
    $fresh=Invoke-BridgeMethod $memory CapturePaperSources @($turns,$session.RecentEvents,$query,$true)
    $null=Invoke-BridgeMethod SubmittedMaterialBinding Apply @($reply,$owner,$fresh,$null,$null)
    $reply.NoteSupplement.Add('晚点回来看看呀。')
    $null=Invoke-BridgeMethod $controller TryDeliverReplyPaper @($reply,'reply')
    $queued=Read-PaperLog
    Assert-Case ($queued.Pending.Count -eq 2 -and $queued.Pending[1].SourceProof.Records.Count -eq 3) 'Inherited proof missing'
    $command=New-ReadingInput '限制提及：河湾明信片' None
    Assert-Case (Invoke-BridgeMethod $controller TryHandleMemoryCommand @($command)) 'No new restriction'
    $check=$memory.GetType().GetMethod('PaperSourcesPermitted',$members,$null,[type[]]@($fresh.GetType()),$null)
    Assert-Case ($check.Invoke($memory,@($fresh))) 'Fixture has unrelated dependencies'
    Assert-Case (!$check.Invoke($memory,@((Get-BridgeProperty $reply PaperSources)))) 'Derived note ignored earlier source'
}
$client.Dispose()
$owner.Dispose()
Assert-Case (!$script:saves.Count) 'Tool saved a note directly'
Set-ControllerField '_requestPending' $false
if($laterBinding){
    $memory=New-ReadingStore
    Set-ControllerField '_memory' $memory
    Assert-Case (!(Invoke-BridgeMethod $memory VerifyUserEvidence @($laterTurns[0].EventId,$after))) 'Later input returned on restart'
}
if($Case -ne 'empty'){
    if(!$SameSession){Restore-Queue}
    foreach($when in 183,365,547){
        $script:clock=[float]$when
        $null=Invoke-BridgeMethod $controller TryDeliverPendingPaper
    }
}
if($Case -eq 'restricted'){
    $note=New-BridgeObject ApiResult
    $note.NoteSupplement.Add($ask)
    Assert-Case (!(Invoke-BridgeMethod $controller TryDeliverReplyPaper @($note,'reply'))) 'Restricted text delivered'
    Assert-Case ($pending.Count -eq 1) 'Restricted text queued'
    $pending.Clear()
    Assert-Case (!(Invoke-BridgeMethod $controller TryDeliverReplyPaper @($note,'reply')) -and !$script:saves.Count) 'Restricted direct save'
}
$end=Read-PaperLog
$ids=@($before.Pending.Id)
$delivered=@($end.Delivered|ForEach-Object Id)
$held=@($end.Pending|ForEach-Object Id)
Assert-Case ($script:saves.Count -eq $delivered.Count) 'Mismatch between save and receipt'
if($Case -ne 'empty'){
    Assert-Case (@($end.Pending | Where-Object {!$_.AwaitingReview}).Count -eq 0) 'Unreviewed note released'
    if($Case -eq 'continue'){Assert-Case (($delivered -join ',') -ceq ($ids -join ',') -and !$held.Count) 'Continuation changed'}
    elseif($Case -eq 'later_unread'){Assert-Case ($delivered.Count -eq 2 -and $delivered[0] -ceq $ids[1] -and $delivered[1] -ceq $newId -and !$held.Count -and $script:saves[1] -ceq $newBody) 'Unopened exchange invalidated an independent note'}
    elseif($Case -in 'decline','direct','retry','locked','disabled','mixed','inherited','rechoose','source','later_read' -or ($Case -eq 'latefailure' -and !$IsWindows)){Assert-Case ($delivered.Count -eq 1 -and $delivered[0] -ceq $ids[1] -and !$held.Count -and $script:saves[0] -ceq $other) 'Wrong withdrawal'}
    elseif($Case -in 'partial','rethink'){Assert-Case ($delivered.Count -eq 1 -and $delivered[0] -ceq $ids[1] -and $held.Count -eq 1 -and $held[0] -ceq $ids[0]) 'Held head blocked unrelated note'}
    elseif($Case -eq 'restricted'){Assert-Case (!$delivered.Count -and $held.Count -eq 1 -and $held[0] -ceq $ids[1]) 'Restricted note survived'}
    else{Assert-Case (!$delivered.Count -and $held.Count -eq 2) 'Unsafe automatic dispatch'}
}
if($Case -notin 'empty','restricted','inherited'){
    $stored=Invoke-BridgeMethod $memory VerifyUserEvidence @($before.Pending[0].SourceProof.Records[0].EventId,$prior)
    $draft=Invoke-Encounter (New-Turn $ws) @{action='read_draft';target=$title;revision=1}
    Assert-Case ($stored -and $draft.status -ceq 'ok' -and $draft.content -ceq $line -and !$draft.shared_at) 'Agreement or manuscript changed'
}
[ordered]@{case=$Case;ids=$ids;tool=$offered;http=$capture.Calls;receipt=$receipt;delivered=$delivered;held=$held;earlySaves=0} | ConvertTo-Json -Depth 5
