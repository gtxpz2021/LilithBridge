#requires -Version 7.2
# Production client, synthetic manuscript and history. The only transport
# accepts three in-memory requests. Nothing is forwarded or read from a user profile.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),
      [string]$ReferenceRoot='', [string]$ReportPath='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
Add-Type -TypeDefinition @'
using System; using System.Net; using System.Net.Http; using System.Text;
using System.Threading; using System.Threading.Tasks;
public sealed class EditionWire : HttpMessageHandler {
    public int Calls;
    public TaskCompletionSource<string>[] Packets = Slots(), Replies = Slots();
    private static TaskCompletionSource<string>[] Slots() =>
        Array.ConvertAll(new int[3], _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
        int n = Interlocked.Increment(ref Calls) - 1;
        if (n >= Packets.Length) throw new InvalidOperationException("Unexpected continuation");
        Packets[n].SetResult(await request.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        string body = await Replies[n].Task.WaitAsync(TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body,Encoding.UTF8,"application/json") };
    }
}
'@
function New-EditionOwner($row) {
    $owner=New-BridgeObject DialogueRequest @($config,$row.EventId,$null,$row.Text,$null,'dialogue',$false)
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $owner EncounterWorkspace $workspace
    Set-BridgeProperty $owner ReviewHandoff (New-BridgeObject ReviewHandoff)
    return $owner
}
function Read-EditionPacket([int]$index) {
    $packet=$capture.Packets[$index].Task
    if ([Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($packet,$task),10000) -ne 0) {
        if ($task.IsCompleted) { throw "Ended before packet $index, error $($task.GetAwaiter().GetResult().Error)" }
        throw "No intercepted request $index"
    }
    $packet.Result | ConvertFrom-Json -Depth 64
}
function Send-EditionSelection([int]$index,[string]$id,[string]$name,$fields) {
    $call=@{id=$id;type='function';function=@{name=$name;arguments=($fields|ConvertTo-Json -Depth 6 -Compress)}}
    $message=@{role='assistant';content='';reasoning_content='';tool_calls=@($call)}
    $body=@{choices=@(@{index=0;finish_reason='tool_calls';message=$message})}|ConvertTo-Json -Depth 10 -Compress
    $capture.Replies[$index].SetResult($body)
}
function Test-EditionWire([string]$branch) {
    $root=Join-Path $run $branch
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Not isolated'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.ApiKey='offline-only'
    $config.BaseUrl='http://127.0.0.1:1'
    $config.ModelProvider='deepseek'
    $config.DialogueThinkingMode='high'
    $config.B1MaterialPresentation='json'
    $config.HistoryArrangementMode='preserve_turns'
    $config.ReviewContextMode='on_demand'
    foreach($key in 'TraceEnabled','SemanticRecallEnabled','VisionEnabled','PreviousStoryEnabled',
        'ExperimentalPublicFinalStream','EmbodiedRoomEnabled','EmbodiedCodeEnabled','RuntimeContextAfterPlayer',
        'DialogueAutoThinkingEnabled','Depth1PostureAnchorEnabled') { $config.$key=$false }
    foreach($key in 'HistoryWindowInMessages','RuntimeContextSeparateMessage','DialogueSourceEnvelopeEnabled',
        'DialogueNativeToolsEnabled','PreviousSessionOnDemandEnabled','SealedEncounterEnabled','ResetShortTermOnStart') {
        $config.$key=$true
    }
    $config.ReviewContextSlimSchema=$branch -ne 'full'
    @{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl};memory=@{}} | ConvertTo-Json |
        Set-Content -LiteralPath "$root/config.json" -Encoding utf8
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $workspace=New-BridgeObject SealedEncounterWorkspace @($root)
    $title='河口的渡船'
    $draft='桅杆挂住半盏黄昏。'
    $old='我补左边的波纹，右边的两行字你先写一句。'
    $shown='那就从桅杆写起，给你留了下面一行。'
    $other='另一条输入对应的一碗馄饨。'
    $source=New-ReadingInput $old None
    $writer=New-EditionOwner $source
    $op=@{action='write_draft';target=$title;content=$draft} | ConvertTo-Json -Compress
    $parsed=Invoke-BridgeMethod EncounterTextTool TryParse @($op,$null)
    $saved=Invoke-BridgeMethod EncounterTextTool Execute @($workspace,$parsed,$writer) | ConvertFrom-Json
    Assert-Case ($saved.status -ceq 'saved' -and $saved.revision -eq 1) 'No stored edition'
    $null=Invoke-BridgeMethod $memory AddHistory @('assistant',$shown,($writer.Id+':0'),'chat',$source.EventId,$false,[DateTimeOffset]::UtcNow,$true)
    $null=New-ReadingExchange '晚饭吃什么？' None $other
    $writer.Dispose()
    # New store, reset short-term history. The only route to the earlier
    # turn in this fixture is the selected edition's archive lookup.
    $memory=New-ReadingStore
    $workspace=New-BridgeObject SealedEncounterWorkspace @($root)
    $current=New-ReadingInput '我把窗户打开了。' None
    $owner=New-EditionOwner $current
    $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config))
    $capture=[EditionWire]::new()
    $client=New-BridgeObject DeepSeekClient @($capture,$null)
    try {
        $null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
        $task=Invoke-BridgeMethod $client SendAsync @($config,$current.Text,'',$null,[Threading.CancellationToken]::None,
            $history,$false,$null,$true,$null,$true,'dialogue',$owner.Id,$true,$owner,$memory,$null,$null,$null,$null,$null,$null)
        $first=Read-EditionPacket 0
        $body=$first.messages.content -join ' '
        Assert-Case ($first.messages[-1].content -ceq $current.Text -and $first.messages[-1].role -ceq 'user') 'Changed current input'
        foreach($text in $old,$shown,$other,$title,$draft,'#edition-') {
            Assert-Case (!$body.Contains($text)) 'Unexpected initial material'
        }
        Assert-Case ('encounter_text' -cin $first.tools.function.name) 'No manuscript tool'
        Send-EditionSelection 0 'page_one' 'encounter_text' @{action='read_draft';target=$title;revision=1}
        $second=Read-EditionPacket 1
        $received=@($second.messages | Where-Object role -eq 'tool')
        Assert-Case ($received.Count -eq 1 -and $received[0].tool_call_id -ceq 'page_one') 'First receipt has wrong id'
        $page=$received[0].content | ConvertFrom-Json -Depth 30
        Assert-Case ($page.status -ceq 'ok' -and $page.action -ceq 'read_draft' -and $page.content -ceq $draft) 'Missing verified body'
        foreach($text in $old,$shown,$other) {
            Assert-Case (!(($second.messages.content -join ' ').Contains($text))) 'History arrived without a review request'
        }
        $link=$page.conversation
        Assert-Case ($link.tool -ceq 'review_context' -and $link.tool -cin $second.tools.function.name) 'Review unavailable'
        $handle=if ($config.ReviewContextSlimSchema) { $link.arguments.ref } else { $link.arguments.source_refs[0] }
        Assert-Case ($handle -cmatch '^#edition-[0-9a-f]+$') 'Invalid edition reference'
        if ($branch -eq 'revoked') { $config.PreviousSessionOnDemandEnabled=$false }
        # Use only what actually arrived from the production read_draft receipt.
        Send-EditionSelection 1 'read_history' $link.tool $link.arguments
        $third=Read-EditionPacket 2
        $receipts=@($third.messages | Where-Object role -eq 'tool')
        Assert-Case (($receipts.tool_call_id -join ',') -ceq 'page_one,read_history') 'Tool receipt order or id changed'
        Assert-Case ($receipts[0].content -ceq $received[0].content) 'Replayed manuscript changed'
        $calls=@($third.messages | Where-Object { $_.PSObject.Properties['tool_calls'] } | ForEach-Object tool_calls)
        Assert-Case (($calls.id -join ',') -ceq 'page_one,read_history') 'Assistant id mismatch'
        Assert-Case ($calls[1].function.arguments.Contains($handle)) 'Wrong reference replayed'
        $archive=$receipts[1].content | ConvertFrom-Json -Depth 32
        if ($branch -eq 'revoked') {
            Assert-Case ($archive.status -cne 'ok' -and !$receipts[1].content.Contains($old) -and !$receipts[1].content.Contains($shown)) 'Revoked material sent'
        } else {
            Assert-Case ($archive.status -ceq 'ok' -and $archive.messages.Count -eq 2) 'No exact exchange'
            Assert-Case ($archive.messages[0].text -ceq $old -and $archive.messages[0].role -ceq 'user') 'Wrong original input'
            Assert-Case ($archive.messages[1].text -ceq $shown -and $archive.messages[1].role -ceq 'assistant' -and $archive.messages[1].reply_to_position -eq 1) 'Wrong displayed reply'
            Assert-Case (!$receipts[1].content.Contains($source.EventId) -and !$receipts[1].content.Contains($other)) 'Unrelated message or private id'
        }
        $capture.Replies[2].SetResult('{"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"stub"}}]}')
        Assert-Case ($task.Wait(8000) -and $task.GetAwaiter().GetResult().Text -ceq 'stub' -and $capture.Calls -eq 3) 'Unexpected final response'
        [ordered]@{case=$branch;packets=$capture.Calls;firstClean=$true;page=$page.status;review=$archive.status;ids=@($receipts.tool_call_id)}
    } finally { $owner.Dispose(); $client.Dispose() }
}
if ($ReferenceRoot) {
    foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
    }
}
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('ew-'+[guid]::NewGuid().ToString('N').Substring(0,10))
$prior=$env:LILITH_BRIDGE_DATA_DIR
try {
    $results=@(foreach($branch in 'slim','full','revoked') { Test-EditionWire $branch })
    if ($ReportPath) { $results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
    foreach($row in $results) { Write-Output "PASS $($row.case) requests=$($row.packets) review=$($row.review)" }
} finally { $env:LILITH_BRIDGE_DATA_DIR=$prior }
