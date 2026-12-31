#requires -Version 7.2
# A private draft, an actual projected history and tool calls checked against
# the saved ledger. Synthetic fixtures only. All HTTP replies originate in memory.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),[string]$ReferenceRoot='',
      [string]$ReportPath='', [string]$Case='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
Add-Type -TypeDefinition @'
using System; using System.Net; using System.Net.Http; using System.Text;
using System.Threading; using System.Threading.Tasks;
public sealed class QuietDraftWire : HttpMessageHandler {
    public int Calls;
    public string First, Last;
    public string[] Selections;
    public bool Revoke, HoldSecond;
    public TaskCompletionSource<bool> Seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool allowed = true;
    public Func<bool> Permission => () => allowed;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t) {
        int n = Interlocked.Increment(ref Calls);
        if(n > Selections.Length+1) throw new InvalidOperationException("Unexpected continuation");
        string json = await r.Content.ReadAsStringAsync(t).ConfigureAwait(false);
        if(n == 1) { First = json; if(Revoke) allowed = false; }
        else Last = json;
        if(n == 2 && HoldSecond) {
            Seen.SetResult(true);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), t).ConfigureAwait(false);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(n <= Selections.Length ? Selections[n-1] :
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"stub\"}}]}",
            Encoding.UTF8, "application/json") };
    }
}
'@
function New-QuietSelection([string]$id,$fields) {
    $call=@{id=$id;type='function';function=@{name='encounter_text';arguments=($fields|ConvertTo-Json -Compress)}}
    $message=@{role='assistant';content='';reasoning_content='';tool_calls=@($call)}
    @{choices=@(@{index=0;finish_reason='tool_calls';message=$message})}|ConvertTo-Json -Depth 10 -Compress
}
function Test-QuietChanges([string]$branch) {
    $writing=$branch -in 'unconfirmed','continue','new_title','no_later','unread','stale','quoted','long_only'
    $reading=$branch -ne 'unread'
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
        'DialogueNativeToolsEnabled','SealedEncounterEnabled','ResetShortTermOnStart','ReviewContextSlimSchema',
        'ProactiveScopedReadEnabled','EmbodiedVerbsEnabled','EmbodiedIdleLifeEnabled') { $config.$key=$true }
    $config.PreviousSessionOnDemandEnabled=$branch -ne 'disabled'
    @{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl};memory=@{}} | ConvertTo-Json |
        Set-Content -LiteralPath "$root/config.json" -Encoding utf8
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $workspace=New-BridgeObject SealedEncounterWorkspace @($root)
    $title='岸边的信'
    $original='船在港口等风。'
    $revised='潮水漫过台阶。'
    $other='水彩纸背面的月亮。'
    $at=[DateTimeOffset]::UtcNow.AddMinutes(-3)
    $saved=Invoke-BridgeMethod $workspace WriteDraft @($title,$original,$at.AddMinutes(-1),'own_draft',$null)
    Assert-Case $saved.Item1 'No private edition'
    $chosen=New-BridgeObject PrivateLineDependency @('encounter_draft',(Get-BridgeProperty $saved.Item4 SourceKey),$saved.Item4.Sha256)
    $deps=[Array]::CreateInstance($chosen.GetType(),1)
    $deps.SetValue($chosen.PSObject.BaseObject,0)
    $line=New-BridgeObject 'SessionState+PrivateLine' @('有空再看一眼。',$at,'quiet','')
    Set-BridgeProperty $line Dependencies $deps
    Set-BridgeProperty $line OriginSession (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $line OriginRequest ([guid]::NewGuid().ToString('N'))
    if ($branch -ne 'inherited') { Set-BridgeProperty $line ChosenDraft $chosen }
    if (!$writing) { $null=Invoke-BridgeMethod $workspace WriteDraft @($title,$revised,$at.AddMinutes(1),'own_draft',$null) }
    $null=Invoke-BridgeMethod $workspace WriteDraft @('玻璃球',$other,$at.AddMinutes(1),'own_draft',$null)
    # This archived input is newer than the note but absent from the supplied window.
    $hidden='这是上个会话的雨声。'
    $null=New-ReadingInput $hidden None
    $memory=New-ReadingStore
    $workspace=New-BridgeObject SealedEncounterWorkspace @($root)
    $old='纸条写下之前，码头很吵。'
    $edge='同时刻的输入。'
    $null=Invoke-BridgeMethod $memory AddHistory @('user',$old,'','chat','',$false,$at.AddSeconds(-1),$false)
    $null=Invoke-BridgeMethod $memory AddHistory @('user',$edge,'','chat','',$false,$at,$false)
    $first='灯改成暖色。'
    $second='今晚  不急着递过来。'
    $reply='我把窗户关了。'
    $expected=@()
    if ($branch -eq 'long_only') {
        $long='开头说过想接着写。'+('我沿着海边的小路走到旧码头。'*40)+'末尾又想暂时搁置。'
        Assert-Case ($long.Length -gt 512) 'Long input fixture is too short'
        $null=New-ReadingInput $long None
    } elseif ($branch -notin 'before','no_later') {
        if ($branch -eq 'limit') {
            $null=New-ReadingInput '只留最新三句。' None
            $expected+= '天色已经暗了。'
            $null=New-ReadingInput $expected[0] None
        }
        $null=New-ReadingExchange $first None $reply
        $null=New-ReadingInput $second None
        $expected+=@($first,$second)
    }
    $program=$assembly.GetType('LilithBridge.ParticipationPrompt').GetField('UserText',$members).GetRawConstantValue()
    $context=Invoke-BridgeMethod ParticipationPrompt OwnTimeContext @('这段空闲里有你自己留下的旧稿。',0)
    $snapshot=Invoke-BridgeMethod (New-BridgeObject SessionState) CaptureParticipationSnapshot
    $capture=[QuietDraftWire]::new()
    $capture.Revoke=$branch -eq 'revoked'
    $owner=New-BridgeObject DialogueRequest @($config,'',$null,$program,$null,'ordinary_participation',$false)
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $owner EncounterWorkspace $workspace
    Set-BridgeProperty $owner ReviewCurrentText ''
    foreach ($field in 'IsAutonomousImpulse','IsOrdinaryParticipation','PersonalTime','IsUnpromptedQuiet') {
        Set-BridgeProperty $owner $field $true
    }
    Set-BridgeProperty $owner LineAtStart (New-BridgeObject 'SessionState+LineSlot' @($line))
    Set-BridgeProperty $owner PrivateLinePermission $capture.Permission
    Assert-Case (Get-BridgeProperty $owner CanUseEncounterText) 'No quiet manuscript access'
    $fields=@{action='read_kept'}
    $want=$original
    if ($branch -in 'exact','inherited') { $fields=@{action='read_draft';target=$title;revision=1} }
    if ($branch -eq 'next') { $fields=@{action='read_draft';target=$title;revision=2}; $want=$revised }
    if ($branch -eq 'other') { $fields=@{action='read_draft';target='玻璃球';revision=1}; $want=$other }
    $capture.HoldSecond=$branch -eq 'stale'
    $target=if ($branch -eq 'new_title') { '另一封信' } else { $title }
    $addition='帆上停着一只鸥。'
    $capture.Selections=[string[]]@(
        if ($reading) { New-QuietSelection 'read_page' $fields }
        if ($writing) {
            $write=@{action='write_draft';target=$target;content=$addition}
            if ($branch -in 'continue','unread','stale') { $write.continue_from=1 }
            if ($branch -eq 'quoted') { $write.continue_from='1' }
            New-QuietSelection 'save_page' $write
        }
    )
    $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config))
    $client=New-BridgeObject DeepSeekClient @($capture,$null)
    try {
        $null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
        $task=Invoke-BridgeMethod $client SendAsync @($config,$program,$context,$null,[Threading.CancellationToken]::None,
            $history,$false,$null,$true,$null,$true,'proactive',$owner.Id,$true,$owner,$memory,$null,$snapshot,$null,$null,$null,$null)
        if ($capture.HoldSecond) {
            Assert-Case ($capture.Seen.Task.Wait(8000)) 'No read before competing edit'
            $intervening=Invoke-BridgeMethod $workspace WriteDraft @($title,$revised,$null,'own_draft',$null)
            Assert-Case ($intervening.Item1 -and $intervening.Item4.Revision -eq 2) 'No competing revision'
            $capture.Release.SetResult($true)
        }
        Assert-Case ($task.Wait(10000)) 'No client result'
        $result=$task.GetAwaiter().GetResult()
        $start=$capture.First|ConvertFrom-Json -Depth 64
        $body=$start.messages.content -join ' '
        foreach ($notSent in $original,$other,$revised,$hidden) {
            Assert-Case (!$body.Contains($notSent)) "Unexpected initial material in $branch"
        }
        $material=($start.messages | Where-Object role -eq 'user')[-1].content | ConvertFrom-Json -Depth 30
        Assert-Case ($material.request_kind -ceq 'proactive') 'Wrong request type'
        if ($branch -eq 'long_only') {
            Assert-Case ($long -cin $material.history.text) 'Full long input absent from the actual first packet'
        }
        if ($branch -eq 'limit') { Assert-Case ('只留最新三句。' -cin $material.history.text) 'Oldest input missing from control' }
        foreach ($word in (@($old,$edge)+$expected)) {
            Assert-Case ($word -cin $material.history.text) "Missing seed in projected history in $branch"
        }
        if ($branch -eq 'revoked') {
            Assert-Case ($capture.Calls -eq 1 -and ($result.Error.Length -gt 0 -or $owner.IsCancelled)) 'Revoked selection continued'
            return [ordered]@{case=$branch;packets=1;included=0}
        }
        Assert-Case ($capture.Calls -eq $capture.Selections.Length+1) "Unexpected steps in $branch ($($result.Error))"
        $sent=$capture.Last | ConvertFrom-Json -Depth 64
        $tools=@($sent.messages | Where-Object role -eq 'tool')
        Assert-Case ($tools.Count -eq $capture.Selections.Length -and $result.Text -ceq 'stub') 'Missing result or tool receipt'
        $status=''
        if ($writing) {
            Assert-Case ($tools[-1].tool_call_id -ceq 'save_page') 'Wrong save receipt id'
            $ack=$tools[-1].content | ConvertFrom-Json -Depth 32
            $status=$ack.status
            $disk=New-BridgeObject SealedEncounterWorkspace @($root)
            $versions=@(Invoke-BridgeMethod $disk ListDraftVersions @($false))
            $same=@($versions | Where-Object Name -ceq $title)
            $fresh=@($versions | Where-Object Name -ceq '另一封信')
            Assert-Case ((Invoke-BridgeMethod $disk ReadDraftBody @($title,1)) -ceq $original) 'Original edition changed'
            $savedHere=$branch -in 'continue','no_later'
            $new=$branch -eq 'new_title'
            $expectCount=if ($savedHere -or $branch -eq 'stale') { 2 } else { 1 }
            Assert-Case ($same.Count -eq $expectCount -and $fresh.Count -eq [int]$new) "Wrong persisted versions in $branch"
            if ($savedHere -or $new) {
                $revision=if ($new) { 1 } else { 2 }
                Assert-Case ($ack.status -ceq 'saved' -and $ack.revision -eq $revision -and $ack.name -ceq $target) 'Incorrect write receipt'
                Assert-Case ((Invoke-BridgeMethod $disk ReadDraftBody @($target,$revision)) -ceq $addition) 'Saved body missing'
            } else {
                Assert-Case ($ack.status -cne 'saved') "Wrongly claimed save in $branch"
                if ($branch -in 'unconfirmed','long_only') {
                    Assert-Case ($ack.status -ceq 'not_executed' -and $ack.file_saved -eq $false -and $ack.reason -ceq 'edition_choice_required') 'Missing actionable non-write receipt'
                }
                if ($branch -eq 'stale') {
                    Assert-Case ((Invoke-BridgeMethod $disk ReadDraftBody @($title,2)) -ceq $revised) 'Competing edit was replaced'
                }
            }
            if (!$reading) { return [ordered]@{case=$branch;packets=$capture.Calls;included=0;write=$status} }
        }
        Assert-Case ($tools[0].tool_call_id -ceq 'read_page') 'Invalid read receipt id'
        $page=$tools[0].content | ConvertFrom-Json -Depth 32
        Assert-Case ($page.status -ceq 'ok' -and $page.content -ceq $want -and $page.action -ceq $fields.action) "Wrong page in $branch"
        $has=$null -ne $page.PSObject.Properties['after_note'] -and $null -ne $page.after_note
        $count=0
        if ($branch -eq 'long_only') {
            Assert-Case ($has -and ![string]::IsNullOrWhiteSpace($page.after_note.scope)) 'No indication of later long input'
            Assert-Case ($page.after_note.messages -is [array] -and $page.after_note.messages.Count -eq 0) 'Long input was quoted'
            foreach ($fragment in '开头说过想接着写','我沿着海边的小路','末尾又想暂时搁置') {
                Assert-Case (!$tools[0].content.Contains($fragment)) 'Partial long quotation appeared outside messages'
            }
        } elseif ($branch -in 'kept','exact','limit' -or ($writing -and $branch -ne 'no_later')) {
            Assert-Case $has "No after_note in $branch"
            $count=$page.after_note.messages.Count
            Assert-Case ($count -eq $expected.Count -and ($page.after_note.messages.text -join '|') -ceq ($expected -join '|')) "Wrong player quotes or order in $branch"
            $detail=$page.after_note | ConvertTo-Json -Compress -Depth 12
            foreach ($excluded in $old,$edge,$hidden,$reply,'只留最新三句。',(Get-BridgeProperty $line OriginRequest),$chosen.Id) {
                Assert-Case (!$detail.Contains($excluded)) "Unexpected extra history in $branch"
            }
        } else { Assert-Case (!$has) "Unexpected after_note in $branch" }
        [ordered]@{case=$branch;packets=$capture.Calls;included=$count;write=$status}
    } finally { $owner.Dispose(); $client.Dispose() }
}
if ($ReferenceRoot) {
    foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
    }
}
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('qc-'+[guid]::NewGuid().ToString('N').Substring(0,10))
$prior=$env:LILITH_BRIDGE_DATA_DIR
try {
    $cases=@('other','next','inherited','before','disabled','revoked','kept','exact','limit',
             'unconfirmed','continue','new_title','no_later','unread','stale','quoted','long_only')
    if ($Case) {
        if ($Case -notin $cases) { throw 'Unknown branch' }
        $cases=@($Case)
    }
    $results=@(foreach($branch in $cases) { Test-QuietChanges $branch })
    if ($ReportPath) { $results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
    foreach($row in $results) { Write-Output "PASS $($row.case) requests=$($row.packets) after_note=$($row.included)" }
} finally { $env:LILITH_BRIDGE_DATA_DIR=$prior }
