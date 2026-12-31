#requires -Version 7.2
<#
Run each assembly in a fresh process. No game, model, or existing data directory is needed.
pwsh -NoProfile -File tests/Test-QuietDraft.ps1 -AssemblyPath artifacts/mono/LilithBridge.dll
For an isolated build outside the project, add -ReferenceRoot <Mono build references>.
For a daily-162 comparison, point -AssemblyPath at that copy and add -Baseline.
#>
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [switch] $Baseline,
    [string] $ReferenceRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. "$PSScriptRoot/BridgeTestSupport.ps1"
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
function Read-PageNotice($Workspace) {
    if ($Baseline) { return Invoke-BridgeMethod $Workspace BuildUnexpandedNoticeLine }
    Invoke-BridgeMethod $Workspace BuildUnexpandedNoticeLine @((New-Turn $Workspace))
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
function Read-LineArguments($Turn, $Fields) {
    Invoke-BridgeMethod DeepSeekClient ParsePrivateLine @(($Fields | ConvertTo-Json -Compress), $Turn)
}
function Get-ToolSchema($Turn, [switch] $Leave) {
    $tool = if ($Leave) { Invoke-BridgeMethod DeepSeekClient LeaveLineTool @($Turn) }
            else { Invoke-BridgeMethod EncounterTextTool DefinitionForTurn @($Turn) }
    (Invoke-BridgeMethod ReviewContext Serialize @($tool) | ConvertFrom-Json).function.parameters.properties
}

$base = [IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)
$root = Join-Path $base ("quiet-draft-" + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Plugin root was not isolated'
    $config = New-BridgeObject BridgeConfig
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $memory = New-BridgeObject MemoryStore @($config, $root)

    $body = '这行是输入框里的灰字。截图里他没发出去，我也不知道他到底赞不赞成。'
    $stamp = [DateTimeOffset]::Parse('2026-12-20T02:00:00Z')
    foreach ($title in '这次我决定采纳智子的建议了', '凌晨的截图') {
        $folder = Join-Path $root $title
        $ws = New-BridgeObject SealedEncounterWorkspace @($folder)
        $saved = Invoke-BridgeMethod $ws WriteDraft @($title, $body, $stamp, 'own_draft', $null)
        Assert-Case $saved.Item1 'Could not create private edition'
        $first = Read-PageNotice $ws
        $ws = New-BridgeObject SealedEncounterWorkspace @($folder)
        $again = Read-PageNotice $ws
        Assert-Case ($first -ceq $again -and !$first.Contains($body)) 'Notice unstable or disclosed body'
        Assert-Case ($first.Contains($title) -eq $Baseline.IsPresent) 'Unexpected title in repeated ordinary notice'
        if (!$Baseline) { Assert-Case ($first -ceq '') 'Saving alone generated an ordinary notice' }
        $chat = New-Turn $ws
        $listed = Invoke-Encounter $chat @{action='list_state'}
        Assert-Case ($listed.saved_drafts[0].name -ceq $title) 'Explicit directory lost private draft'
        $read = Invoke-Encounter $chat @{action='read_draft'; target=$title; revision=1}
        Assert-Case ($read.content -ceq $body) 'Explicit first edition read failed'
    }
    $public = Invoke-BridgeMethod $ws WriteDraft @('SharedPage', 'shared body', $stamp, 'dialogue', $null)
    $shared = Invoke-BridgeMethod $ws Publish @($public.Item4)
    Assert-Case (Invoke-BridgeMethod $ws NotePageOpened @($shared)) 'Could not mark shared page opened'
    $opened = Read-PageNotice $ws
    Assert-Case ($opened.Contains('SharedPage') -and !$opened.Contains('shared body')) 'Lost opened page fact'
    $null = Invoke-BridgeMethod $ws StageSealedText @('Incoming', 'unopened body', $stamp)
    $combined = Read-PageNotice $ws
    Assert-Case ($combined.Contains('Incoming') -and !$combined.Contains('unopened body')) 'Invalid incoming notice'
    Assert-Case ($combined.Contains($title) -eq $Baseline.IsPresent) 'Incoming notice changed private visibility'
    Write-Output "PASS ordinary notice (two titles, repeated, baseline=$Baseline), explicit directory and read, incoming and opened facts"
    # A genuine v1 payload has no ChosenDraft field.
    $path = Invoke-BridgeMethod PersistedSelfDraftStore FilePath @($root)
    [IO.File]::WriteAllText($path, '{"Version":1,"Text":"legacy note","When":"quiet","WrittenAt":"2026-12-20T02:00:00Z"}')
    $legacy = Invoke-BridgeMethod PersistedSelfDraftStore LoadValidated @($root, $memory, $null)
    Assert-Case ($legacy.Text -ceq 'legacy note' -and 'read_kept' -notin (Get-ToolSchema (New-Turn $ws $legacy -Quiet)).action.enum) 'Legacy note failed'
    Write-Output 'PASS legacy v1 note remains readable without a link'
    if ($Baseline) { return }

    $ws = New-BridgeObject SealedEncounterWorkspace @($root)
    $writer = New-Turn $ws -Quiet
    $room = Join-Path $root 'LilithRoom'
    $note = '以后想看时再翻。'
    $open = @{action='read_kept'}
    Assert-Case ('draft_ref' -notin (Get-ToolSchema $writer -Leave).PSObject.Properties.Name) 'Offered an unheld edition'
    Assert-Case ('without' -notin (Get-ToolSchema $writer -Leave).PSObject.Properties.Name) 'Offered a change to guidance in solitude'
    Assert-Case ($null -eq (Read-LineArguments $writer @{when='after_reply'; text=$note})) 'Armed an observation without a player turn'
    Assert-Case ($null -eq (Read-LineArguments $chat @{when='next_exchange'; text=$note; without='deepseek_conversation'; after='try'})) 'Converted an invalid question to an early reminder'
    Assert-Case ($null -eq (Read-LineArguments $chat @{when='next_exchange'; text=$note; without='deepseek_conversation'})) 'Accepted without on an early reminder'
    $observer = New-BridgeObject DialogueRequest @($config, 'player-turn', $null, '伞下有只猫。', $null, 'dialogue', $true)
    Set-BridgeProperty $observer ReviewStore $memory
    Set-BridgeProperty $observer ReviewDataRoot $root
    Set-BridgeProperty $observer ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $observer FutureAvailable $true
    $ask = @{when='after_reply'; text='还问了下一句吗？'}
    $omit = @{without='deepseek_conversation'}
    Assert-Case ($null -ne (Read-LineArguments $observer $ask)) 'Observation forced a change in guidance'
    Assert-Case ($null -eq (Read-LineArguments $observer ($ask + $omit))) 'Accepted unseen guidance'
    Set-BridgeProperty $observer ExploredReply $true
    Set-BridgeProperty $observer SawEveryday $true
    Assert-Case (Get-BridgeProperty (Read-LineArguments $observer ($ask + $omit)) WithoutEveryday) 'Lost one-turn choice'
    foreach ($invalid in @{after='try'}, @{after_minutes=1}, @{without='identity'}) {
        Assert-Case ($null -eq (Read-LineArguments $observer ($ask + $invalid))) 'Mixed observation with another action'
    }
    Write-Output 'PASS optional after-reply question and one previously seen reminder only'
    # Personal time permits looking back, without a player query, an independent
    # generation or any blanket power to change the next answer.
    $alone = New-Turn $ws -Quiet
    Set-BridgeProperty $alone PersonalTime $true
    Set-BridgeProperty $alone FutureAvailable $true
    Set-BridgeProperty $alone ReviewDataRoot $root
    Set-BridgeProperty $alone ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Assert-Case ((Get-BridgeProperty $alone CanHearAgain) -and !(Get-BridgeProperty $alone CanTakeAgain)) 'Quiet read granted a retake or was denied'
    Assert-Case ((Get-BridgeProperty $alone CanRevisitInOwnTime) -and (Get-BridgeProperty $alone ReadLimit) -eq 3 -and
        (Get-BridgeProperty $observer ReadLimit) -eq 2) 'Quiet read budget affected ordinary dialogue'
    Assert-Case ($null -eq (Read-LineArguments $alone $ask)) 'Offered questions before opening speech'
    Assert-Case ((Get-BridgeProperty $observer CanTakePlain) -and !(Get-BridgeProperty $alone CanTakePlain)) 'Private trials escaped the ordinary review budget'
    Assert-Case ((Get-BridgeProperty $alone CanTraceWords) -and !(Get-BridgeProperty $alone OfferWordCheck)) 'Quiet opening advertised word lookup or denied later access'
    Set-BridgeProperty $alone ExploredReply $true
    Assert-Case (Get-BridgeProperty $alone OfferWordCheck) 'Quiet lookback did not expose read-only word lookup'
    Assert-Case ($null -ne (Read-LineArguments $alone $ask) -and $null -eq (Read-LineArguments $alone ($ask + $omit))) 'Quiet observation changed unseen guidance'
    $config.ProactiveScopedReadEnabled = $false
    Assert-Case (!(Get-BridgeProperty $alone OfferWordCheck)) 'Disabled quiet reads still offered word lookup'
    Assert-Case (!(Get-BridgeProperty $alone CanHearAgain) -and !(Get-BridgeProperty $alone CanRevisitInOwnTime) -and
        $null -eq (Read-LineArguments $alone $ask)) 'Disabled quiet reads still exposed old material'
    $config.ProactiveScopedReadEnabled = $true
    Write-Output 'PASS own time, no retake, read permission and separate dialogue budget'
    $edition = Invoke-Encounter $writer @{action='write_draft'; target=$title; content=$body}
    $handle = $edition.draft_ref
    Assert-Case ($handle -and $handle -cin (Get-ToolSchema $writer -Leave).draft_ref.enum) 'Missing held edition'
    $bad = Read-LineArguments $writer @{when='等我下次独处时'; text=$note; after_minutes=30}
    Assert-Case ($null -eq $bad) 'A topic was silently converted to a timer'
    $failure = Invoke-BridgeMethod DeepSeekClient StagePrivateLine @($writer, $memory, $bad, $room) | ConvertFrom-Json
    Assert-Case ($failure.status -eq 'not_executed' -and $failure.meaning.Contains('when=quiet') -and
        !(Get-BridgeProperty $writer StagedLine)) 'Timer rejection was not actionable'
    $fields = @{when='quiet'; text=$note; draft_ref=$handle; after_minutes=30}
    Assert-Case ($null -eq (Read-LineArguments (New-Turn $ws -Quiet) $fields)) 'Accepted stale draft_ref'
    $parsed = Read-LineArguments $writer $fields
    $receipt = Invoke-BridgeMethod DeepSeekClient StagePrivateLine @($writer, $memory, $parsed, $room) | ConvertFrom-Json
    Assert-Case ($receipt.status -eq 'pending_turn_completion' -and $receipt.draft_linked) 'Failed to stage quiet line'
    $staged = Get-BridgeProperty $writer StagedLine
    Assert-Case (((Get-BridgeProperty $staged NotBeforeUtc) - $staged.WrittenAt).TotalMinutes -eq 30) 'Lost self-selected delay'
    Assert-Case (Invoke-BridgeMethod PersistedSelfDraftStore Save @($root, $staged)) 'Failed to persist staged line'
    $record = [IO.File]::ReadAllText($path)
    Assert-Case (!$record.Contains($handle) -and !$record.Contains($title) -and !$record.Contains($body)) 'Leaked draft data to saved line'

    $newer = Invoke-Encounter (New-Turn $ws) @{action='write_draft'; target=$title; content='new version'}
    Assert-Case ($newer.revision -eq 2) 'Did not save second edition'
    $ws = New-BridgeObject SealedEncounterWorkspace @($root)
    $memory = New-BridgeObject MemoryStore @($config, $root)
    $line = Invoke-BridgeMethod PersistedSelfDraftStore LoadValidated @($root, $memory, $room)
    Assert-Case ($line.Text -ceq $note -and $line.WrittenAt -eq $staged.WrittenAt) 'Lost original line or timestamp'
    $chat = New-Turn $ws $line
    Assert-Case ('read_kept' -notin (Get-ToolSchema $chat).action.enum -and
        (Invoke-Encounter $chat $open).status -eq 'not_executed') 'Ordinary chat acquired link'
    $reader = New-Turn $ws $line -Quiet
    Assert-Case ('read_kept' -in (Get-ToolSchema $reader).action.enum -and
        !(Get-BridgeProperty $reader HeldEditionKeys)) 'Missing invitation or premature read'
    Assert-Case ($null -eq (Read-ToolArguments @{action='read_kept'; revision=2}) -and
        $null -eq (Read-ToolArguments @{action='read_kept'; target=$title})) 'Accepted retargeted read_kept'
    $original = Invoke-Encounter $reader $open
    Assert-Case ($original.action -eq 'read_kept' -and $original.revision -eq 1 -and $original.content -ceq $body) 'Wrong kept edition'
    Assert-Case ('share_draft' -in (Get-ToolSchema $reader).action.enum -and
        !($original.PSObject.Properties['handoff'] -and $original.handoff)) 'Unrequested sharing cue or missing manual share'
    $latest = Invoke-Encounter $reader @{action='read_draft'; target=$title}
    Assert-Case ($latest.revision -eq 2 -and $latest.content -ceq 'new version') 'Separate latest read failed'
    Write-Output 'PASS quiet turn-bound draft_ref, persisted selection, opt-in read of v1, separate v2'

    # A successor may inherit sources for withdrawal checks without inheriting a reading invitation.
    $plain = Read-LineArguments $reader @{when='quiet'; text='下一行。'}
    $null = Invoke-BridgeMethod DeepSeekClient StagePrivateLine @($reader, $memory, $plain, $room)
    $next = Get-BridgeProperty $reader StagedLine
    Assert-Case ((Get-BridgeProperty $next Dependencies) -and !(Get-BridgeProperty $next ChosenDraft)) 'Unexpected inherited choice'
    Assert-Case (Invoke-BridgeMethod PersistedSelfDraftStore Save @($root, $next)) 'Cannot save unlinked line'
    $restored = Invoke-BridgeMethod PersistedSelfDraftStore LoadValidated @($root, $memory, $room)
    Assert-Case ($restored.Text -ceq $next.Text -and 'read_kept' -notin (Get-ToolSchema (New-Turn $ws $restored -Quiet)).action.enum) 'Unlinked line gained read_kept'
    Assert-Case (Invoke-BridgeMethod PersistedSelfDraftStore Save @($root, $line)) 'Cannot restore fixture'
    Set-BridgeProperty $reader PrivateLinePermission ([Func[bool]]{ $false })
    Assert-Case ((Invoke-Encounter $reader $open).status -eq 'not_executed') 'Read despite revoked permission'
    Set-BridgeProperty $reader PrivateLinePermission ([Func[bool]]{ $true })
    [IO.File]::WriteAllText((Join-Path $root "encounters/drafts/$title.r1.txt"), 'altered')
    Assert-Case ((Invoke-Encounter $reader $open).status -eq 'unavailable') 'Corrupt edition returned data or fell back'
    Assert-Case ($null -eq (Invoke-BridgeMethod PersistedSelfDraftStore LoadValidated @($root, $memory, $room))) 'Corrupt selection survived reload'
    Assert-Case ((Invoke-Encounter $reader @{action='read_draft'; target=$title}).revision -eq 2) 'Lost unaffected latest edition'
    Write-Output 'PASS unlinked successor, revoked permission and corrupt edition refuse without fallback'

    # Select an edition by reading it. Discard that exact edition, then save under the same title.
    $picker = New-Turn $ws
    $chosen = Invoke-Encounter $picker @{action='read_draft'; target=$title; revision=2}
    $parsed = Read-LineArguments $picker @{when='quiet'; text=$note; draft_ref=$chosen.draft_ref}
    $null = Invoke-BridgeMethod DeepSeekClient StagePrivateLine @($picker, $memory, $parsed, $room)
    $pending = Get-BridgeProperty $picker StagedLine
    Assert-Case ($null -ne (Get-BridgeProperty $pending ChosenDraft)) 'Failed to select read edition'
    # A quiet handover uses the player's subsequent words, never another wakeup.
    $cue = '他主动提起那滴水、窗户或者窗外天色的时候'
    Assert-Case ((Invoke-BridgeMethod MemoryStore DeferredOccasionMatch @('你还记得窗上那滴水吗？', $cue, [double]0)) -gt 0 -and
        (Invoke-BridgeMethod MemoryStore DeferredOccasionMatch @('我喝茶的时候，忘记把灯关了。', $cue, [double]0)) -eq 0) 'Topic alternatives lost their boundaries'
    $origin = [guid]::NewGuid().ToString('N')
    Set-BridgeProperty $pending OriginRequest $origin
    $moving = New-Turn $ws $pending -Quiet
    Set-BridgeProperty $moving FutureAvailable $true
    Assert-Case (Get-BridgeProperty $moving CanDeferQuiet) 'No move from quiet to a topic'
    $same = Invoke-Encounter $moving $open
    $transfer = @{when=$cue; text='先听听后来怎样了。'; draft_ref=$same.draft_ref}
    Assert-Case ($null -eq (Read-LineArguments $moving ($transfer + @{after_minutes=5}))) 'Mixed a timer with a topic'
    $proposal = Read-LineArguments $moving $transfer
    $receipt = Invoke-BridgeMethod DeepSeekClient StagePrivateLine @($moving,$memory,$proposal,$room) | ConvertFrom-Json
    Assert-Case ($receipt.draft_linked -and $receipt.after -eq 'talk') 'No explicit link for later conversation'
    $prepared = Get-BridgeProperty $moving StagedLine
    $status = Invoke-BridgeMethod $memory RecordFuture @($moving,$prepared,[guid]::NewGuid().ToString('N'),$config,$room)
    Assert-Case ($status -eq 'opened' -and (Invoke-BridgeMethod $memory AlreadyDeferred @($origin))) 'Move not committed'
    $duplicate = Invoke-BridgeMethod $memory RecordFuture @($moving,$prepared,[guid]::NewGuid().ToString('N'),$config,$room)
    Assert-Case ($duplicate -eq 'not_kept') 'Same slot moved twice'
    Write-Output 'PASS quiet handover, distinct topic alternatives, exact version and no duplicate'
    $later = New-Turn $ws $pending -Quiet
    $other = New-Turn $ws
    $held = Invoke-Encounter $other @{action='read_draft'; target=$title}
    Assert-Case ($null -eq (Read-LineArguments $other @{when='next_exchange'; text=$note; draft_ref=$held.draft_ref})) 'Accepted a link for next_exchange'
    # A direct choice needs no idle interval, room, scheduler or code engine.
    $config.ProactiveEnabled = $false
    $direct = New-Turn $ws
    Set-BridgeProperty $direct LineAtStart $null
    Set-BridgeProperty $direct FutureAvailable $true
    $imprint = Invoke-Encounter $direct @{action='read_draft'; target=$title; revision=2}
    $options = Get-ToolSchema $direct -Leave
    Assert-Case ($imprint.draft_ref -cin $options.draft_ref.enum -and
        'reading_ref' -notin $options.PSObject.Properties.Name) 'Spurious program or missing direct option'
    $choice = @{when=$cue; text=$note; draft_ref=$imprint.draft_ref}
    $toTalk = Read-LineArguments $direct ($choice + @{after='talk'})
    Assert-Case ($null -ne $toTalk -and (Get-BridgeProperty $toTalk ChosenDraft) -and
        !(Get-BridgeProperty $toTalk ChosenReading)) 'Direct edition choice lost'
    Assert-Case ($null -eq (Read-LineArguments $direct ($choice + @{after='try'})) -and
        $null -eq (Read-LineArguments $direct ($choice + @{after='talk'; reading_ref='#read0000000000'}))) 'Accepted mismatched or invented trial'
    $config.ProactiveEnabled = $true
    Write-Output 'PASS direct edition with proactive tools off, no invented method'

    $discard = Invoke-Encounter $other @{action='discard'; target=$title}
    Assert-Case ($discard.status -eq 'discarded') 'Failed to discard selected edition'
    $third = Invoke-Encounter $other @{action='write_draft'; target=$title; content='replacement'}
    Assert-Case ($third.revision -eq 3 -and (Invoke-Encounter $later $open).status -eq 'unavailable') 'Discarded selection returned replacement'
    Write-Output 'PASS read-based selection, next_exchange rejection, discarded edition stays unavailable after replacement'
    # Renewals consume time, not evidence of producing something new.
    $again = New-Turn $ws $staged -Quiet
    $nextTimer = Read-LineArguments $again @{when='quiet'; text='same'; after_minutes=1}
    Assert-Case ($null -ne $nextTimer) 'Missing follow-up timer'
    $savedText = @{action='write_draft'; target='Clock'; content='a new line on a separate page'}
    Set-BridgeProperty $ws SimulateWriteFailureForTests $true
    $failed = Invoke-Encounter $again $savedText
    Set-BridgeProperty $ws SimulateWriteFailureForTests $false
    Assert-Case ($failed.status -eq 'failed') 'Failed write reported saved'
    $fresh = Invoke-Encounter $again $savedText
    Assert-Case ($fresh.status -eq 'saved' -and $fresh.revision -eq 1) 'New draft missed'
    $copy = New-Turn $ws $staged -Quiet
    $duplicate = Invoke-Encounter $copy $savedText
    Assert-Case ($duplicate.revision -eq 2) 'Duplicate text did not keep its own edition'
    # The static pacing check resolves the controller's base type and game
    # fields. Load the same build references as Test-MemoryReceipt, no game.
    if (!$ReferenceRoot) {
        $plugin = Get-Item -LiteralPath $AssemblyPath
        $ReferenceRoot = $plugin.DirectoryName
        if (!(Test-Path -LiteralPath "$ReferenceRoot/UnityEngine.CoreModule.dll")) {
            for ($p = $plugin.Directory; $p; $p = $p.Parent) {
                $candidate = Join-Path $p.FullName '.temp/publicizer/refs'
                if (Test-Path -LiteralPath "$candidate/UnityEngine.CoreModule.dll") {
                    $ReferenceRoot = $candidate
                    break
                }
            }
        }
    }
    foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $ref = Join-Path $ReferenceRoot $file
        Assert-Case (Test-Path -LiteralPath $ref -PathType Leaf) "Provide -ReferenceRoot with the Mono build references ($file)"
        $null = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ref).Path)
    }
    $delays = foreach ($n in 0..6) { Invoke-BridgeMethod BridgeController RenewalDelaySeconds @($n) }
    Assert-Case (($delays -join ',') -eq '0,0,1800,3600,7200,14400,14400') 'Expected one freely timed renewal then capped backoff'
    Write-Output 'PASS timed renewal independent of saved editions, failed writes, bounded pacing'

    $pace = New-BridgeObject ProactivePacingState
    $localTime = [datetime]::Today.AddHours(9)
    Invoke-BridgeMethod $pace MarkDispatched @([single]60, 'unfinished_topic', $localTime, $config)
    Assert-Case ('unfinished_topic' -notin (Invoke-BridgeMethod $pace BuildSuppressedKinds @([single]5000,$localTime))) 'Lost opening retry'
    Invoke-BridgeMethod $pace MarkDispatched @([single]5000, 'unfinished_topic', $localTime, $config)
    $laterKinds = Invoke-BridgeMethod $pace BuildSuppressedKinds @([single]28000,$localTime)
    Assert-Case ('unfinished_topic' -in $laterKinds -and 'quiet_presence' -notin $laterKinds) 'Opening retry leaked across kinds or failed to stop'
    Write-Output 'PASS one opening retry, other initiatives remain eligible'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($root) -match '^quiet-draft-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
