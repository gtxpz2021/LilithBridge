#requires -Version 7.2
# Synthetic, isolated storage and model-shaped choices. No model or game.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Read-PersonalLinks($turn, [int] $max = 3) {
    Invoke-BridgeMethod $memory ReadPersonalLinks @($turn.EventId,'当时说过什么？',$config,$max)
}

function Open-PersonalExchange([string] $reference) {
    $options = New-BridgeObject ExperienceTraversalOptions @('exchange','',16384)
    [object[]] $argsForPage = @($query,$reference,$config,$options,[Threading.CancellationToken]::None,$null)
    $read = $memory.GetType().GetMethod('CaptureExperienceTraversal',$members)
    $page = $read.Invoke($memory,$argsForPage)
    Assert-Case ($null -ne $page) 'Cannot follow an exchange reference'
    $page
}

function New-PersonalRequest {
    $request = New-BridgeObject DialogueRequest @($config,'current',$null,$query,$null,'dialogue',$true)
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewConfigRoot $config.DataDirectory
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $request
}

function Get-PersonalArguments([string] $ref) {
    $arguments = @{scope='archive_search';question=$query;ref=$ref} | ConvertTo-Json -Compress
    [object[]] $fields = @($arguments.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
        Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    Assert-Case ($parser.Invoke($null,$fields) -and $fields[2].Traversal.Scope -ceq 'exchange') 'Ref rejected by archive_search'
    $fields[2]
}

function Invoke-PersonalDispatch {
    $short = Invoke-BridgeMethod $request RegisterReviewHandle @('discover',$first,'',$fingerprint)
    $parsed = Get-PersonalArguments $short
    $derived = [Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    Invoke-BridgeMethod $client ExecuteExperienceTraversal @($config,$request,$parsed,$memory,
        [Threading.CancellationToken]::None,$derived,$null)
}

function Test-PersonalDispatch([string] $setting) {
    $query = '当时说过什么？'
    $first = 'utterance/'+$old[0].EventId
    $fingerprint = (Open-PersonalExchange $first).Graph.Nodes[0].Unit.VersionFingerprint
    $client = New-BridgeObject DeepSeekClient @($null,$null)
    $request = New-PersonalRequest
    try {
        $outcome = Invoke-PersonalDispatch
        $snapshot = $outcome.SourceSnapshot
        Assert-Case ($outcome.Json.Contains($idea) -and $null -ne $snapshot -and
            (Invoke-BridgeMethod $snapshot IsPermitted)) 'Tool did not admit linked exchange'
        $never = [Func[bool]] { throw 'Dispatched a revoked snapshot' }
        $config.$setting = $false
        $null = Invoke-BridgeMethod ConfigStore Publish @($config)
        Assert-Case (!(Invoke-BridgeMethod $snapshot TryUse @($never))) "Disabled $setting allowed stale note"
        $config.$setting = $true
        $null = Invoke-BridgeMethod ConfigStore Publish @($config)
        Assert-Case (!(Invoke-BridgeMethod $snapshot TryUse @($never))) "Re-enabled $setting revived old snapshot"
        $request.Dispose()
        $request = New-PersonalRequest
        $fresh = Invoke-PersonalDispatch
        Assert-Case ($fresh.Json.Contains($idea) -and (Invoke-BridgeMethod $fresh.SourceSnapshot IsPermitted)) 'Fresh request blocked'
        $slot = $assembly.GetType('LilithBridge.SessionState+LineSlot').GetConstructor($members,$null,
            [Type[]]@($assembly.GetType('LilithBridge.SessionState+PrivateLine')),$null)
        Set-BridgeProperty $request LineAtStart ($slot.Invoke([object[]]@($null)))
        Assert-Case (Get-BridgeProperty $request CanLeaveLine) 'Private line fixture unavailable'
        $deps = $request.GetType().GetProperty('PrivateLineToolDependencies',$members).GetValue($request)
        Set-BridgeProperty $fresh InspectionBodiesOmitted $true
        $null = Invoke-BridgeMethod PrivateLineSourceGuard ObserveReview @($request,$fresh)
        Assert-Case ($deps.Count -eq 0) 'Omitted bodies became private-line sources'
        Set-BridgeProperty $fresh InspectionBodiesOmitted $false
        $null = Invoke-BridgeMethod PrivateLineSourceGuard ObserveReview @($request,$fresh)
        Assert-Case ($deps.Id -contains $version -and $deps.Id -contains $latest[0].EventId -and
            $deps.Id -contains $old[0].EventId) 'Missing note or quotation in private-line provenance'
        $guard = Invoke-BridgeMethod $memory EvaluatePrivateLineDependencies @(,$deps)
        Assert-Case ($guard.Validity.ToString() -ceq 'Valid') "Fresh line denied: $($guard.Reason)"
        Set-ReadingBoundary ('撤回判断：b1:'+$version)
        Assert-Case (!(Invoke-BridgeMethod $fresh.SourceSnapshot TryUse @($never))) 'Withdrawn note still dispatched'
        $guard = Invoke-BridgeMethod $memory EvaluatePrivateLineDependencies @(,$deps)
        Assert-Case ($guard.Validity.ToString() -ceq 'PermanentlyInvalidated') 'Private line lost its withdrawal dependency'
    } finally { $request.Dispose(); $client.Dispose() }
}

function Test-PersonalTraversal {
    $query = '当时说过什么？'
    $request = New-PersonalRequest
    $first = 'utterance/'+$old[0].EventId
    $other = 'utterance/'+$latest[0].EventId
    $plain = Open-PersonalExchange $first
    $page = Invoke-BridgeMethod $memory WithPersonalLink @($plain,$query,$config,'')
    Assert-Case ($null -ne (Get-BridgeProperty $page PersonalReading)) 'No personal reading attached'
    $json = Get-BridgeProperty $page Json
    Assert-Case ($json.Contains($idea) -and $json.Contains($other) -and $json.Contains($old[0].Text) -and
        [Text.Encoding]::UTF8.GetByteCount($json) -le $page.PageBytes) 'Missing thought, locator, or source, or over budget'
    $row = ($json | ConvertFrom-Json).entries[-1]
    $quote = $row.另引的原话[0]
    Assert-Case ($row.entry_kind -ceq 'personal_link' -and $row.当时你把几处旧话写在了一起.你的想法 -ceq $idea -and
        $quote.speaker -ceq '玩家点选了莉莉丝给出的选项' -and $quote.text -ceq $latest[0].Text -and
        $quote.archive_search_ref -ceq $other) 'Incorrect attribution or link'
    $parsed = Get-PersonalArguments $quote.archive_search_ref
    $otherPage = Open-PersonalExchange $parsed.Message.Reference
    $request.Dispose()
    Assert-Case ((Get-BridgeProperty $otherPage Json).Contains($latest[0].Text)) 'Other exchange not readable'
    $back = Invoke-BridgeMethod $memory WithPersonalLink @($otherPage,$query,$config,'')
    Assert-Case ((Get-BridgeProperty $back Json).Contains($first)) 'No return from the other end'
    $omitted = Invoke-BridgeMethod $page Render @($true)
    Assert-Case (!$omitted.Contains($idea) -and !$omitted.Contains($other) -and !$omitted.Contains($version) -and
        !$omitted.Contains($latest[0].Text) -and !$omitted.Contains($old[0].Text)) 'Omission leaked content or locator'
    $use = [Func[bool]] { $true }
    Assert-Case (Invoke-BridgeMethod $memory TryUseExperienceTraversal @($page,$query,$config,$use)) 'Valid reading rejected'
    $blocked = Invoke-BridgeMethod $memory WithPersonalLink @($plain,$query,$config,$latest[0].EventId)
    Assert-Case ($null -eq (Get-BridgeProperty $blocked PersonalReading)) 'Current input reintroduced via a note'
    Set-ReadingBoundary ('撤回判断：b1:'+$version)
    $never = [Func[bool]] { throw 'Attempted to dispatch a withdrawn note' }
    Assert-Case (!(Invoke-BridgeMethod $memory TryUseExperienceTraversal @($page,$query,$config,$never))) 'Withdrawn page accepted'
    Assert-Case (Invoke-BridgeMethod $memory TryUseExperienceTraversal @($plain,$query,$config,$use)) 'Original exchange changed on withdrawal'
    $after = Invoke-BridgeMethod $memory WithPersonalLink @($plain,$query,$config,'')
    Assert-Case ($null -eq (Get-BridgeProperty $after PersonalReading)) 'Withdrawn note restored'
}

# Use only the short references in the actual serialized reflection. -1 is
# the earlier quoted source and -2 tests rejection of an invented reference.
function Save-PersonalNote($turns, [int[]] $indices, [string] $text, [string] $target = '',
    [string] $relation = '', [string] $expected = 'retained') {
    $prior = if ($target) { New-BridgeObject B1Ref @('b1',$target,'','history') }
    $step = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),
        $prior,[Threading.CancellationToken]::None,$turns,$null)
    Assert-Case ($null -ne $step) 'No reflection window'
    try {
        $page = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step) | ConvertFrom-Json
        $refs = @(foreach ($i in $indices) {
            if ($i -eq -2) { 'not-in-this-window' }
            elseif ($i -eq -1) { $page.prior_source_anchor.source_ref }
            else { $page.recent_utterances[$i].source_ref }
        })
        $note = @{question=$text; from=$refs; scope='我当时的猜测'; conditions='也许只是巧合'}
        if ($relation) { $note[$relation] = $page.target_source_ref }
        $raw = @{b1=$note} | ConvertTo-Json -Compress -Depth 5
        [object[]] $fields = @($raw.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)
        Assert-Case ($parser.Invoke($null,$fields)) 'Unexpected parse failure'
        Assert-Case (Invoke-BridgeMethod $step Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Not accepted'
        $saved = Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
        Assert-Case ((Get-BridgeProperty $saved Outcome) -ceq $expected) "Unexpected note outcome, expected $expected"
        Get-BridgeProperty $saved Version
    } finally { $step.Dispose() }
}

function Test-VoiceUnit([string] $kind) {
    $id = [guid]::NewGuid().ToString('N')
    $line = '船上挂了一盏翡翠宫灯，船夫睡着以后，岸上的人还在盯着它挪动。'
    $parts = @($line)
    if ($kind -eq 'many') { $parts = [string[]]$line.ToCharArray() }
    elseif ($kind -ne 'single') { $parts = @($line.Substring(0,7),$line.Substring(7)) }
    $inputRow = New-ReadingInput '那位船夫后来怎么样了？' None
    $turns = [Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),($parts.Count+1))
    $turns.SetValue($inputRow.PSObject.BaseObject,0)
    for ($i=0; $i -lt $parts.Count; $i++) {
        $index = switch ($kind) {
            gap { 2*$i }
            reversed { 1-$i }
            headless { $i+1 }
            default { $i }
        }
        $turn = Invoke-BridgeMethod $memory AddHistory @('assistant',$parts[$i],($id+':'+$index),'chat',
            $inputRow.EventId,$false,[DateTimeOffset]::UtcNow,$true)
        $turns.SetValue($turn.PSObject.BaseObject,($i+1))
    }
    if ($kind -eq 'partial') { [array]::Resize([ref]$turns,2) }
    $step = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),
        $null,[Threading.CancellationToken]::None,$turns,$null)
    Assert-Case ($null -ne $step) 'Missing voice fixture'
    try {
        $page = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step) | ConvertFrom-Json
        $packet = $step.GetType().GetField('Packet',$members).GetValue($step)
        if ($kind -in 'partial','headless','gap','reversed') {
            Assert-Case ($page.recent_utterances.Count -eq 1 -and $page.recent_utterances[0].speaker -ceq 'user' -and
                $packet.ShortRefs.Count -eq 1) 'Incomplete reply gained a citation'
            return
        }
        Assert-Case ($page.recent_utterances.Count -eq 2 -and $page.recent_utterances[1].speaker -ceq 'assistant' -and
            $page.recent_utterances[1].text -ceq $line -and $packet.ShortRefs.Count -eq 2 -and
            $packet.Footprint.Count -eq $turns.Length) 'Display splits changed speech attribution or citations'
        $private = '我喜欢这艘船。'
        $null = Save-PersonalNote $turns @(1) $private
        $null = Save-PersonalNote $turns @(1,1) $private '' '' unchanged
        Assert-Case (@(Read-PersonalLinks $turns[1]).Count -eq 0) 'One reply linked to itself'
        $version = Save-PersonalNote $turns @(-1,1) $idea $seed
        $memory = New-ReadingStore
        $link = Read-PersonalLinks $turns[-1]
        Assert-Case ($link.NoteText -ceq $idea -and $link.UnitKeys.Count -eq 2 -and
            $link.EventIds.Length -eq $turns.Length -and $link.EventIds[-1] -ceq $turns[-1].EventId) 'Wrong speech identity'
        $query = '当时说过什么？'
        $plain = Open-PersonalExchange ('utterance/'+$old[0].EventId)
        $linked = Invoke-BridgeMethod $memory WithPersonalLink @($plain,$query,$config,'')
        $wire = Get-BridgeProperty $linked Json | ConvertFrom-Json
        Assert-Case ($wire.entries[-1].另引的原话.Count -eq 1 -and
            $wire.entries[-1].另引的原话[0].text -ceq $line) 'Other side did not receive one whole speech'
        Set-ReadingBoundary '限制提及：翡翠宫灯'
        Assert-Case (@(Read-PersonalLinks $old[0]).Count -eq 0) 'Restriction across fragments bypassed'
    } finally { $step.Dispose() }
}

function Test-ReplyGrowth([bool] $sameReply) {
    $id = $latest[1].EventId.Split(':')[0]
    $step = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),
        $null,[Threading.CancellationToken]::None,$latest,$null)
    try {
        $version = Save-PersonalNote $latest @(-1,1) $idea $seed
        $extra = if ($sameReply) { $id+':1' } else { [guid]::NewGuid().ToString('N')+':0' }
        $tail = Invoke-BridgeMethod $memory AddHistory @('assistant','岸边倒是有人。',$extra,'chat',
            $latest[0].EventId,$false,[DateTimeOffset]::UtcNow,$true)
        $complete = [Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),3)
        $latest.CopyTo($complete,0)
        $complete.SetValue($tail.PSObject.BaseObject,2)
        $current = Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step)
        if (!$sameReply) {
            Assert-Case $current 'A separate reply invalidated an unrelated citation'
            $independent = Save-PersonalNote $complete @(1,2) '我又说了一句别的。'
            $link = Read-PersonalLinks $tail
            Assert-Case ($link.NoteVersion -ceq $independent -and $link.UnitKeys.Length -eq 2) 'Separate replies merged'
            return
        }
        Assert-Case (!$current) 'A late bubble was spliced into an in-flight source'
        $repeat = Save-PersonalNote $complete @(-1,1) $idea $seed '' unchanged
        Assert-Case ($repeat -ceq $version) 'A second delivery fragment manufactured a second association'
        $memory = New-ReadingStore
        $oldLink = Read-PersonalLinks $old[0]
        Assert-Case ($oldLink.NoteVersion -ceq $version -and $oldLink.EventIds.Length -eq 2 -and
            $oldLink.EventIds -notcontains $extra) 'Old citation silently acquired later words'
        $query = '当时说过什么？'
        $plain = Open-PersonalExchange ('utterance/'+$old[0].EventId)
        $page = Invoke-BridgeMethod $memory WithPersonalLink @($plain,$query,$config,'')
        Assert-Case (!(Get-BridgeProperty $page Json).Contains($tail.Text)) 'Partial source widened the quote'
    } finally { $step.Dispose() }
}

function Test-PersonalCase([string] $name) {
    $root = Join-Path $run $name
    $null = New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $config.SemanticRecallEnabled = $false
    $config.TraceEnabled = $false
    $config.B1ContinuityEnabled = $true
    $config.B1ReflectionEnabled = $true
    $config.EmbodiedVerbsEnabled = $true
    $config.ReviewContextMode = 'on_demand'
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory = New-ReadingStore
    $late = ''
    $old = New-ReadingExchange '车票背面的码头叫睡帽渡口。' None '那船夫戴不戴帽子？'
    $seed = Save-ReadingSeed $old '再看看码头上的船夫。'
    $memory = New-ReadingStore
    $latest = New-ReadingExchange '小故事的末尾有一只纸船。' Clicked '船上没有人。'
    $idea = '这艘船会不会驶回那张车票？'
    if ($name -eq 'host_pair') {
        # A program-bound two-occasion entry is still readable as an idea.
        # It must not present the citation choice as her own.
        $prior = New-BridgeObject B1Ref @('b1',$seed,'','history')
        $step = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),
            $prior,[Threading.CancellationToken]::None,$latest,$null)
        $pair = $null
        try {
            $packet = $step.GetType().GetField('Packet',$members).GetValue($step)
            $before = $packet.Materials | Where-Object { $_.DependencyRole -eq 'prior_source_anchor' }
            $after = $packet.Materials | Where-Object { $_.DependencyRole -eq 'trigger' }
            $one = [Array]::CreateInstance($after.GetType(),1)
            $one.SetValue($after.PSObject.BaseObject,0)
            $pair = Invoke-BridgeMethod $memory FromOriginalWords @($step,$before,$one,[Threading.CancellationToken]::None)
            Assert-Case ($null -ne $pair) 'No two-occasion packet'
            $page = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($pair)
            $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('ReadOriginalWords',$members)
            [object[]] $fields = @('{"b1":"我还没想好。"}',$page.PSObject.BaseObject,$null)
            Assert-Case ($parser.Invoke($null,$fields)) 'Pair parse failed'
            Assert-Case (Invoke-BridgeMethod $pair Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Pair rejected'
            $saved = Invoke-BridgeMethod $memory CommitB1Reconsideration @($pair)
            Assert-Case ((Get-BridgeProperty $saved Outcome) -ceq 'retained') 'Pair not saved'
        } finally { if ($pair) { $pair.Dispose() }; $step.Dispose() }
        $memory = New-ReadingStore
        Assert-Case (@(Read-PersonalLinks $old[0]).Count -eq 0) 'Program pair became personal'
        return
    }
    if ($name -in 'single','bubbles','many','partial','headless','gap','reversed') {
        Test-VoiceUnit $name
        return
    }
    if ($name -in 'late_part','separate') { Test-ReplyGrowth ($name -eq 'late_part'); return }
    $version = Save-PersonalNote $latest @(-1,0) $idea $seed
    $memory = New-ReadingStore
    $from = Read-PersonalLinks $old[0]
    $to = Read-PersonalLinks $latest[0]
    Assert-Case ($from.NoteVersion -ceq $version -and $to.NoteVersion -ceq $version -and
        $from.Fingerprint -ceq $to.Fingerprint -and $from.NoteText -ceq $idea -and
        $from.Nature -ceq 'question' -and $from.Conditions -ceq '也许只是巧合' -and
        ($from.EventIds -join '|') -ceq ($old[0].EventId+'|'+$latest[0].EventId)) 'Wrong cross-session link'
    Assert-Case (@(Read-PersonalLinks $latest[1]).Count -eq 0) 'Uncited context became a link'
    switch ($name) {
        traversal { Test-PersonalTraversal }
        dispatch { Test-PersonalDispatch B1ContinuityEnabled }
        previous { Test-PersonalDispatch PreviousSessionOnDemandEnabled }
        identity {
            $other = New-ReadingExchange $latest[0].Text None '同文，不同的一回。'
            Assert-Case (@(Read-PersonalLinks $other[0]).Count -eq 0) 'Matched by text'
            $next = Save-PersonalNote $other @(-1,0) $idea $seed
            Assert-Case ($version -cne $next -and @(Read-PersonalLinks $old[0]).Count -eq 2) 'Different citation lost'
            $repeat = Save-PersonalNote $other @(0,-1) $idea $seed '' unchanged
            Assert-Case ($next -ceq $repeat -and @(Read-PersonalLinks $old[0] 1).Count -eq 1) 'Reordered duplicate or limit'
            $null = Save-PersonalNote $other @(0,-2) $idea $seed '' invalid_reconsideration_choice
            $config.B1ContinuityEnabled = $false
            Assert-Case (@(Read-PersonalLinks $old[0]).Count -eq 0) 'Disabled memory leaked'
            $config.B1ContinuityEnabled = $true
            $config.PreviousSessionOnDemandEnabled = $false
            Assert-Case (@(Read-PersonalLinks $old[0]).Count -eq 0) 'Reading disabled'
            return
        }
        revision {
            $new = Save-PersonalNote $latest @(-1,0) '会不会只是碰巧画了两艘船？' $version revises
            $memory = New-ReadingStore
            $changed = Read-PersonalLinks $old[0]
            Assert-Case ($changed.NoteVersion -ceq $new -and $changed.Relation -ceq 'revises' -and
                $changed.Fingerprint -cne $from.Fingerprint -and @(Read-PersonalLinks $latest[0]).Count -eq 1) 'Stale head'
            Set-ReadingBoundary ('撤回判断：b1:'+$new)
        }
        alternate {
            $another = Save-PersonalNote $latest @(-1,0) '这次也许只是看见了相似的形状？' $version compare
            Assert-Case (@(Read-PersonalLinks $old[0]).Count -eq 2) 'Alternative replaced the original'
            Set-ReadingBoundary ('删除判断：b1:'+$version)
        }
        correction { Set-ReadingBoundary '更正原话：“车票背面的码头叫睡帽渡口。”→“码头在信封上。”' source_corrected }
        restricted { Set-ReadingBoundary '限制提及：睡帽渡口' }
        suppressed { Set-ReadingBoundary ('收起判断：b1:'+$version) }
        changed { Set-ReadingArchive $latest[0] '' }
        missing { Set-ReadingArchive $old[0] unreadable }
    }
    $memory = New-ReadingStore
    Assert-Case (@(Read-PersonalLinks $old[0]).Count -eq 0 -and @(Read-PersonalLinks $latest[0]).Count -eq 0) "Stale link in $name"
}

$base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run = Join-Path $base ('personal-links-'+[guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR = $run
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach ($name in 'identity','revision','alternate','correction','restricted','suppressed','changed','missing','host_pair',
        'single','bubbles','many','partial','headless','gap','reversed','late_part','separate','traversal','dispatch','previous') {
        Test-PersonalCase $name
        Write-Output "PASS personal links $name"
    }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    $resolved = (Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $base -and [IO.Path]::GetFileName($resolved) -cmatch '^personal-links-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
