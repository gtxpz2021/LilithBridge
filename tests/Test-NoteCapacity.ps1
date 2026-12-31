#requires -Version 7.2
# Synthetic data and a controlled save callback. No provider, vector worker, game or inbox.
param([Parameter(Mandatory)][string]$AssemblyPath, [Parameter(Mandatory)][string]$ReferenceRoot,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(), [string]$ReportPath)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$dll=(Resolve-Path -LiteralPath $AssemblyPath).Path
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('cap-'+[guid]::NewGuid().ToString('N').Substring(0,12))
$null=New-Item -ItemType Directory -Path $run
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$cases=[Collections.Generic.List[string]]::new()

function Set-CapacityField($name,$value) {
    if($null -ne $value){$value=$value.PSObject.BaseObject}
    $type.GetField($name,$members).SetValue($controller,$value)
}
function Restore-CapacityQueue {
    $pending.Clear()
    $script:papers=New-BridgeObject PaperTraceStore @($root)
    Set-CapacityField '_paperTraces' $papers
    $session.PaperTraces=$papers
    $null=Invoke-BridgeMethod $controller RestorePendingPapers
    $disk=@(Invoke-BridgeMethod $papers GetPendingSnapshot)
    Assert-Case ($disk.Count -eq $pending.Count) 'Restore truncated the queue'
    for ($i=0;$i -lt $disk.Count;$i++) {
        Assert-Case ($disk[$i].Id -ceq $pending[$i].PersistedId -and
            $disk[$i].AwaitingReview -eq (Get-BridgeProperty $pending[$i] AwaitingReview)) 'Restore changed order or state'
    }
}
function New-CapacityFixture([string]$name,[int]$limit) {
    $script:root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Wrong data root'
    $script:config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    foreach($key in 'TraceEnabled','SemanticRecallEnabled','VisionEnabled','NoteSupplementNotifyNativeInbox','EmbodiedVerbsEnabled','EmbodiedRoomEnabled','EmbodiedCodeEnabled'){$config.$key=$false}
    $config.ReviewContextMode='on_demand'
    $config.NoteSupplementEnabled=$true
    $config.NoteSupplementCooldownSeconds=180
    $config.NoteSupplementMaxUnread=$limit
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $script:memory=New-ReadingStore
    $script:controller=[Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    [GC]::SuppressFinalize($controller)
    $script:session=New-BridgeObject SessionState
    $script:pending=[Activator]::CreateInstance($type.GetField('_pendingPaperTexts',$members).FieldType)
    Set-CapacityField '_pendingPaperTexts' $pending
    Set-CapacityField '_sessionState' $session
    Set-CapacityField '_memory' $memory
    Set-CapacityField '_config' $config
    Set-CapacityField '_lastAiNoteAt' ([single]0)
    Set-CapacityField '_nextPaperSaveRetryAt' ([single]::NegativeInfinity)
    $script:clock=[single]1
    $script:saves=[Collections.Generic.List[string]]::new()
    Set-BridgeProperty $controller PaperClockForTests ([Func[single]]{return $script:clock})
    Set-BridgeProperty $controller PaperNativeSaveForTests ([Func[string,bool,string]]{param($body,$notify)
        $script:saves.Add($body)
        return ('stub-'+$script:saves.Count+'.png')
    })
    Restore-CapacityQueue
}
function Add-CapacityReply([string]$text) {
    $reply=New-BridgeObject ApiResult
    $reply.NoteSupplement.Add($text)
    $null=Invoke-BridgeMethod $controller TryDeliverReplyPaper @($reply,'reply')
}
function Invoke-CapacityTick {
    $script:clock=[single]($script:clock+181)
    $null=Invoke-BridgeMethod $controller TryDeliverPendingPaper
}
function Set-CapacityChoice([object[]]$items,[string[]]$remove=@(),[string[]]$release=@()) {
    $expected=[Array]::CreateInstance($assembly.GetType('LilithBridge.PendingPaperRecord'),$items.Count)
    for ($i=0;$i -lt $items.Count;$i++) {$expected.SetValue($items[$i].PSObject.BaseObject,$i)}
    Invoke-BridgeMethod $papers TryDecidePending @($expected,$remove,$release)
}
function Suspend-CapacityQueue([int]$count) {
    $inputTurn=New-ReadingInput '傍晚下起雨了。' None
    $owner=New-BridgeObject DialogueRequest @($config,$inputTurn.EventId,$null,$inputTurn.Text,$null,'dialogue',$false)
    try {
        Set-BridgeProperty $owner ReviewCurrentText $inputTurn.Text
        Set-BridgeProperty $owner ReviewDataRoot $root
        Set-BridgeProperty $owner ReviewConfigRoot $root
        Set-BridgeProperty $owner ReviewStore $memory
        Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        Set-BridgeProperty $owner PaperTraces $papers
        Set-CapacityField '_activeDialogue' $owner
        $null=Invoke-BridgeMethod $controller PreparePendingNotes @($owner)
        $review=Get-BridgeProperty $owner PendingNotes
        Assert-Case ($review -and (Invoke-BridgeMethod $review SourcesAllowed)) 'Missing pending review'
        $offer=$review.GetType().GetField('Items',$members).GetValue($review)
        Assert-Case ($offer.Length -eq $count -and $offer.AwaitingReview -notcontains $false) 'Incomplete offer'
    } finally {
        Set-CapacityField '_activeDialogue' $null
        $owner.Dispose()
    }
    Restore-CapacityQueue
}
function Add-CapacityParent([string]$text) {
    $record=Invoke-BridgeMethod $papers RecordDelivered @($text,'','reply',$null,'','',$plain)
    Invoke-BridgeMethod PaperRevisionTarget From @($record)
}

try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    foreach($ref in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath "$ReferenceRoot/$ref").Path)
    }
    $assembly=[Reflection.Assembly]::LoadFrom($dll)
    $type=$assembly.GetType('LilithBridge.BridgeController',$true)
    $plain=Invoke-BridgeMethod PersistedPaperSourceProof NoHistory
    New-CapacityFixture slots 0
    1..6 | ForEach-Object {Add-CapacityReply "旧稿$_"}
    $first=@(Invoke-BridgeMethod $papers GetPendingSnapshot)
    Assert-Case ($first.Count -eq 5 -and $pending.Count -eq 5 -and !$saves.Count) 'Six ready notes accepted'
    Assert-Case ($null -eq (Invoke-BridgeMethod $papers EnqueuePending @('多余','reply','',$null,$plain))) 'Store allowed ready overflow'
    $cases.Add('five-ready')
    Suspend-CapacityQueue 5
    1..5 | ForEach-Object {Add-CapacityReply "新稿$_"}
    Assert-Case ($pending.Count -eq 10 -and !$saves.Count) 'Held queue denied arrivals'
    Restore-CapacityQueue
    $ten=@(Invoke-BridgeMethod $papers GetPendingSnapshot)
    Assert-Case (($ten[0..4].Id -join ',') -ceq ($first.Id -join ',') -and $ten[9].Text -ceq '新稿5') 'Lost earlier papers'
    Assert-Case (!(Set-CapacityChoice @($ten[0]) @() @($ten[0].Id))) 'Resume ignored later arrivals'
    $cases.Add('five-held-five-ready-reload')
    Suspend-CapacityQueue 10
    $ten=@(Invoke-BridgeMethod $papers GetPendingSnapshot)
    $before=(Get-FileHash -LiteralPath "$root/v4-ai-papers.json").Hash
    Add-CapacityReply '第十一张'
    Assert-Case ($null -eq (Invoke-BridgeMethod $papers EnqueuePending @('多余','reply','',$null,$plain))) 'Storage overflow'
    Assert-Case (!(Set-CapacityChoice $ten @($ten[9].Id) $ten[0..5].Id)) 'Six resumed at once'
    Assert-Case ($pending.Count -eq 10 -and (Get-FileHash -LiteralPath "$root/v4-ai-papers.json").Hash -ceq $before) 'Partial write or eviction'
    $cases.Add('ten-held-bounded-atomic-refusal')
    Assert-Case (Set-CapacityChoice $ten @($ten[0].Id) @($ten[9].Id)) 'Last note not selectable'
    Restore-CapacityQueue
    Add-CapacityReply '后来那张'
    Assert-Case ($pending.Count -eq 10) 'Withdraw did not free space'
    Invoke-CapacityTick
    Invoke-CapacityTick
    Assert-Case (($saves -join ',') -ceq '新稿5,后来那张' -and $pending.Count -eq 8) 'Held papers interfered with FIFO'
    $cases.Add('withdraw-and-resume-last')

    New-CapacityFixture unread 1
    Add-CapacityReply '旧的'
    Suspend-CapacityQueue 1
    Add-CapacityReply '新的'
    Add-CapacityReply '超过预留'
    Assert-Case ($pending.Count -eq 2) 'Held note used unread allowance or ready note did not reserve it'
    Suspend-CapacityQueue 2
    $both=@(Invoke-BridgeMethod $papers GetPendingSnapshot)
    Assert-Case (Set-CapacityChoice $both @() $both.Id) 'Cannot resume two notes'
    Restore-CapacityQueue
    Invoke-CapacityTick
    Invoke-CapacityTick
    Assert-Case (($saves -join ',') -ceq '旧的' -and $pending.Count -eq 1) 'Delivery did not check actual unread count'
    Restore-CapacityQueue
    $null=Invoke-BridgeMethod $papers MarkAllUnreadAsRead @([DateTimeOffset]::UtcNow)
    Invoke-CapacityTick
    Assert-Case (($saves -join ',') -ceq '旧的,新的' -and !$pending.Count) 'Read receipt did not reopen delivery'
    $cases.Add('unread-recheck-after-resume')

    New-CapacityFixture revision 1
    Add-CapacityReply '等一等'
    Suspend-CapacityQueue 1
    $target=Add-CapacityParent '原稿'
    Assert-Case (Invoke-BridgeMethod $controller QueueIdleReflectionPaper @('补一句',$null,$true,$target)) 'Valid revision blocked'
    Assert-Case (!(Invoke-BridgeMethod $controller QueueIdleReflectionPaper @('再补一句',$null,$true,$target))) 'Revision allowance exceeded'
    Suspend-CapacityQueue 2
    $both=@(Invoke-BridgeMethod $papers GetPendingSnapshot)
    Assert-Case (Set-CapacityChoice $both @() $both.Id) 'Cannot resume revision'
    Restore-CapacityQueue
    Invoke-CapacityTick
    Invoke-CapacityTick
    Assert-Case (($saves -join ',') -ceq '补一句' -and $pending.Count -eq 1) 'Ordinary item blocked revision or borrowed its allowance'
    $cases.Add('valid-revision-passes-blocked-ordinary')

    New-CapacityFixture readParent 1
    $target=Add-CapacityParent '先前那张'
    Assert-Case (Invoke-BridgeMethod $controller QueueIdleReflectionPaper @('原先的补记',$null,$true,$target)) 'Revision setup failed'
    $null=Invoke-BridgeMethod $papers MarkAllUnreadAsRead @([DateTimeOffset]::UtcNow)
    $null=Add-CapacityParent '另一张'
    Invoke-CapacityTick
    Assert-Case (!$saves.Count -and $pending.Count -eq 1) 'Read parent still granted extra space'
    $null=Invoke-BridgeMethod $papers MarkAllUnreadAsRead @([DateTimeOffset]::UtcNow)
    Invoke-CapacityTick
    Assert-Case (($saves -join ',') -ceq '原先的补记') 'Read parent wrongly cancelled an accepted revision'
    $cases.Add('read-parent-no-extra-slot')

    New-CapacityFixture direct 1
    Add-CapacityReply '留下的'
    Suspend-CapacityQueue 1
    Invoke-CapacityTick
    Add-CapacityReply '当场可以递的'
    Assert-Case (($saves -join ',') -ceq '当场可以递的' -and $pending.Count -eq 1) 'Held note blocked direct delivery'
    $cases.Add('direct-delivery-with-held-note')
    if ($ReportPath) {
        [ordered]@{assemblyHash=(Get-FileHash -LiteralPath $dll).Hash;cases=$cases.ToArray()} |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output "PASS $($cases.Count) paper capacity cases"
} finally { $env:LILITH_BRIDGE_DATA_DIR=$oldRoot }
