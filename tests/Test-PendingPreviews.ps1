#requires -Version 7.2
# Exercise the production transport with an in-memory handler and synthetic queues.
param([Parameter(Mandatory)][string]$AssemblyPath,[Parameter(Mandatory)][string]$ReferenceRoot,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),[string]$Case='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$cases='seed','original','tracked','foreign','disabled','revoke','suppress','decide','restart'
if(!$Case){
    $run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('previews-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $run
    foreach($branch in $cases){
        & pwsh -NoProfile -File $PSCommandPath -Case $branch -AssemblyPath $AssemblyPath -ReferenceRoot $ReferenceRoot -ScratchRoot $run
        if($LASTEXITCODE){throw "Failed $branch"}
    }
    Write-Output 'PASS pending previews'
    return
}
if($Case -notin $cases){throw 'Unknown case'}
$tests=$PSScriptRoot
$dll=(Resolve-Path -LiteralPath $AssemblyPath).Path
. "$tests/BridgeTestSupport.ps1"
. "$tests/ReadingTestSupport.ps1"
$root=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path $Case
if($Case -eq 'seed'){$null=New-Item -ItemType Directory -Path $root}
else{
    Assert-Case (!(Test-Path -LiteralPath $root)) 'Branch exists'
    $source=if($Case -eq 'restart'){'decide'}else{'seed'}
    Copy-Item -LiteralPath (Join-Path $ScratchRoot $source) -Destination $root -Recurse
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
if($Case -eq 'disabled'){$config.PreviousSessionOnDemandEnabled=$false}
if($Case -eq 'tracked'){$config.ReviewContextSlimSchema=$false}
if($Case -eq 'seed'){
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
$jobs=[Collections.Concurrent.ConcurrentQueue[Action]]::new()
Set-ControllerField '_mainThread' $jobs
$null=Invoke-BridgeMethod $controller RestorePendingPapers
$prior='灯下的小猫画成橘色。'
$later='后来改成了黑白花。'
$query='午饭吃了什么？'
function Get-Draft([int]$i){
    # Deliberately straddle UTF-16 offsets 56 and 512 from either end.
    $a=('A{0:D2}' -f $i)+('甲'*52)
    $b=('乙'*52)+('B{0:D2}' -f $i)
    $mid='CENTER-'+$i
    if($i -in 1,10){return $a+'🦊'+('春'*454)+'🐇'+$mid+'🐇'+('秋'*454)+'🦊'+$b}
    $a+'🦊'+$mid+'🦊'+$b
}
function New-Owner {
    $current=New-ReadingInput $query None
$owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$false)
Set-BridgeProperty $owner ReviewDataRoot $root
Set-BridgeProperty $owner ReviewConfigRoot $root
Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
Set-BridgeProperty $owner ReviewStore $memory
Set-BridgeProperty $owner ReviewCurrentText $query
Set-BridgeProperty $owner PaperTraces $papers
Set-ControllerField '_requestPending' $true
Set-ControllerField '_activeDialogue' $owner
    $null=Invoke-BridgeMethod $controller PreparePendingNotes @($owner)
    return $owner
}
function Test-Dispatch {
    Set-ControllerField '_requestPending' $false
    foreach($when in 185,375,565){
        $script:clock=[float]$when
        $null=Invoke-BridgeMethod $controller TryDeliverPendingPaper
    }
}
if($Case -eq 'seed'){
    $pair=New-ReadingExchange $prior None '就画成橘色吧。'
    $proof=Invoke-BridgeMethod $memory CapturePaperSources @($pair,$session.RecentEvents,'',$false)
    foreach($i in 1..10){
        $basis=if($i -eq 1){$proof}else{$null}
        Assert-Case (Invoke-BridgeMethod $controller QueuePaperText @((Get-Draft $i),$basis,'reply',$null)) 'Queue rejected'
        if($i -in 5,10){
            $turn=New-Owner
            $notes=Get-BridgeProperty $turn PendingNotes
            $data=Invoke-BridgeMethod $notes Material @($turn)
            $rows=$data.Substring($data.IndexOf('[{')) | ConvertFrom-Json
            Assert-Case ($rows.Count -eq $i -and $data -cnotmatch '�') 'Corrupt presentation'
            $large=if($i -eq 5){0}else{9}
            Assert-Case ($rows[$large].excerpt -and $rows[$large].text.Length -gt 1000) 'First long presentation shortened'
            Assert-Case ($rows[$i-2].text -ceq (Get-Draft ($i-1))) 'First normal presentation changed'
            if($i -eq 10){
                Assert-Case ($rows[0].text.Length -le 120) 'Old paper did not fold'
                $rows[0].note | Set-Content -LiteralPath "$root/stale-handle.txt" -Encoding UTF8
            }
            $turn.Dispose()
        }
    }
    Test-Dispatch
    Assert-Case ($pending.Count -eq 10 -and !$script:saves.Count) 'Unexpected initial delivery'
    Write-Output "ok $Case"
    return
}
if($Case -eq 'restart'){
    Test-Dispatch
    Assert-Case ($pending.Count -eq 8 -and !$script:saves.Count -and $papers.UnreadDeliveredCount -eq 1) 'Duplicate delivery after restart'
    Write-Output "ok $Case"
    return
}
$null=New-ReadingExchange $later None '明白啦。'
$owner=New-Owner
$history=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),0)
$notes=Get-BridgeProperty $owner PendingNotes
Add-Type -TypeDefinition @'
using System.Net; using System.Net.Http; using System.Text; using System.Threading; using System.Threading.Tasks;
public sealed class PendingPreviewHandler : HttpMessageHandler {
    public int Calls;
    public readonly TaskCompletionSource<string>[] Wires={new(),new()};
    public readonly TaskCompletionSource<string>[] Replies={new(TaskCreationOptions.RunContinuationsAsynchronously),new(TaskCreationOptions.RunContinuationsAsynchronously)};
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token) {
        int i=Interlocked.Increment(ref Calls)-1;
        string body="{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"stub\"}}]}";
        if(i<2){
            Wires[i].TrySetResult(await request.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            body=await Replies[i].Task.WaitAsync(token).ConfigureAwait(false);
        }
        return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
    }
}
'@
$capture=[PendingPreviewHandler]::new()
$client=New-BridgeObject DeepSeekClient @($capture,$null)
$null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
function Send-Choice($i,$name,$parameters){
    $call=@{id="test$i";type='function';function=@{name=$name;arguments=($parameters|ConvertTo-Json -Compress)}}
    $msg=@{role='assistant';content='';reasoning_content='';tool_calls=@($call)}
    $capture.Replies[$i].SetResult((@{choices=@(@{index=0;finish_reason='tool_calls';message=$msg})}|ConvertTo-Json -Depth 10 -Compress))
}
function Get-Packet($i){
    $wire=$capture.Wires[$i].Task
    Assert-Case ([Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($wire,$task),8000) -eq 0) "No wire $i"
    return ($wire.Result | ConvertFrom-Json -Depth 60)
}
$block=''
$task=Invoke-BridgeMethod $client SendAsync @($config,$query,$block,$null,[Threading.CancellationToken]::None,$history,$false,$null,$true,$null,$true,
    'dialogue',(Get-BridgeProperty $owner Id),$true,$owner,$memory,$null,$null,$null,$null,$null,$null)
$body=(Get-Packet 0).messages.content -join ' '
$handles=@([regex]::Matches($body,'#n[0-9a-f]{6}-[0-9]{1,2}')|ForEach-Object Value)
Assert-Case ($handles.Count -eq 10 -and !$body.Contains($later) -and !$body.Contains($prior)) 'Wrong opening material'
if($Case -eq 'disabled'){
    Assert-Case ($body.Contains('CENTER-2') -and !$body.Contains('仅可查原稿')) 'Archive-off path changed'
}else{
    Assert-Case (!$body.Contains('CENTER-') -and !$body.Contains('�') -and $body.Contains('仅可查原稿')) 'Folded content leaked'
    foreach($i in 1..10){
        $text=Get-Draft $i
        Assert-Case ($body.Contains($text.Substring(0,55)+'…〔中段省略〕…'+$text.Substring($text.Length-55))) 'Wrong cut or broken surrogate'
    }
}
$tracked=$Case -in 'tracked','suppress'
$ref=if($Case -eq 'foreign'){(Get-Content -LiteralPath "$root/stale-handle.txt" -Raw).Trim()}elseif($tracked){$handles[0]}else{$handles[9]}
$read=if($config.ReviewContextSlimSchema){@{scope='archive_search';ref=$ref;question='当时写了什么？'}}
      else{@{mode='read';source_refs=@($ref);question='当时写了什么？'}}
Send-Choice 0 review_context $read
$reply=@((Get-Packet 1).messages | Where-Object role -eq 'tool')[0].content
$ack=$reply|ConvertFrom-Json
if($Case -in 'foreign','disabled'){
    Assert-Case (!$reply.Contains('CENTER-') -and !$reply.Contains($prior) -and !$reply.Contains($later)) 'Unauthorized body'
}else{
    $index=if($tracked){1}else{10}
    Assert-Case ($ack.status -ceq 'ok' -and $ack.original.text -ceq (Get-Draft $index)) 'Did not restore exact draft'
    Assert-Case ($reply.Contains($prior) -eq $tracked -and $reply.Contains($later) -eq $tracked) 'Wrong archive scope'
    if(!$tracked){Assert-Case ($ack.messages.Count -eq 0) 'No-history draft borrowed its neighbours'}
    $packet=Invoke-BridgeMethod $memory OpenPendingConversation @($owner,$config,$ref)
    $omitted=Invoke-BridgeMethod $packet ProjectOmitted @('synthetic_budget')
    Assert-Case (!(Get-BridgeProperty $omitted Json).Contains('CENTER-')) 'Original leaked on omission'
    Assert-Case (Invoke-BridgeMethod $owner ReviewSupplyPermitted @($true)) 'Valid read lost'
}
if($Case -eq 'revoke'){$config.PreviousSessionOnDemandEnabled=$false}
if($Case -eq 'suppress'){
    $cmd=New-ReadingInput ('收起记忆：'+$later) None
    $operation=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($cmd)
    Assert-Case (Get-BridgeProperty $operation Succeeded) 'Failed to suppress later source'
}
$revoked=$Case -in 'suppress','revoke'
if($revoked){Assert-Case (!(Invoke-BridgeMethod $owner ReviewSupplyPermitted @($true))) 'Retained stale source'}
if($Case -eq 'original'){
    $stop=@{role='assistant';content='stub'}
    $capture.Replies[1].SetResult((@{choices=@(@{index=0;finish_reason='stop';message=$stop})}|ConvertTo-Json -Depth 6 -Compress))
}else{
    Send-Choice 1 decide_pending_notes @{resume=@($handles[9]);withdraw=@($handles[0])}
}
$wait=[Diagnostics.Stopwatch]::StartNew()
while(!$task.IsCompleted -and $wait.Elapsed.TotalSeconds -lt 10){
    $job=$null
    if($jobs.TryDequeue([ref]$job)){$job.Invoke()}else{Start-Sleep -Milliseconds 5}
}
Assert-Case $task.IsCompleted 'Tool stuck'
if($revoked){
    Assert-Case ($capture.Calls -eq 2 -and $pending.Count -eq 10) 'Revoked material used on continuation'
}elseif($Case -eq 'original'){
    Assert-Case ($capture.Calls -eq 2 -and $task.GetAwaiter().GetResult().Text -ceq 'stub' -and $pending.Count -eq 10) 'Read changed queue'
}else{
    Assert-Case ($task.GetAwaiter().GetResult().Text -ceq 'stub' -and $capture.Calls -eq 3) 'No final text'
    Assert-Case ($pending.Count -eq 9) 'Decision unavailable in this turn'
}
$client.Dispose()
$owner.Dispose()
Test-Dispatch
if($revoked -or $Case -eq 'original'){Assert-Case (!$script:saves.Count) 'Released without a valid decision'}
else{Assert-Case ($script:saves.Count -eq 1 -and $script:saves[0] -ceq (Get-Draft 10)) 'Wrong delivery'}
Write-Output "ok $Case"
