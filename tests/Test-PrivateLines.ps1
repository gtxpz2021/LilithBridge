#requires -Version 7.2
# Four fresh processes, one disposable fixture. No game, private material or model.
param(
    [Parameter(Mandatory)][string]$AssemblyPath,
    [Parameter(Mandatory)][string]$ReferenceRoot,
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [ValidateSet('all','seed','return','resume','edges','time','clockwrite','clockread')][string]$Phase = 'all',
    [Alias('Before')][switch]$PriorPolicy,
    [switch]$ControlPacing
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
if ($Phase -eq 'all') {
    $folder = Join-Path ([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path)) ('lines-' + [guid]::NewGuid().ToString('N').Substring(0,10))
    $null = New-Item -ItemType Directory -Path $folder
    Copy-Item -LiteralPath $AssemblyPath -Destination "$folder/LilithBridge.dll"
    foreach ($step in 'seed','return','resume','edges') {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File $PSCommandPath -Phase $step -ScratchRoot $folder -ReferenceRoot $ReferenceRoot -AssemblyPath "$folder/LilithBridge.dll"
        if ($LASTEXITCODE -ne 0) { throw "Failed phase $step" }
    }
    Write-Output 'PASS PrivateLines / four isolated processes'
    return
}

$env:TEMP=$env:TMP=$ScratchRoot
$env:HTTP_PROXY=$env:HTTPS_PROXY=$env:ALL_PROXY='http://127.0.0.1:1'
$env:NO_PROXY=''
foreach ($name in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
    $null = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath "$ReferenceRoot/$name").Path)
}
$assembly = [Reflection.Assembly]::LoadFrom($AssemblyPath)
$type = $assembly.GetType('LilithBridge.BridgeController',$true)
function Set-ControllerField($key,$value) {
    $type.GetField($key,$members).SetValue($br,$value.PSObject.BaseObject)
}
function Start-IsolatedController([string]$part) {
    $script:root = Join-Path $ScratchRoot $part
    $null = New-Item -ItemType Directory -Force -Path $root
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Root not isolated'
    $script:config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.BaseUrl = 'http://127.0.0.1:1'
    foreach ($key in 'TraceEnabled','SemanticRecallEnabled','VisionEnabled','EmbodiedRoomEnabled','EmbodiedCodeEnabled','PreviousStoryEnabled') { $config.$key = $false }
    foreach ($key in 'EmbodiedVerbsEnabled','ProactiveEnabled','EmbodiedIdleLifeEnabled','ProactiveScopedReadEnabled','PersistedSelfDraftEnabled','SealedEncounterEnabled',
        'ReflectionEnabled','B1ReflectionEnabled','B1ContinuityEnabled','LongTermMemoryEnabled','MemoryDerivedWriteEnabled','ExperienceArchiveEnabled') { $config.$key = $true }
    $config.ReviewContextMode = 'on_demand'
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $script:memory = New-ReadingStore
    $script:ws = New-BridgeObject SealedEncounterWorkspace @($root)
    $script:room = Join-Path $root 'LilithRoom'
    $script:file = Invoke-BridgeMethod PersistedSelfDraftStore FilePath @($root)
    $script:br = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    [GC]::SuppressFinalize($br)
    $script:state = New-BridgeObject SessionState
    Set-ControllerField '_sessionState' $state
    Set-ControllerField '_memory' $memory
    Set-ControllerField '_config' $config
    Set-ControllerField '_proactivePacing' (New-BridgeObject ProactivePacingState)
    $script:clock = [single]3600
    $script:local = [DateTime]::Now.AddHours(1)
    Set-BridgeProperty $br ParticipationClockForTests ([Func[single]]{ return $script:clock })
    Set-BridgeProperty $br LocalClockForTests ([Func[datetime]]{ return $script:local })
}
function New-Proof($turn) {
    $turns = [Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
    $turns.SetValue($turn.PSObject.BaseObject,0)
    $scenes = [Array]::CreateInstance($assembly.GetType('LilithBridge.LilithSceneEvent'),0)
    $snapshot = Invoke-BridgeMethod $memory CapturePaperSources @($turns,$scenes,'',$false)
    Invoke-BridgeMethod $memory ToPersistedPaperSourceProof @($snapshot)
}
function Add-Idea($label,$proof,[string]$expect='held') {
    $result = Invoke-BridgeMethod $br HoldReflectionLine @($label,'',$proof,$null,[DateTimeOffset]::UtcNow.AddMinutes(-5))
    Assert-Case ($result -eq $expect) "Reflection $label returned $result"
}
function Read-Entries {
    if (!(Test-Path -LiteralPath $file)) { return }
    $raw = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    if ($raw.Version -in 5,6) { $raw.Lines } else { $raw }
}
function Assert-Order($expected) {
    $entries = @(Read-Entries)
    $names = ($entries | ForEach-Object { $_.Text }) -join ','
    Assert-Case ($names -ceq $expected) "Expected [$expected], got [$names]"
}
function Get-Candidate {
    $script:clock += 120
    $candidate = Invoke-BridgeMethod $br QuietDraftOpportunity @([single]$script:clock,[double]700,[double]3,$false,[datetimeoffset]$script:local)
    if ($null -ne $candidate) { Get-BridgeProperty $candidate Kind }
}
function Open-Turn([string]$kind, [string]$expected='', [switch]$DeferDispatch) {
    $auto = $kind -ne 'player'
    Set-ControllerField '_activeProactiveKind' $kind
    $q = New-BridgeObject DialogueRequest @($config,'',$null,'',$null,'dialogue',$false)
    Set-BridgeProperty $q ReviewStore $memory
    Set-BridgeProperty $q ReviewDataRoot $root
    Set-BridgeProperty $q EncounterWorkspace $ws
    Set-BridgeProperty $q ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    if ($auto) {
        foreach ($flag in 'PersonalTime','IsAutonomousImpulse','IsEmbodiedParticipation','IsUnpromptedQuiet') { Set-BridgeProperty $q $flag $true }
    }
    $scope = Invoke-BridgeMethod $memory BeginNativeDialogueRequest @('',(!$auto),$config,$null)
    try { $shown = Invoke-BridgeMethod $br PrivateLineForTurn @($q) } finally { $scope.Dispose() }
    $slot = Get-BridgeProperty $q LineAtStart
    Assert-Case ($null -ne $slot) 'Missing turn slot'
    $offered = Get-BridgeProperty $slot Value
    if ($expected) {
        Assert-Case ($null -ne $offered -and $offered.Text -ceq $expected -and $shown.Contains($expected)) "Wrong handoff $expected"
        if ($Phase -in 'time','clockwrite','clockread' -and !$PriorPolicy) {
            $pace = Get-BridgeProperty $offered Pace
            $wanted = Get-BridgeProperty $offered NotBeforeUtc
            $until = Get-BridgeProperty $offered OpeningAfterUtc
            if ($null -ne $pace -and ($null -eq $until -or $pace.EarliestUtc -gt $until)) { $until = $pace.EarliestUtc }
            Assert-Case ($shown.Contains('程序为连续独处留出的间隔') -eq
                ($null -ne $wanted -and $null -ne $until -and $until -gt $wanted)) 'Missed or invented pacing explanation'
        }
    } else { Assert-Case ($null -eq $offered) 'An unrelated line leaked into this occasion' }
    foreach ($item in (Read-Entries)) {
        if ($item.Text -cne $expected) { Assert-Case (!$shown.Contains($item.Text)) 'Parked text leaked' }
    }
    Set-ControllerField '_activeDialogue' $q
    if ($auto -and !$DeferDispatch) { $null = Invoke-BridgeMethod $br MarkSelfOpportunityDispatched }
    return $q
}
function Parse-Choice($q,$fields) {
    Invoke-BridgeMethod DeepSeekClient ParsePrivateLine @(($fields | ConvertTo-Json -Compress),$q)
}
function Set-Choice($q,$fields) {
    $line = Parse-Choice $q $fields
    Assert-Case ($null -ne $line) "Invalid choice $($fields.when)"
    $receipt = Invoke-BridgeMethod DeepSeekClient StagePrivateLine @($q,$memory,$line,$room) | ConvertFrom-Json
    Assert-Case ($receipt.status -eq 'pending_turn_completion') ($receipt | ConvertTo-Json -Compress)
}
function Complete-Turn($q, [switch]$ErrorResult) {
    $r = New-BridgeObject ApiResult
    Set-BridgeProperty $r DialogueRequest $q
    Set-BridgeProperty $r RequestId (Get-BridgeProperty $q Id)
    if ($ErrorResult) { Set-BridgeProperty $r Error 'synthetic failure' }
    $null = Invoke-BridgeMethod $br SettlePrivateLine @($r)
}
function Send-Player {
    $null = Invoke-BridgeMethod $br AcknowledgeProactivePlayerReply @([single]$script:clock)
}
function Invoke-Edition($q,$fields) {
    $argsForTool = Invoke-BridgeMethod EncounterTextTool TryParse @(($fields | ConvertTo-Json -Compress),$null)
    Invoke-BridgeMethod EncounterTextTool Execute @($ws,$argsForTool,$q) | ConvertFrom-Json
}

if ($Phase -in 'time','clockwrite','clockread') {
    . "$PSScriptRoot/PrivateTimeCases.ps1"
    return
}
if ($Phase -ne 'edges') { Start-IsolatedController 'shared' }
if ($Phase -eq 'seed') {
    $native = Invoke-BridgeMethod $memory AddHistory @('assistant','合成原作台词。','','native','',$false,$null,$false)
    $old = New-Proof $native
    Add-Idea '旧台词' $old
    $before = (Get-FileHash -LiteralPath $file).Hash
    Assert-Case ((Read-Entries).Version -eq 2) 'Expected legacy v2'
    Assert-Case ((Get-Candidate) -eq 'open_time') 'Temporary native restriction did not preserve neutral time'
    Assert-Case ($before -ceq (Get-FileHash -LiteralPath $file).Hash) 'Temporary restriction rewrote the only entry'
    $fresh = New-Proof (New-ReadingInput '起风了吗？' None)
    Add-Idea '风筝' $fresh
    Add-Idea '汽笛' (New-Proof (New-ReadingInput '远处有条船。' None))
    Assert-Order '旧台词,风筝,汽笛'
    $kind = Get-Candidate
    Assert-Case ($kind -eq 'reflection_idea') 'Readable reflection failed to get a chance'
    $q = Open-Turn $kind '风筝'
    $tool = Invoke-BridgeMethod DeepSeekClient LeaveLineTool @($q)
    $schema = (Invoke-BridgeMethod ReviewContext Serialize @($tool) | ConvertFrom-Json).function
    Assert-Case ($schema.description.Contains('set_aside') -and 'text' -notin $schema.parameters.required) 'No verb for setting aside without a rewrite'
    Assert-Case ($null -eq (Parse-Choice $q @{when='set_aside';text='新稿'})) 'Aside accepted a replacement'
    Set-Choice $q @{when='set_aside'}
    Add-Idea '暮色' $fresh
    Assert-Case (@(Read-Entries | Where-Object { !$_.WaitForPlayer }).Count -eq 0) 'Background save rearmed spent opportunity'
    Complete-Turn $q
    Assert-Order '旧台词,汽笛,暮色,风筝'
    Assert-Case ($null -eq (Get-Candidate)) 'Backlog created a second wake-up'
    Write-Output '01 旧台词暂时不可读。风筝被单独带来，原样搁回。期间暮色也留下，四条都未追加唤醒。'
}
if ($Phase -eq 'return') {
    Assert-Case ($null -eq (Get-Candidate)) 'Restart spent another opening'
    Send-Player
    $q = Open-Turn 'player'
    Assert-Case ($null -eq (Parse-Choice $q @{when='set_aside'})) 'Can manipulate hidden line'
    Set-Choice $q @{when='next_exchange';text='明天的车站'}
    Complete-Turn $q
    Assert-Order '旧台词,汽笛,暮色,风筝,明天的车站'
    $q = Open-Turn (Get-Candidate) '汽笛'
    Complete-Turn $q
    Assert-Order '旧台词,暮色,风筝,明天的车站'
    Assert-Case ($null -eq (Get-Candidate)) 'Released item woke a sibling'
    Write-Output '02 重启没有加场。交谈中另留车站。下一次独处只带来汽笛，随它过去，其余三条仍在。'
}
if ($Phase -eq 'resume') {
    Send-Player
    $q = Open-Turn 'player' '明天的车站'
    Complete-Turn $q
    $q = Open-Turn (Get-Candidate) '暮色'
    Complete-Turn $q
    Send-Player
    $q = Open-Turn (Get-Candidate) '风筝'
    Complete-Turn $q
    Assert-Order '旧台词'
    Assert-Case ((Read-Entries).Version -eq 2) 'Lost original proof shape'
    Write-Output '03 再次重启，车站回到交谈。暮色过去，下一次合适的空闲又见到最初的风筝。旧台词仍带着来源。'
}

if ($Phase -eq 'edges') {
    Start-IsolatedController 'delete'
    $first = New-ReadingExchange '天井种了仙人掌。' None '好的。'
    $second = New-ReadingExchange '正门有台阶。' None '知道啦。'
    $proof = New-Proof $first[0]
    $other = New-Proof $second[0]
    Add-Idea '彩纸' $proof
    Add-Idea '台灯' $other
    Add-Idea '门把' $proof
    $kind = Get-Candidate
    $q = Open-Turn $kind '彩纸'
    Set-Choice $q @{when='set_aside'}
    $cmd = New-ReadingInput '删除记忆：天井种了仙人掌。' None
    $deleted = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($cmd)
    Assert-Case ($deleted -and $deleted.Succeeded) 'Delete rejected'
    Assert-Order '台灯'
    Complete-Turn $q
    Send-Player
    Assert-Order '台灯'
    Add-Idea '已撤回' $proof 'source_not_available'
    $q = Open-Turn (Get-Candidate) '台灯'
    Complete-Turn $q
    Assert-Order ''
    Write-Output '04 撤回一个来源，已递出的和仍搁着的两条都清掉。迟到结算没写回，无关的台灯仍能遇见。'

    Start-IsolatedController 'edition'
    $q = Open-Turn 'mid_session_linger'
    $old = Invoke-Edition $q @{action='write_draft';target='池塘';content='一只虾。'}
    Set-Choice $q @{when='quiet';text='灯影';draft_ref=$old.draft_ref;after_minutes=10}
    Complete-Turn $q
    $original = Read-Entries
    Assert-Case ($original.Version -eq 4) 'Expected linked v4'
    $script:local = [datetime]::Now
    Assert-Case ($null -eq (Get-Candidate)) 'Premature timed visit'
    $script:local = $script:local.AddHours(1)
    $q = Open-Turn (Get-Candidate) '灯影'
    $new = Invoke-Edition $q @{action='write_draft';target='池塘';content='两只虾。'}
    Assert-Case ($new.revision -eq 2) 'Missing newer draft'
    Set-Choice $q @{when='set_aside'}
    Complete-Turn $q
    $copy = Read-Entries
    Assert-Case ($copy.WaitForPlayer -and $copy.OriginRequest -ceq $original.OriginRequest -and $copy.WrittenAt -eq $original.WrittenAt -and
        $copy.NotBeforeUtc -eq $original.NotBeforeUtc -and $copy.ChosenDraft.Id -ceq $original.ChosenDraft.Id) 'Aside lost the original trace'
    Add-Idea '松叶' (New-Proof (New-ReadingInput '梧桐落叶了。' None))
    Start-IsolatedController 'edition'
    Assert-Case ($null -eq (Get-Candidate)) 'Restart restored the spent clock'
    Send-Player
    $q = Open-Turn (Get-Candidate) '灯影'
    $edition = Invoke-Edition $q @{action='read_kept'}
    Assert-Case ($edition.revision -eq 1 -and $edition.content -ceq '一只虾。') 'Original edition changed'
    Complete-Turn $q
    Assert-Order '松叶'
    Write-Output '05 夹稿已有新版。搁下并重新打开后仍能读到亲选的第一版，留话时间和来源未变。'

    Start-IsolatedController 'cancel'
    $proof = New-Proof (New-ReadingInput '落雪。' None)
    Add-Idea '雪地' $proof
    $q = Open-Turn (Get-Candidate) '雪地'
    Set-Choice $q @{when='next_exchange';text='融化'}
    $q.Cancel()
    Complete-Turn $q
    Assert-Order '雪地'
    Assert-Case ($null -eq (Get-Candidate)) 'Cancellation woke the old reminder'
    Send-Player
    $q = Open-Turn (Get-Candidate) '雪地'
    Set-Choice $q @{when='quiet';text='水滴'}
    Complete-Turn $q -ErrorResult
    Assert-Order '雪地'
    Send-Player
    $q2 = Open-Turn (Get-Candidate) '雪地'
    Complete-Turn $q
    Assert-Order '雪地'
    Complete-Turn $q2
    Assert-Order ''
    $q = Open-Turn 'player'
    Set-Choice $q @{when='next_exchange';text='迟来的回信'}
    $null = Invoke-BridgeMethod $state ResetShortTerm
    Complete-Turn $q
    Assert-Order ''
    Write-Output '06 取消、报错、重置、迟到的旧请求都没有替她换稿。'

    Start-IsolatedController 'legacy'
    [IO.File]::WriteAllText($file, '{"Version":1,"Text":"短笺","When":"next_exchange","WrittenAt":"2026-12-20T02:00:00Z"}')
    $before = (Get-FileHash -LiteralPath $file).Hash
    $q = Open-Turn 'player' '短笺'
    Assert-Case ($before -eq (Get-FileHash -LiteralPath $file).Hash) 'Legacy changed on read'
    Add-Idea '雪山' (New-Proof (New-ReadingInput '下午要去登山。' None))
    Assert-Order '短笺,雪山'
    Set-Choice $q @{when='set_aside'}
    Complete-Turn $q
    Assert-Order '雪山,短笺'
    $q = Open-Turn (Get-Candidate) '雪山'
    Complete-Turn $q
    Send-Player
    $q = Open-Turn 'player' '短笺'
    Complete-Turn $q
    Assert-Order ''
    foreach ($raw in '{"Version":88,"Text":"保全"}','{','{"Version":5,"Lines":[{"Version":9}]}') {
        Start-IsolatedController ('bad' + $raw.Length)
        [IO.File]::WriteAllText($file,$raw)
        $before = (Get-FileHash -LiteralPath $file).Hash
        Add-Idea '会话内' (New-Proof (New-ReadingInput '明天在车站。' None)) 'held_session_only'
        Assert-Case ($before -eq (Get-FileHash -LiteralPath $file).Hash) 'Unknown document overwritten'
    }
    Write-Output '07 单条旧档只读不改，能与新反思共存。三种未知或损坏档案都按原字节保全。'

    Start-IsolatedController 'permission'
    Add-Idea '纸船' (New-Proof (New-ReadingInput '玉兰花在开。' None))
    Add-Idea '音乐盒' (New-Proof (New-ReadingInput '楼外有旋律。' None))
    $cmd = New-ReadingInput '限制提及：玉兰花' None
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($cmd)
    Assert-Case ($receipt.Succeeded) 'Could not install a pause'
    $q = Open-Turn (Get-Candidate) '音乐盒'
    Complete-Turn $q
    Assert-Order '纸船'
    Send-Player
    Assert-Case ($null -eq (Get-Candidate)) 'A player turn alone released a mention pause'
    $cmd = New-ReadingInput '允许提及：玉兰花' None
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($cmd)
    Assert-Case ($receipt.Succeeded) 'Could not release the pause'
    Send-Player
    $q = Open-Turn (Get-Candidate) '纸船'
    Complete-Turn $q
    Assert-Order ''
    Write-Output '08 暂停提及时跳过纸船。普通交谈不会解除限制，明确允许后才重新遇见。'

    Start-IsolatedController 'book'
    $q = Open-Turn 'mid_session_linger'
    $page = Invoke-Edition $q @{action='write_draft';target='屋檐';content='燕子。'}
    Set-Choice $q @{when='quiet';text='春雨';draft_ref=$page.draft_ref;after_minutes=5}
    Complete-Turn $q
    $request = (Read-Entries).OriginRequest
    $q = Open-Turn (Get-Candidate) '春雨'
    Add-Idea '岸边' (New-Proof (New-ReadingInput '脚下有青苔。' None))
    $crash = [IO.File]::ReadAllText($file)
    Assert-Case (Get-BridgeProperty $q CanDeferQuiet) 'Transfer unavailable'
    Set-Choice $q @{when='下次谈到雨伞的时候';text='屋檐下还有什么';after='talk'}
    Complete-Turn $q
    Assert-Case (Invoke-BridgeMethod $memory AlreadyDeferred @($request)) 'Page was not recorded'
    Assert-Order '岸边'
    # Simulate a crash after the page was committed but before snapshot cleanup.
    [IO.File]::WriteAllText($file,$crash)
    Start-IsolatedController 'book'
    Send-Player
    $q = Open-Turn (Get-Candidate) '岸边'
    Assert-Order '岸边'
    Complete-Turn $q
    Assert-Order ''
    Write-Output '09 其中一条转成话题私页。模拟私页写完、留话尚未清理时中断，重启后只剩另一条。'

    Start-IsolatedController 'muted'
    [IO.File]::WriteAllText($file, '{"Version":1,"Text":"未读的旧档","When":"quiet","WrittenAt":"2026-12-20T02:00:00Z"}')
    $before = (Get-FileHash -LiteralPath $file).Hash
    $config.PersistedSelfDraftEnabled = $false
    $q = Open-Turn 'player'
    Set-Choice $q @{when='next_exchange';text='会话短笺'}
    Complete-Turn $q
    Assert-Case ($before -ceq (Get-FileHash -LiteralPath $file).Hash) 'Disabled storage changed'
    $config.PersistedSelfDraftEnabled = $true
    $q = Open-Turn 'player' '会话短笺'
    Complete-Turn $q
    Assert-Order '未读的旧档'
    Write-Output '10 存档关闭期间没有改写旧文件，重新允许后两边各归其位。'

    Start-IsolatedController 'retry'
    $proof = New-Proof (New-ReadingInput '猫在睡觉。' None)
    Add-Idea '月亮' $proof
    Add-Idea '星星' $proof
    $q = Open-Turn (Get-Candidate) '月亮'
    $r = New-BridgeObject ApiResult
    Set-BridgeProperty $r DialogueRequest $q
    Set-BridgeProperty $r RequestId (Get-BridgeProperty $q Id)
    Set-BridgeProperty $q HttpAttempts 1
    Set-BridgeProperty (Get-BridgeProperty $r Response) Outcome 'timeout'
    Assert-Case (Invoke-BridgeMethod $br ReturnUnseenLine @($r)) 'Unseen transport failure was not returned'
    Assert-Case (!(Invoke-BridgeMethod $br ReturnUnseenLine @($r))) 'Returned the same opportunity twice'
    Assert-Order '星星,月亮'
    $saved = @(Read-Entries)
    Assert-Case ($saved[0].WaitForPlayer -and !$saved[1].WaitForPlayer -and $saved[1].Version -eq 3) 'Retry affected the wrong entry'
    Start-IsolatedController 'retry'
    $script:local = $saved[1].RetryAfterUtc.ToLocalTime().AddSeconds(-10)
    Assert-Case ($null -eq (Get-Candidate)) 'Retried before the transport cooldown'
    $script:local = $script:local.AddMinutes(3)
    $q = Open-Turn (Get-Candidate) '月亮'
    Complete-Turn $q
    Assert-Order '星星'
    Assert-Case ($null -eq (Get-Candidate)) 'Retry drained its sibling'
    Write-Output '11 模拟首发超时。只恢复未见过的那一条，重载后仍等原冷却，也没有顺带叫醒另一条。'

    Start-IsolatedController 'revoked'
    Add-Idea '船帆' (New-Proof (New-ReadingInput '芦苇荡有风。' None))
    Add-Idea '方糖' (New-Proof (New-ReadingInput '傍晚喝咖啡。' None))
    $kind = Get-Candidate
    $cmd = New-ReadingInput '限制提及：芦苇荡' None
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($cmd)
    Assert-Case $receipt.Succeeded 'Pause rejected'
    $q = Open-Turn $kind -DeferDispatch
    Assert-Order '船帆,方糖'
    $q = Open-Turn (Get-Candidate) '方糖'
    Complete-Turn $q
    Assert-Order '船帆'
    Write-Output '12 预选后临时收回权限，交接时不递原文也不偷换另一条。下次独立选择才带出方糖。'
}

if ($Phase -eq 'edges') {
    # Reverse the two bookings and vary only the incidental object. No real
    # scheduler is started; both wall time and elapsed seconds are synthetic.
    foreach ($other in 'none','available','native') {
        $case = "clocks-$other"
        Start-IsolatedController $case
        $anchor = [datetime]::Now
        if ($other -eq 'native') {
            $native = Invoke-BridgeMethod $memory AddHistory @('assistant','受限的合成台词。','','native','',$false,$null,$false)
            Add-Idea '窗纱' (New-Proof $native)
        } elseif ($other -eq 'available') {
            Add-Idea '窗纱' (New-Proof (New-ReadingInput '那扇纱窗开了。' None))
        }
        foreach ($minutes in 35,20) {
            $q = Open-Turn 'player'
            Set-Choice $q @{when='quiet';text="约$minutes";after_minutes=$minutes}
            Complete-Turn $q
        }
        $script:local = $anchor.AddMinutes(8)
        $kind = Get-Candidate
        if ($other -eq 'none') {
            Assert-Case ($null -eq $kind) 'A future timer triggered early'
        } else {
            $expected = if ($other -eq 'native') { 'open_time' } else { 'reflection_idea' }
            Assert-Case ($kind -ceq $expected) "Wrong opening $kind, expected $expected"
            $q = if ($other -eq 'native') { Open-Turn $kind } else { Open-Turn $kind '窗纱' }
            if ($other -eq 'available') { Set-Choice $q @{when='set_aside'} }
            Complete-Turn $q
            $entries = @(Read-Entries)
            Assert-Case ($entries.Count -eq 3 -and @($entries | Where-Object WaitForPlayer).Count -eq 1) 'Wrong shared allowance'
            Assert-Case (($entries | Where-Object Text -eq '窗纱').WaitForPlayer) 'The ordinary line was not held'
        }
        # A different ordinary choice does not cancel the earlier booking,
        # even if the process restarts before the chosen time.
        Start-IsolatedController $case
        $script:local = $anchor.AddMinutes(18)
        Assert-Case ($null -eq (Get-Candidate)) 'Restart released something early'
        $script:local = $anchor.AddMinutes(21)
        $q = Open-Turn (Get-Candidate) '约20'
        Set-Choice $q @{when='quiet';text='续约';after_minutes=90}
        $renewed = Get-BridgeProperty $q StagedLine
        Set-BridgeProperty $renewed WrittenAt ([datetimeoffset]$script:local)
        Set-BridgeProperty $renewed NotBeforeUtc ([datetimeoffset]$script:local.AddMinutes(90))
        Complete-Turn $q
        $script:local = $anchor.AddMinutes(36)
        $script:clock += 540
        $q = Open-Turn (Get-Candidate) '约35'
        Set-Choice $q @{when='set_aside'}
        Complete-Turn $q
        Start-IsolatedController $case
        $script:local = $anchor.AddMinutes(110)
        Assert-Case ($null -eq (Get-Candidate)) 'Another booking changed the chosen time'
        $script:local = $anchor.AddMinutes(111)
        $q = Open-Turn (Get-Candidate) '续约'
        Complete-Turn $q
        Assert-Case ($null -eq (Get-Candidate)) 'Reopened a parked line'
        Write-Output "13 $other 约20、约35、续约按时序到场。独处选择与重启没有取消未到时的约定。"
    }

    # Exercise the old all-overdue input separately from alternating renewals.
    # An unattended backlog gets one opening, even after a fresh load.
    Start-IsolatedController 'many-clocks'
    foreach ($minutes in 25,15,5,10) {
        $q = Open-Turn 'player'
        Set-Choice $q @{when='quiet';text="定时$minutes";after_minutes=$minutes}
        Complete-Turn $q
    }
    Complete-Turn (Open-Turn (Get-Candidate) '定时5')
    Start-IsolatedController 'many-clocks'
    Assert-Case ($null -eq (Get-Candidate)) 'Overdue timers drained on restart'
    Assert-Case (@(Read-Entries | Where-Object WaitForPlayer).Count -eq 3) 'Dropped an overdue timer'
    foreach ($minutes in 10,15,25) {
        Send-Player
        Complete-Turn (Open-Turn (Get-Candidate) "定时$minutes")
    }
    Assert-Order ''
    Start-IsolatedController 'renewing'
    $anchor = [datetime]::Now
    $config.ProactiveCooldownSeconds = 600
    foreach ($minutes in 45,30,15,5) {
        $q = Open-Turn 'player'
        Set-Choice $q @{when='quiet';text="约$minutes";after_minutes=$minutes}
        $line = Get-BridgeProperty $q StagedLine
        Set-BridgeProperty $line WrittenAt ([datetimeoffset]$anchor)
        Set-BridgeProperty $line NotBeforeUtc ([datetimeoffset]$anchor.AddMinutes($minutes))
        Complete-Turn $q
    }
    $depth = 0
    $last = $anchor
    foreach ($minutes in 5,15,30,45) {
        Start-IsolatedController 'renewing'
        $config.ProactiveCooldownSeconds = 600
        $script:local = $anchor.AddMinutes($minutes)
        $q = Open-Turn (Get-Candidate) "约$minutes"
        Set-Choice $q @{when='quiet';text="后$minutes";after_minutes=360}
        $line = Get-BridgeProperty $q StagedLine
        Set-BridgeProperty $line WrittenAt ([datetimeoffset]$script:local)
        Set-BridgeProperty $line NotBeforeUtc ([datetimeoffset]$script:local.AddMinutes(360))
        Complete-Turn $q
        $last = @($last,$script:local | Sort-Object)[-1].AddMinutes(@(10,30,60,120)[$depth])
        $depth++
        $saved = Read-Entries | Where-Object Text -eq "后$minutes"
        Assert-Case ($saved.Pace.Count -eq $depth -and $saved.Pace.EarliestUtc.ToLocalTime() -eq $last) 'Common renewal pace changed'
    }
    Write-Output '14 积压四件只递一件，玩家开口后依次恢复。四项错开时，交替续约并重建仍守 10、30、60、120 分钟。'
}
