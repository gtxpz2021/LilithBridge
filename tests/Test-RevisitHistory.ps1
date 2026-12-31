#requires -Version 7.2
# Synthetic exchanges, production writes, reload, review tools and an in-memory HTTP fixture.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),
      [string]$ReferenceRoot='', [string]$ReportPath='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

Add-Type -TypeDefinition @'
using System; using System.Net; using System.Net.Http; using System.Text;
using System.Threading; using System.Threading.Tasks; using System.Linq; using System.Linq.Expressions;
public sealed class RevisitWire : HttpMessageHandler {
    public int Calls;
    public TaskCompletionSource<string>[] Packets = Slots(), Replies = Slots();
    public TaskCompletionSource<object[]> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public object Receipt;
    // The controller normally queues admission on Unity's main thread.
    // Expose the actual arguments to this test's owner thread instead.
    public Delegate Bind(Type type) {
        var invoke = type.GetMethod("Invoke");
        var args = invoke.GetParameters().Select(p=>Expression.Parameter(p.ParameterType)).ToArray();
        var value = invoke.ReturnType.GetGenericArguments()[0];
        Receipt = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(value),
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tell = Expression.Call(Expression.Constant(Admission), Admission.GetType().GetMethod("SetResult"),
            Expression.NewArrayInit(typeof(object),args.Select(p=>Expression.Convert(p,typeof(object)))));
        var wait = Expression.Property(Expression.Constant(Receipt),"Task");
        return Expression.Lambda(type,Expression.Block(tell,wait),args).Compile();
    }
    private static TaskCompletionSource<string>[] Slots() =>
        Array.ConvertAll(new int[4], _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
        int n = Interlocked.Increment(ref Calls) - 1;
        if (n >= Packets.Length) throw new InvalidOperationException("Unexpected continuation");
        Packets[n].SetResult(await request.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        string body = await Replies[n].Task.WaitAsync(TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
        return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
    }
}
'@
function Read-RevisitWire([int]$index) {
    $packet=$wire.Packets[$index].Task
    if ([Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($packet,$task),10000) -ne 0) {
        if ($task.IsCompleted) { throw "Ended before packet $index, error $($task.GetAwaiter().GetResult().Error)" }
        throw "No intercepted request $index"
    }
    $packet.Result | ConvertFrom-Json -Depth 64
}
function Send-RevisitWire([int]$index,[string]$tool,$fields) {
    $call=@{id="step$index";type='function';function=@{name=$tool;arguments=($fields|ConvertTo-Json -Depth 6 -Compress)}}
    $message=@{role='assistant';content='';reasoning_content='';tool_calls=@($call)}
    $body=@{choices=@(@{index=0;finish_reason='tool_calls';message=$message})}|ConvertTo-Json -Depth 10 -Compress
    $wire.Replies[$index].SetResult($body)
}
function Invoke-RevisitWire([bool]$takeAction,[bool]$slim=$true,[bool]$returnToExchange=$false,[bool]$dialogue=$false) {
    $wire=[RevisitWire]::new()
    if ($dialogue) {
        $row=New-ReadingInput '那半拍呢？' None
        $prompt=$row.Text
        $purpose='dialogue'
        $config.ReviewContextSlimSchema=$slim
        $owner=New-BridgeObject DialogueRequest @($config,$row.EventId,$null,$prompt,$null,$purpose,$false)
        Set-BridgeProperty $owner ReviewStore $memory
        Set-BridgeProperty $owner ReviewDataRoot $root
        Set-BridgeProperty $owner ReviewConfigRoot $root
        Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        Set-BridgeProperty $owner ReviewHandoff (New-BridgeObject ReviewHandoff)
    } else {
        $prompt=''
        $purpose='proactive'
        $owner=New-RevisitOwner $slim $true
    }
    $client=New-BridgeObject DeepSeekClient @($wire,$null)
    try {
        $binding=$owner.GetType().GetProperty('RevisitAction',$members)
        $binding.SetValue($owner,$wire.Bind($binding.PropertyType))
        $null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
        $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config))
        $task=Invoke-BridgeMethod $client SendAsync @($config,$prompt,'',$null,[Threading.CancellationToken]::None,
            $history,$false,$null,$true,$null,$true,$purpose,$owner.Id,$dialogue,$owner,$memory,$null,$null,$null,$null,$null,$null)
        $start=Read-RevisitWire 0
        Assert-Case ('review_context' -cin $start.tools.function.name -and ($dialogue -or 'revisit_thought' -cnotin $start.tools.function.name)) 'Bad initial menu'
        Assert-Case (!(($start.messages.content -join ' ').Contains($why1))) 'Injected purpose'
        $find=if ($slim) { @{scope='my_thoughts';question='想翻一下笔记。'} } else { @{mode='thought';question='想翻一下笔记。'} }
        Send-RevisitWire 0 review_context $find
        $dir=Read-RevisitWire 1
        Assert-Case (($dialogue -or 'revisit_thought' -cnotin $dir.tools.function.name) -and @(Invoke-BridgeMethod $owner RevisitActionOffer).Count -eq 0) 'Directory granted an action'
        $raw=($dir.messages|Where-Object role -eq 'tool').content
        Assert-Case (!$raw.Contains($why1)) 'Directory included the submission'
        $directory=$raw | ConvertFrom-Json -Depth 64
        $new=$directory.records | Where-Object revision -eq 2
        $pick=$new.revisits | Where-Object this_record -eq 'written'
        $menu=$dir.tools.function | Where-Object name -eq 'review_context'
        foreach ($name in $pick.read_with.PSObject.Properties.Name) {
            Assert-Case ($name -cin $menu.parameters.properties.PSObject.Properties.Name) "Not in the menu $name"
        }
        foreach ($required in $menu.parameters.required) {
            Assert-Case ($required -cin $pick.read_with.PSObject.Properties.Name) "Missing $required"
        }
        Send-RevisitWire 1 review_context $pick.read_with
        $compare=Read-RevisitWire 2
        $received=@($compare.messages|Where-Object role -eq 'tool')
        Assert-Case (($received.tool_call_id -join ',') -ceq 'step0,step1') 'Tool order changed'
        $view=$received[1].content|ConvertFrom-Json -Depth 64
        Assert-Case ($view.status -ceq 'ok' -and $view.initiation.submitted_reason -ceq $why1 -and
            ($view.records.text -join '') -ceq ($first+$second)) 'Returned locator did not deliver pair and reason'
        Assert-Case ($start.messages[0].content -ceq $dir.messages[0].content -and $dir.messages[0].content -ceq $compare.messages[0].content) 'Static prefix changed'
        if ($dialogue) {
            Assert-Case ($null -eq $view.initiation.open_exchange_with) 'No budget remaining to open an exchange'
            foreach ($record in $view.records) {
                Assert-Case ($null -eq $record.read_record_with -and $null -eq $record.other_revisits) 'Offered unavailable continuation'
            }
        }
        $offer=@(Invoke-BridgeMethod $owner RevisitActionOffer)
        Assert-Case ('revisit_thought' -cin $compare.tools.function.name -and $offer.Count -eq 1 -and
            $offer[0].VisibleText -ceq $second) 'Did not offer exactly the active note'
        $step=2
        if ($returnToExchange) {
            Send-RevisitWire 2 review_context $view.initiation.open_exchange_with[0]
            $step=3
            $returned=Read-RevisitWire 3
            $exchange=($returned.messages|Where-Object role -eq 'tool'|Where-Object tool_call_id -eq 'step2').content
            Assert-Case ($exchange.Contains($later[0].Text)) 'Selected exchange was not delivered'
        }
        if ($takeAction) {
            Send-RevisitWire 2 revisit_thought @{target='#1';reason=$why3}
            $slot=$wire.Admission.Task
            $wait=[Threading.Tasks.Task[]]@($slot,$task,$wire.Packets[3].Task)
            Assert-Case ([Threading.Tasks.Task]::WaitAny($wait,5000) -eq 0) 'No admission callback'
            $accepted=$slot.Result
            Assert-Case ($accepted[3].Invoke() -and $accepted[1] -ceq 'step2' -and (Get-BridgeProperty $accepted[0] OwnTime)) 'Wrong source or owner'
            Assert-Case ($accepted[0].Target.EventId -ceq (Get-RevisitNote 2).EventId -and $accepted[0].Reason -ceq $why3) 'Action chose wrong note'
            Assert-Case ($later[0].EventId -cin $accepted[2].Dependencies.Id) 'Lost the first reason footprint'
            $job=Submit-Revisit $accepted[0] $accepted[2] '' -Pending -Request $owner.Id -Tool $accepted[1]
            $wire.Receipt.SetResult((New-BridgeObject ThoughtRevisitReceipt @('accepted','fixture',$job.RequestId)))
            $step=3
            $ack=Read-RevisitWire $step
            $result=($ack.messages|Where-Object role -eq 'tool'|Where-Object tool_call_id -eq 'step2').content|ConvertFrom-Json
            Assert-Case ($result.status -ceq 'accepted' -and !$result.completed) 'Acceptance misreported as completion'
        }
        $text=if ($dialogue) {'弹一遍吧。'} else {'{"text":""}'}
        $end=@{choices=@(@{index=0;finish_reason='stop';message=@{role='assistant';content=$text}})}|ConvertTo-Json -Compress -Depth 5
        $wire.Replies[$step].SetResult($end)
        $answer=$task.GetAwaiter().GetResult()
        Assert-Case (!$answer.Error -and $wire.Calls -eq ($step+1)) "Unexpected wire finish $($answer.Error)"
        if (!$takeAction) {
            Assert-Case (!$wire.Admission.Task.IsCompleted -and (Invoke-BridgeMethod $memory LoadReflectionWindow).LastRevisitCompletion.OperationId -ceq $unchanged) 'Comparison scheduled a rewrite'
        } else {
            $op=Complete-Revisit $job $third
            Assert-Case ($op -ceq $job.RequestId -and (Get-RevisitNote 3).Text -ceq $third) 'Third edition missing'
        }
        [ordered]@{purpose=$purpose;slim=$slim;acted=$takeAction;exchange=$returnToExchange;packets=$wire.Calls;prefixUnchanged=$true;reasonInDirectory=$false;readReturnedLocator=$true;offeredRevision=2}
    } finally { $owner.Dispose();$wire.Dispose() }
}

function Get-RevisitNote([int]$revision) {
    $rows=@($memory.GetType().GetField('_reflectionNotes',$members).GetValue($memory) | Where-Object Revision -eq $revision)
    Assert-Case ($rows.Count -eq 1) "Missing edition $revision"
    $rows[0]
}

function New-RevisitNote([string]$text,$previous) {
    $row=New-BridgeObject ReflectionNoteProposal
    $row.Text=$text
    $row.SourceEventIds=[string[]]@($opening[0].EventId)
    if ($previous) { $row.Revises=$previous.EventId }
    $row
}

function New-RevisitSeed {
    $capture=$memory.GetType().GetMethods($members) | Where-Object { $_.Name -eq 'CaptureReflectionRequest' -and $_.GetParameters().Count -eq 1 }
    $basis=$capture.Invoke($memory,@($null))
    $proposal=New-RevisitNote $first $null
    [object[]]$fields=@($proposal.PSObject.BaseObject,$basis.PSObject.BaseObject,$null)
    $applied=$memory.GetType().GetMethod('ApplyNoteCore',$members).Invoke($memory,$fields)
    Assert-Case $applied "Seed failed $($fields[2])"
}

function Get-RevisitProof($turns) {
    $empty=[Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    Invoke-BridgeMethod $memory CaptureReflectionReasonSources @($turns,$empty,$null,$false)
}

function Submit-Revisit($choice,$basis,[string]$newText,[string]$userId='', [switch]$Separate, [switch]$Settle, [switch]$Pending, [string]$Request=[guid]::NewGuid().ToString('N'), [string]$Tool='offline_call') {
    $op=[guid]::NewGuid().ToString('N')
    $main=Invoke-BridgeMethod $memory MainRevisitInvocation @($choice,$Request,$userId,$Tool,$basis)
    [object[]]$argsIn=@($op.PSObject.BaseObject,$main.PSObject.BaseObject,$null)
    $job=$memory.GetType().GetMethod('CaptureExplicitRevisitRequest',$members).Invoke($memory,$argsIn)
    Assert-Case ($null -ne $job) "Capture failed $($argsIn[2])"
    Assert-Case (Invoke-BridgeMethod $memory BeginExplicitRevisitWork @($cursor,$job)) 'Cannot stage a real revisit'
    if ($Pending) { return $job }
    Complete-Revisit $job $newText -Separate:$Separate -Settle:$Settle
}
function Complete-Revisit($job,[string]$newText,[switch]$Separate,[switch]$Settle) {
    $op=$job.RequestId
    $response=New-BridgeObject ReflectionResult
    if ($newText -or $Settle) {
        $previous=@($job.Notes)+@($job.Settled)
        Assert-Case ($previous.Count -eq 1) 'Expected one target'
        $response.Note=New-RevisitNote $newText $previous[0]
        if ($Separate -or $Settle) { $response.Note.Revises='' }
        if ($Settle) { $response.Note.Settles=$previous[0].EventId; $response.Note.SettleReason='这页先放下。' }
    }
    Assert-Case (Invoke-BridgeMethod $memory SaveReflectionResponse @($cursor,$job,$response)) 'Acceptance failed'
    [object[]]$finish=@($cursor.PSObject.BaseObject,$null)
    $finished=$memory.GetType().GetMethod('ResumeExplicitRevisit',$members).Invoke($memory,$finish)
    Assert-Case $finished "Commit failed $($finish[1])"
    $done=(Invoke-BridgeMethod $memory LoadReflectionWindow).LastRevisitCompletion
    $expected=if ($newText -or $Settle) {'completed_with_output'} else {'completed_no_output'}
    Assert-Case ($done.Outcome -ceq $expected -and $done.OperationId -ceq $op) "Unexpected result $($done.Outcome) $($done.Reason)"
    $op
}

function Invoke-RevisitFixture([int]$revision,[string]$why,[string]$newText,[switch]$Quiet,[switch]$Separate,[switch]$Settle) {
    $target=Get-RevisitNote $revision
    $identity=Invoke-BridgeMethod $memory CaptureExplicitRevisitTarget @($target.EventId)
    $choice=New-BridgeObject ThoughtRevisitChoice @($identity,$why)
    $list=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),(2+[int]$Quiet.IsPresent))
    $list.SetValue($target.PSObject.BaseObject,0)
    $list.SetValue($later[0],1)
    if ($Quiet) {
        $list.SetValue($later[1],2)
        Set-BridgeProperty $choice OwnTime $true
        Set-BridgeProperty $choice ExchangeIds ([string[]]@($later[0].EventId,$later[1].EventId))
        $userId=''
    } else {
        Set-BridgeProperty $choice IncludeCurrentMessage $true
        $userId=$later[0].EventId
    }
    Submit-Revisit $choice (Get-RevisitProof $list) $newText $userId -Separate:$Separate -Settle:$Settle
}

function New-RevisitOwner([bool]$slim=$true,[bool]$quiet=$false) {
    $config.ReviewContextSlimSchema=$slim
    $id=if ($quiet) {''} else {$later[0].EventId}
    $purpose=if ($quiet) {'proactive'} else {'dialogue'}
    $owner=New-BridgeObject DialogueRequest @($config,$id,$null,'',$null,$purpose,$false)
    if ($quiet) {
        foreach ($key in 'IsAutonomousImpulse','PersonalTime','IsOrdinaryParticipation') { Set-BridgeProperty $owner $key $true }
    }
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $owner
}
function Convert-RevisitLocator($owner,$locator,[bool]$permit=$true) {
    $raw=$locator|ConvertTo-Json -Depth 8 -Compress
    [object[]]$fields=@($raw.PSObject.BaseObject,$owner.PSObject.BaseObject,$null,$null)
    $ok=$parser.Invoke($null,$fields)
    Assert-Case ($ok -eq $permit) "Locator expectation mismatch $raw $($fields[3])"
    if ($ok) { return $fields[2] }
}
function Read-RevisitPage([string]$op) {
    Invoke-BridgeMethod $memory ReadRevisit @($op,$options,'',$config)
}
function Get-RevisitView($owner,$page) {
    Invoke-BridgeMethod DeepSeekClient RevisitReadJson @($page,$owner) | ConvertFrom-Json -Depth 64
}
function Get-RevisitDirectory($owner) {
    $dir=Invoke-BridgeMethod $memory ReadThoughts @('','',$options,'',$config)
    Assert-Case ($dir.Status -ceq 'ok') "Directory unavailable $($dir.Reason)"
    $raw=Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($dir,$owner)
    Assert-Case (!$raw.Contains($why1) -and !$raw.Contains($why2)) 'Directory leaked a reason'
    ($raw|ConvertFrom-Json -Depth 64)
}
function Read-RevisitFromDirectory($owner) {
    $directory=Get-RevisitDirectory $owner
    $item=$directory.records | Where-Object revision -eq 2
    Assert-Case ($item.text -ceq $second) 'Wrong new note'
    $choice=$item.revisits | Where-Object this_record -ceq 'written'
    $lookup=Convert-RevisitLocator $owner $choice.read_with
    Assert-Case ($lookup.Mode -ceq 'revisit' -and $lookup.RevisitId -ceq $changed) 'Directory opened another operation'
    $view=Get-RevisitView $owner (Read-RevisitPage $lookup.RevisitId)
    Assert-Case ($view.records.Count -eq 2 -and $view.records[0].text -ceq $first -and $view.records[1].text -ceq $second) 'Pair did not survive'
    Assert-Case ($view.records[1].revised_this_target -and !$view.records[0].revised_this_target) 'Missing verified revision'
    Assert-Case ($view.initiation.submitted_reason -ceq $why1 -and $view.initiation.reason_basis -ceq 'partially_tracked') 'Wrong or overclaimed reason'
    Assert-Case ($view.initiation.target_state_then -ceq 'active' -and $view.records[0].lifecycle -ceq 'superseded') 'Rewrote the past'
    $speech=Convert-RevisitLocator $owner $view.initiation.open_exchange_with[0]
    Assert-Case ($speech.Mode -ceq 'message') 'Carried conversation is unreachable'
    $other=Convert-RevisitLocator $owner $view.records[1].other_revisits[0].read_with
    Assert-Case ($other.RevisitId -ceq $unchanged) 'No way back to the no-output visit'
    $again=Get-RevisitView $owner (Read-RevisitPage $other.RevisitId)
    Assert-Case ($again.initiation.submitted_reason -ceq $why2 -and $again.records.Count -eq 1 -and
        $again.initiation.when -ceq '独处时' -and $again.revisit.outcome -ceq 'completed_no_output') 'No-output invented an edition'
    $view
}

$first='他在我独奏前把拍子放慢了，可能怕我跟不上。'
$second='他在给我让位置。可我想抢进来，等他也跟着跑快一点。'
$third='下回我自己先停一拍，听听他接哪一句。'
$why1='我一直把那半拍当成照顾。想再听听，那里是不是留给我的空位。'
$why2='如果是他自己想慢下来呢？'
$why3='前两回我都在猜他为什么慢。我想换一边试试。'
$root=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('reread-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -Path $root -ItemType Directory
$env:LILITH_BRIDGE_DATA_DIR=$root
if ($ReferenceRoot) {
    foreach ($name in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Join-Path $ReferenceRoot $name))
    }
}
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$null=Invoke-BridgeMethod DataPaths ResetCacheForTests
Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Fixture not isolated'
$config=New-BridgeObject BridgeConfig
$config.DataDirectory=$root
$config.ApiKey='offline-only'
$config.BaseUrl='http://127.0.0.1:1'
$config.ModelProvider='deepseek'
$config.DialogueThinkingMode='high'
$config.ReviewContextMode='on_demand'
# Match the Mono client harness in Test-EditionWire on PowerShell.
$config.B1MaterialPresentation='json'
$config.HistoryArrangementMode='preserve_turns'
$config.DialogueAutoThinkingEnabled=$false
$config.HistoryWindowInMessages=$true
$config.DialogueSourceEnvelopeEnabled=$true
$config.RuntimeContextSeparateMessage=$true
foreach ($key in 'TraceEnabled','SemanticRecallEnabled','VisionEnabled','PreviousStoryEnabled','ExperimentalPublicFinalStream','EmbodiedRoomEnabled','EmbodiedCodeEnabled') { $config.$key=$false }
foreach ($key in 'ReviewContextSlimSchema','PreviousSessionOnDemandEnabled','DialogueNativeToolsEnabled','MemoryDerivedWriteEnabled','ExperienceArchiveEnabled','LongTermMemoryEnabled','ReflectionEnabled','RevisitThoughtToolEnabled','EmbodiedVerbsEnabled','EmbodiedIdleLifeEnabled','ProactiveScopedReadEnabled') { $config.$key=$true }
@{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl};memory=@{}} | ConvertTo-Json |
    Set-Content -LiteralPath "$root/config.json" -Encoding utf8
$null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
$null=Invoke-BridgeMethod ConfigStore Publish @($config)
$parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) | Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
$options=New-BridgeObject ChatHistoryReadOptions @('focus','',0,0,'',700,'')
$memory=New-ReadingStore
$cursor=New-BridgeObject ReflectionWindowCursor
Assert-Case (Invoke-BridgeMethod $memory InitializeReflectionWindow @($cursor,$true)) 'Cursor failed'
$opening=New-ReadingExchange '到了你那一段，我慢了半拍。' None '我可没掉队。'
New-RevisitSeed
$later=New-ReadingExchange '等你抢进来呀。你一抢我就知道怎么接。' None '那我可要往前挤了。'
$changed=Invoke-RevisitFixture 1 $why1 $second
$journalPath=Join-Path $root 'v4-reflection-window.json'
$legacy=[Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($journalPath))
$null=$legacy['LastRevisitCompletion'].AsObject().Remove('ResultVersions')
Assert-Case ($legacy['ModelRequestSerial']['reader'].ToString() -ceq 'reflection-main-revisit-origin-v1') 'Premature history barrier'
[IO.File]::WriteAllText($journalPath,$legacy.ToJsonString())
$legacyPair=Get-RevisitView (New-RevisitOwner) (Read-RevisitPage $changed)
Assert-Case ($legacyPair.result_binding -and $legacyPair.initiation.submitted_reason -ceq $why1) 'Could not read old receipt'
Assert-Case (Invoke-BridgeMethod $memory SaveReflectionWindow @((Get-BridgeProperty $cursor DurableSnapshot))) 'Could not restore fixture'
$unchanged=Invoke-RevisitFixture 2 $why2 '' -Quiet
$memory=New-ReadingStore
$cursor=New-BridgeObject ReflectionWindowCursor
Assert-Case (Invoke-BridgeMethod $memory InitializeReflectionWindow @($cursor,$true)) 'Journal failed to reload'
Assert-Case ((Get-Content -LiteralPath $journalPath -Raw -Encoding utf8|ConvertFrom-Json -Depth 64).ModelRequestSerial.reader -ceq 'reflection-revisit-history-v1') 'Missing old reader protection'
$owner=New-RevisitOwner
$pair=Read-RevisitFromDirectory $owner
$full=New-RevisitOwner $false
$null=Read-RevisitFromDirectory $full
$config.ReviewContextSlimSchema=$true
Write-Output 'PASS committed + reread without output + reloaded both schemas'
$wires=@(Invoke-RevisitWire $false $true $false $true; Invoke-RevisitWire $false $false; Invoke-RevisitWire $false; Invoke-RevisitWire $false $true $true; Invoke-RevisitWire $true)
Write-Output 'PASS production wire read and optional action'

# Walk backwards from the third edition using actual returned link objects.
$memory=New-ReadingStore
$cursor=New-BridgeObject ReflectionWindowCursor
Assert-Case (Invoke-BridgeMethod $memory InitializeReflectionWindow @($cursor,$true)) 'Third edition reload failed'
$owner=New-RevisitOwner
$dir=Get-RevisitDirectory $owner
$latest=$dir.records | Where-Object revision -eq 3
$open3=Convert-RevisitLocator $owner $latest.revisits[0].read_with
$three=Get-RevisitView $owner (Read-RevisitPage $open3.RevisitId)
Assert-Case ($three.initiation.submitted_reason -ceq $why3 -and ($three.records.text -join '|') -ceq "$second|$third") 'Third visit cannot be reconstructed'
$open2=Convert-RevisitLocator $owner ($three.records[0].other_revisits|Where-Object this_record -eq 'written').read_with
$reopened=Read-RevisitPage $open2.RevisitId
$two=Get-RevisitView $owner $reopened
Assert-Case ($two.initiation.submitted_reason -ceq $why1 -and ($two.records.text -join '|') -ceq "$first|$second") 'Second visit was replaced by latest'
$other=New-RevisitOwner
$null=Convert-RevisitLocator $other $latest.revisits[0].read_with $false
$null=Convert-RevisitLocator $owner @{scope='my_thoughts';question='旧事';ref=('revisit:'+$latest.history_ref)} $false
$null=Convert-RevisitLocator $owner @{scope='my_thoughts';question='旧事';ref=$latest.revisits[0].read_with.ref;query='错页'} $false
$null=Convert-RevisitLocator $owner @{scope='my_thoughts';ref=$latest.revisits[0].read_with.ref} $false
$use=[Func[bool]]{$true}
Assert-Case (Invoke-BridgeMethod $memory TryUseRevisitRead @($reopened,'',$config,$use)) 'Good replay invalidated'
$sliced=Invoke-BridgeMethod MemoryStore ProjectRevisitRead @($reopened,3)
Assert-Case (Invoke-BridgeMethod $memory TryUseRevisitRead @($sliced,'',$config,$use)) 'Projected read no longer valid'
$some=Get-RevisitView $owner $sliced
Assert-Case ($some.records[0].text.Length -eq 3 -and $some.records[1].text.Length -eq 3) 'Incomplete projection'
$complete=Convert-RevisitLocator $owner $some.records[1].read_record_with
$whole=Invoke-BridgeMethod $memory ReadThoughts @('',$complete.ThoughtVersion,$complete.HistoryOptions,'',$config)
Assert-Case ($whole.Items[0].Text -ceq $second) 'No route to the full note'
$config.LongTermMemoryEnabled=$false
Assert-Case (!(Invoke-BridgeMethod $memory TryUseRevisitRead @($reopened,'',$config,$use))) 'Memory disabled but still visible'
$config.LongTermMemoryEnabled=$true
$forged=Get-RevisitNote 2
try {
    $forged.Text='这行被换过。'
    $invalid=Read-RevisitPage $changed
    Assert-Case ($invalid.Items.Count -eq 1 -and $invalid.Items[0].Text -ceq $first) 'Changed result reused by id'
    $noTarget=Read-RevisitPage $open3.RevisitId
    Assert-Case ($null -eq (Get-BridgeProperty $noTarget Purpose) -and $noTarget.Items.Count -eq 1) 'Changed target retained the reason'
} finally { $forged.Text=$second }
$notFound=Read-RevisitPage ('x'*32)
Assert-Case (!$notFound.Completion -and $notFound.Items.Count -eq 0) 'Unknown operation opened another one'
$private=New-BridgeObject PrivateLineDependency @('revisit_purpose',$changed,(Invoke-BridgeMethod MemoryStore RevisitPurposeFingerprint @($reopened.Completion)))
Assert-Case ((Invoke-BridgeMethod $memory EvaluatePrivateLineDependency @($private)).Validity.ToString() -ceq 'Valid') 'Purpose unavailable before restriction'
Write-Output 'PASS two hops backwards, partial read, owner and permission checks'

# Separate products and settlements are not revisions, even with the same operation id.
$newer=New-ReadingExchange '第三段别用力。' None '第三段我要换把琴。'
$former=$later
$later=$newer
$separate=Invoke-RevisitFixture 3 '先把弓法单独记下。' '第三段的空弦会响很久。' -Quiet -Separate
$side=Get-RevisitView $owner (Read-RevisitPage $separate)
Assert-Case ($side.records.Count -eq 2 -and !$side.records[1].revised_this_target -and $side.records[1].revision -eq 1) 'Sibling was called a revision'
$settled=Invoke-RevisitFixture 3 '这回先到这里。' '' -Quiet -Settle
$closed=Get-RevisitView $owner (Read-RevisitPage $settled)
Assert-Case ($closed.records.Count -eq 1 -and $closed.records[0].settled_by_this_operation -and
    $closed.records[0].lifecycle -ceq 'settled' -and $closed.initiation.target_state_then -ceq 'active') 'Settling was lost'
$reopenedFromClosed=Invoke-RevisitFixture 3 '又听了一遍。' '我想把琴收起来，先试试用手拍。' -Quiet
$four=Get-RevisitView $owner (Read-RevisitPage $reopenedFromClosed)
Assert-Case ($four.records[1].revision -eq 4 -and $four.initiation.target_state_then -ceq 'settled') 'Reopening a settled note rewrote the old status'
Write-Output 'PASS separate note, settlement and subsequent reopening'

# The later exchange is part of the reasons only, not part of the editions' declared evidence.
$before=Read-RevisitPage $changed
$beforeDir=Invoke-BridgeMethod $memory ReadThoughts @('','',$options,'',$config)
$command=New-ReadingInput '限制提及：等你抢进来' None
$receipt=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($command)
Assert-Case $receipt.Succeeded 'Could not restrict the supporting input'
Assert-Case (!(Invoke-BridgeMethod $memory TryUseRevisitRead @($before,'',$config,$use))) 'Revoked reason replayed'
$masked=Read-RevisitPage $changed
$maskedJson=Invoke-BridgeMethod DeepSeekClient RevisitReadJson @($masked,$owner)
Assert-Case (!$maskedJson.Contains($why1) -and $masked.Items.Count -eq 2) 'Withheld reason removed independent texts or leaked'
Assert-Case ((Invoke-BridgeMethod $memory EvaluatePrivateLineDependency @($private)).Validity.ToString() -cne 'Valid') 'Private line bypassed restriction'
$delete=New-ReadingInput ('删除记忆：'+$former[0].Text) None
$receipt=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($delete)
Assert-Case $receipt.Succeeded 'Physical deletion failed'
$journal=Get-Content -LiteralPath "$root/v4-reflection-window.json" -Raw -Encoding utf8 | ConvertFrom-Json -Depth 64
$ids=@($journal.EarlierRevisits.OperationId)+@($journal.LastRevisitCompletion.OperationId)
Assert-Case ($changed -cnotin $ids -and $unchanged -cnotin $ids -and $open3.RevisitId -cnotin $ids -and $separate -cin $ids) 'Purge erased wrong receipts'
Assert-Case (!(Invoke-BridgeMethod $memory TryUseThoughtRead @($beforeDir,'',$config,$use))) 'Directory with a purged link replayed'
Assert-Case (!(Read-RevisitPage $changed).Completion) 'Purged operation reopened'
Assert-Case ((Invoke-BridgeMethod $memory EvaluatePrivateLineDependency @($private)).Validity.ToString() -ceq 'PermanentlyInvalidated') 'Purged purpose lived on'
$null=Invoke-RevisitFixture 4 '换一个节拍。' '' -Quiet
Assert-Case (!(Read-RevisitPage $changed).Completion) 'A stale live cursor restored the deleted purpose'
Write-Output 'PASS revocation, selective purge and live cursor'

for ($i=0;$i -lt 8;$i++) { $keep=Invoke-RevisitFixture 4 ("换节拍 $i") '' -Quiet }
$reloaded=Invoke-BridgeMethod $memory LoadReflectionWindow
Assert-Case ($reloaded.EarlierRevisits.Length -eq 7 -and $reloaded.LastRevisitCompletion.OperationId -ceq $keep) 'Unexpected retention'
Assert-Case (!(Read-RevisitPage $separate).Completion) 'Expired locator silently fell back'
Assert-Case ((Get-RevisitNote 2).Text -ceq $second) 'Receipt expiry erased a note'
Write-Output 'PASS bounded retention with original notes preserved'

if ($ReportPath) {
    [ordered]@{
        sha256=(Get-FileHash -LiteralPath $AssemblyPath -Algorithm SHA256).Hash
        fixture='合奏，合成素材，所有选择与后台回包由测试给定'
        live_api_calls=0;wire=$wires
        changed=[ordered]@{why=$pair.initiation.submitted_reason;before=$pair.records[0].text;after=$pair.records[1].text}
        same=[ordered]@{why=$why2;outcome='completed_no_output'}
        changed_again=[ordered]@{why=$three.initiation.submitted_reason;after=$three.records[1].text}
        scenarios=@('restart','slim','full','exchange_locator','short_ref_boundary','no_write','revision','unlinked_new_note','settle','reopen','slice','revoke','delete','private_line','expiry')
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8
}
