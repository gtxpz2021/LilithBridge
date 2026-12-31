# Shared synthetic setup. Dot-source after BridgeTestSupport.ps1.
# Save-ReadingSeed can supply an earlier page without citing or comparing it.
function New-ReadingInput([string] $text, [string] $kind) {
    switch ($kind) {
        'Unknown' { return Invoke-BridgeMethod $memory AddHistory @('user',$text,'','chat','',$false,$null,$false) }
        'Attachment' { return Invoke-BridgeMethod $memory AddAttachmentGesture @($text) }
        'Page' {
            $locator = New-BridgeObject ManuscriptReference @('fixture', ('a'*64), 0, 1)
            return Invoke-BridgeMethod $memory AddPageSubmission @($text,$locator,$true)
        }
        'File' {
            $file = New-BridgeObject CellInput @('fixture.txt','示例',$null)
            Set-BridgeProperty $file DeliveredDigest ('b'*64)
            return Invoke-BridgeMethod $memory AddDeliveryGesture @($text,$true,$file)
        }
        default {
            $choice = [Enum]::Parse($assembly.GetType('LilithBridge.ChoiceOutcomeKind'),$kind)
            return Invoke-BridgeMethod $memory AddPlayerInput @($text,$choice)
        }
    }
}
function New-ReadingExchange([string] $text, [string] $kind, [string] $reply) {
    $inputTurn = New-ReadingInput $text $kind
    $id = [guid]::NewGuid().ToString('N')
    $null = Invoke-BridgeMethod $memory BeginReflectionDelivery @($inputTurn.EventId, $id)
    $shown = Invoke-BridgeMethod $memory AddHistory @('assistant',$reply,($id + ':0'),'chat',$inputTurn.EventId,$false,[DateTimeOffset]::UtcNow,$true)
    $null = Invoke-BridgeMethod $memory EndReflectionDelivery @($inputTurn.EventId,$id,'completed',$true,$shown.EventId,1,[DateTimeOffset]::UtcNow)
    $turns = [Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'), 2)
    $turns.SetValue($inputTurn.PSObject.BaseObject,0)
    $turns.SetValue($shown.PSObject.BaseObject,1)
    return ,$turns
}
function Save-ReadingSeed($turns, [string] $idea, [string] $prior = '', [bool] $comparePrior = $true) {
    $target = if ($prior) { New-BridgeObject B1Ref @('b1',$prior,'','history') }
    $step = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$target,[Threading.CancellationToken]::None,$turns,$null)
    Assert-Case ($null -ne $step) 'No setup window'
    try {
        $page = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step) | ConvertFrom-Json
        $who = $page.recent_utterances[0].source_ref
        $note = @{maybe=$idea; from=@($who)}
        if ($prior -and $comparePrior) {
            $note.compare = $page.target_source_ref
            $note.from = @($page.target_source_ref,$who)
        }
        if ($prior -and !$comparePrior) {
            Assert-Case ($page.target_source_ref -and $page.target_source_ref -ne $who) 'Missing independent prior'
        }
        $raw = @{b1=$note} | ConvertTo-Json -Compress -Depth 5
        [object[]] $fields = @($raw.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload',$members)
        Assert-Case ($parser.Invoke($null,$fields)) 'Seed did not parse'
        Assert-Case (Invoke-BridgeMethod $step Accept @($fields[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Seed not accepted'
        $saved = Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
        Assert-Case ((Get-BridgeProperty $saved Outcome) -ceq 'retained') 'Seed not retained'
        Get-BridgeProperty $saved Version
    } finally { $step.Dispose() }
}
function New-ReadingStore {
    $store = New-BridgeObject MemoryStore @($config,$root)
    $null = Invoke-BridgeMethod $store ReadB1Storage @($false,$true)
    $store
}

function Set-ReadingBoundary([string] $command, [string] $reason='') {
    $entry = if ($command -ceq $late) { $latest[0] } else { New-ReadingInput $command None }
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($entry)
    Assert-Case ($null -ne $receipt -and (Get-BridgeProperty $receipt Succeeded)) 'Boundary not installed'
    if ($reason) { Assert-Case ((Get-BridgeProperty $receipt Reason) -ceq $reason) 'Wrong correction result' }
}
# Alter one known synthetic event, then explicitly reload the production archive.
# This simulates missing or changed evidence between observation and use.
function Set-ReadingArchive($turn, [string] $change) {
    $path = Join-Path $root ('sessions/experiences-v1/session-' + $turn.SessionId + '.jsonl')
    Assert-Case ($turn.SessionId -cmatch '^[a-zA-Z0-9_-]+$') 'Unexpected fixture session ID'
    $lines = [IO.File]::ReadAllLines($path)
    $count = 0
    for ($i=0; $i -lt $lines.Length; $i++) {
        $row = [Text.Json.Nodes.JsonNode]::Parse($lines[$i])
        if ($row['EventId'].ToString() -cne $turn.EventId) { continue }
        $count++
        if ($change -eq 'unreadable') { $lines[$i] = '{' }
        else {
            $row['RequestKind'] = [Text.Json.Nodes.JsonValue]::Create([string]$change)
            $lines[$i] = $row.ToJsonString()
        }
    }
    Assert-Case ($count -eq 1) 'Fixture event was not unique'
    [IO.File]::WriteAllLines($path,$lines)
    $null = Invoke-BridgeMethod $memory LoadExperienceCache @($false)
    if ($change -eq 'unreadable') {
        Assert-Case (!(Invoke-BridgeMethod $memory VerifyUserEvidence @($turn.EventId,$turn.Text))) 'Fixture did not remove the evidence'
    }
}
