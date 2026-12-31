#requires -Version 7.2
# Offline synthetic reflection -> sources -> exact utterance, with production
# parsing, call accounting, snapshots and receipt formatting.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function New-ThoughtRequest([bool] $alone) {
    $query = if ($alone) { '' } else { '我想翻一翻之前的笔记。' }
    $event = if ($alone) { '' } else { (New-ReadingInput $query None).EventId }
    $request = New-BridgeObject DialogueRequest @($config,$event,$null,$query,$null,'dialogue',(!$alone))
    if ($alone) {
        foreach ($name in 'IsAutonomousImpulse','IsOrdinaryParticipation','PersonalTime') {
            Set-BridgeProperty $request $name $true
        }
    }
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewConfigRoot $config.DataDirectory
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $request
}

function Read-ThoughtArguments($locator) {
    $json = $locator | ConvertTo-Json -Compress
    [object[]] $values = @($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    if ($parse.Invoke($null,$values)) { $values[2] }
}

function Invoke-ThoughtStep($locator, [switch] $ExpectLimit) {
    $step = Read-ThoughtArguments $locator
    Assert-Case ($null -ne $step) "Invalid locator $($locator | ConvertTo-Json -Compress)"
    [object[]] $values = @($false,$null,$step.PSObject.BaseObject)
    $accepted = $request.GetType().GetMethod('TryAcceptReviewCall',$members).Invoke($request,$values)
    if ($ExpectLimit) {
        Assert-Case (!$accepted -and $values[1] -eq 'limit_calls') 'Read bypassed call limit'
        return
    }
    Assert-Case $accepted "Call rejected $($values[1])"
    $method = switch ($step.Mode) {
        'message' { 'ExecuteLogicalMessageRead' }
        'artifact' { 'ExecuteDayArtifacts' }
        'thought' { 'ExecuteThoughtRead' }
        default { throw 'Wrong read mode' }
    }
    Invoke-BridgeMethod $client $method @($config,$request,$step,$memory,[Threading.CancellationToken]::None,$derived,$null)
}

function Register-ThoughtPage($outcome) {
    $register = [Action]{
        $request.GetType().GetProperty('ReviewSuppliedText',$members).GetValue($request).Add($outcome.Json)
        $null = Invoke-BridgeMethod $request OfferReading @($outcome)
    }
    Assert-Case (Invoke-BridgeMethod $request RegisterReviewOutcome @($outcome,$register)) 'Page registration denied'
    $receipt = $outcome.Json | ConvertFrom-Json -AsHashtable
    Assert-Case ($receipt.status -ceq 'ok') "Page denied $($outcome.Json)"
    $receipt
}

$base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$root = Join-Path $base ('thought-sources-'+[guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $clientType = $assembly.GetType('LilithBridge.DeepSeekClient')
    $client = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($clientType)
    $parse = $clientType.GetMethods($members) | Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    $derived = [Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Wrong test storage'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $true
    $config.TraceEnabled = $false
    $config.SemanticRecallEnabled = $false
    $config.B1ContinuityEnabled = $true
    $config.B1ReflectionEnabled = $true
    $config.EmbodiedVerbsEnabled = $true
    $config.ReviewContextMode = 'on_demand'
    $config.ReviewContextSlimSchema = $true
    $config.ProactiveScopedReadEnabled = $true
    $config.MemoryDreamsEnabled = $true
    $config.ReviewMaxRecords = 6
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory = New-ReadingStore
    $pair = New-ReadingExchange '拐角的黄灯还亮着。' None '我以为那里已经关门了。'
    $note = New-BridgeObject MemoryTurn
    $note.EventId = [guid]::NewGuid().ToString('N')
    $note.RecallId = [guid]::NewGuid().ToString('N')
    $note.SourceEventIds = [string[]]@($pair[0].EventId)
    $note.SessionId = $pair[0].SessionId
    $note.Revision = 1
    $note.Role = 'assistant'
    $note.Kind = 'reflection.note'
    $note.Origin = 'reflection'
    $note.Source = 'model_reflection'
    $note.Validity = 'inferred'
    $note.LifecycleState = 'active'
    $note.Text = '我猜那家店开到很晚。' + ('字' * 130) + '收尾'
    $memory.GetType().GetField('_reflectionNotes',$members).GetValue($memory).Add($note.PSObject.BaseObject)
    $focus = @{scope='my_thoughts'; question='当时我猜了什么？'}
    $menu = (Invoke-BridgeMethod ReviewContext ToolDefinitionSlim @('',$false,$true,$false,$false,$false,$false,$false,$false,$false,$false,$false,$false,$false)).function.parameters
    $request = New-ThoughtRequest $true
    try {
        $outcome = Invoke-ThoughtStep $focus
        $unregistered = ($outcome.Json | ConvertFrom-Json -AsHashtable).records[0].read_sources_with
        Assert-Case ($null -eq (Read-ThoughtArguments $unregistered)) 'Preview-only handle accepted'
        $directory = Register-ThoughtPage $outcome
        $row = $directory.records[0]
        Assert-Case ($row.body_kind -ceq 'directory_excerpt' -and $row.text.Length -eq 120) 'Unexpected directory'
        $locator = $row.read_sources_with
        Assert-Case ($locator.scope -ceq 'my_thoughts' -and $locator.ref -ceq ('sources:'+$row.history_ref)) 'Wrong source locator'
        Assert-Case ($menu.properties.scope.enum -contains $locator.scope -and
            !($menu.required | Where-Object { !$locator[$_] }) -and
            !($locator.Keys | Where-Object { !$menu.properties.ContainsKey($_) })) 'Locator outside advertised tool schema'
        foreach ($bad in @(@{ref='sources:#999'},@{ref='message:'+$row.history_ref},@{ref=$locator.ref;query='另查'},@{ref=$locator.ref;mode='message'})) {
            Assert-Case ($null -eq (Read-ThoughtArguments ($focus+$bad))) 'Accepted mixed or unissued locator'
        }
        $sources = Invoke-ThoughtStep $locator
        $sourcePage = Register-ThoughtPage $sources
        $source = $sourcePage.records[0]
        Assert-Case ($sourcePage.history_scope -ceq 'sources' -and $sourcePage.records.Count -eq 1 -and
            $source.body_kind -ceq 'source_locator' -and $source.text -ceq '' -and !$sources.Json.Contains($pair[0].Text)) 'Source page leaked text'
        Assert-Case ($source.original_message.ref -ceq ('message:'+$source.history_ref)) 'Missing original locator'
        Assert-Case ($null -eq (Read-ThoughtArguments ($focus+@{ref='sources:'+$source.history_ref}))) 'Utterance treated as note'
        $config.ExperienceArchiveEnabled = $false
        Assert-Case ($null -eq (Read-ThoughtArguments $source.original_message)) 'Revoked original still resolved'
        $config.ExperienceArchiveEnabled = $true
        $message = Invoke-ThoughtStep $source.original_message
        $null = Register-ThoughtPage $message
        Assert-Case ($message.Json.Contains($pair[0].Text) -and !$message.Json.Contains($pair[1].Text)) 'Wrong original utterance'
        Invoke-ThoughtStep $locator -ExpectLimit
        Write-Output 'PASS slim directory -> sources -> original, preview and wrong type rejected, budget respected'
    } finally { $request.Dispose() }
    $request = New-ThoughtRequest $false
    try {
        $handler = $request.GetType().GetProperty('CellHandler',$members)
        $handler.SetValue($request, [Management.Automation.LanguagePrimitives]::ConvertTo({throw 'Unexpected code execution'},$handler.PropertyType))
        Assert-Case ($null -eq (Read-ThoughtArguments $locator)) 'Previous request handle inherited'
        $row = (Register-ThoughtPage (Invoke-ThoughtStep $focus)).records[0]
        Assert-Case ($null -eq (Invoke-BridgeMethod $request Reading @('#seen1'))) 'Directory supplied as JS body'
        $record = (Register-ThoughtPage (Invoke-ThoughtStep $row.read_record_with)).records[0]
        Assert-Case ($record.text -ceq $note.Text -and $record.record_complete -and !$record.read_sources_with) 'Record read or exhausted locator failed'
        $cell = Invoke-BridgeMethod $request Reading @('#seen1')
        Assert-Case ($null -ne $cell) 'Missing JS record'
        Assert-Case (($cell.Text | ConvertFrom-Json).records[0].text -ceq $note.Text) 'JS record input changed'
        Invoke-ThoughtStep $row.read_sources_with -ExpectLimit
        Write-Output 'PASS direct record, JS input and two-call limit'
    } finally { $request.Dispose() }
    $config.ReviewContextSlimSchema = $false
    $request = New-ThoughtRequest $false
    try {
        $row = (Register-ThoughtPage (Invoke-ThoughtStep @{mode='thought'; history_scope='focus'; question='哪一条？'})).records[0]
        Assert-Case ($row.read_sources_with.history_scope -ceq 'sources' -and $row.read_record_with.history_scope -ceq 'record') 'Legacy locators changed'
        $source = (Register-ThoughtPage (Invoke-ThoughtStep ($row.read_sources_with+@{question='出处？'}))).records[0]
        Assert-Case ($source.original_message.mode -ceq 'message') 'Legacy source failed'
        Write-Output 'PASS legacy thought and message locators'
    } finally { $request.Dispose() }
    $config.ReviewContextSlimSchema = $true
    $request = New-ThoughtRequest $false
    try {
        $row = (Register-ThoughtPage (Invoke-ThoughtStep $focus)).records[0]
        $sources = Invoke-ThoughtStep $row.read_sources_with
        $source = (Register-ThoughtPage $sources).records[0]
        Assert-Case (!$source.original_message -and !$source.read_record_with -and !$source.read_sources_with) 'Exhausted source page still advertises reads'
        $config.ExperienceArchiveEnabled = $false
        Assert-Case (!(Invoke-BridgeMethod $sources.SourceSnapshot IsPermitted)) 'Revoked source still available'
        Write-Output 'PASS exhausted source page and permission revocation'
    } finally { $request.Dispose(); $config.ExperienceArchiveEnabled = $true }
    $request = New-ThoughtRequest $true
    try {
        $day = Invoke-BridgeMethod $note Copy
        $day.EventId = [guid]::NewGuid().ToString('N')
        $day.RecallId = [guid]::NewGuid().ToString('N')
        $day.Kind = 'day.dream'
        $day.Source = 'model_day_task'
        $day.Text = '梦里亮起了蓝灯。'
        $day.DayProvenanceVersion = 2
        $dependency = Invoke-BridgeMethod $memory DayDependency @('utterance',$pair[0])
        $day.SourceDependencies = @($dependency)
        $day.ContextDependencies = @($dependency)
        $memory.GetType().GetField('_dreams',$members).GetValue($memory).Add($day.PSObject.BaseObject)
        $note.SourceDayIds = [string[]]@($day.EventId)
        $row = (Register-ThoughtPage (Invoke-ThoughtStep $focus)).records[0]
        $sources = Register-ThoughtPage (Invoke-ThoughtStep $row.read_sources_with)
        $dayRow = $sources.records | Where-Object kind -eq 'day.dream'
        Assert-Case ($dayRow.day_artifact.scope -ceq 'day_dreams' -and $dayRow.text -ceq '') 'Missing day locator'
        $artifact = Invoke-ThoughtStep $dayRow.day_artifact
        $null = Register-ThoughtPage $artifact
        Assert-Case ($artifact.Json.Contains($day.Text)) 'Wrong source artifact'
        Write-Output 'PASS direct day source -> day_dreams'
    } finally { $request.Dispose() }
    # A request for her own notes may lead to another directory. Neither
    # location is opened until she chooses the next ordinary review call.
    $idea = '也许我只看见了橱窗的灯。'
    $ver = Save-ReadingSeed $pair $idea
    $request = New-ThoughtRequest $true
    try {
        $first = Invoke-ThoughtStep $focus
        $firstPage = Register-ThoughtPage $first
        Assert-Case ($firstPage.records.Count -gt 0 -and !$first.Json.Contains($idea) -and !$first.Json.Contains($ver)) 'Another opinion supplied before a read'
        Assert-Case ($firstPage.ContainsKey('other_directory') -and $null -ne $firstPage.other_directory) 'Nonempty reflection directory did not distinguish the other shelf'
        $other = $firstPage.other_directory
        Assert-Case ($other.ref -ceq 'b1' -and $other.scope -ceq 'my_thoughts' -and $request.ReviewCalls -eq 1) 'Unexpected read or wrong shelf'
        $shelf = Invoke-ThoughtStep $other
        $shelfPage = Register-ThoughtPage $shelf
        $open = $shelfPage.records[0].read_with
        foreach ($ref in @($other,$open)) {
            Assert-Case ($menu.properties.scope.enum -contains $ref.scope -and
                !($menu.required | Where-Object { !$ref[$_] }) -and
                !($ref.Keys | Where-Object { !$menu.properties.ContainsKey($_) })) 'Locator outside advertised slim schema'
        }
        $step = Read-ThoughtArguments $open
        Assert-Case ($step.Mode -eq 'read' -and $step.SourceRefs[0] -ceq ('b1:'+$ver)) 'Exact opinion not located'
        [object[]] $callArgs = @($false,$null,$step.PSObject.BaseObject)
        Assert-Case ($request.GetType().GetMethod('TryAcceptReviewCall',$members).Invoke($request,$callArgs)) 'Exact read not counted'
        $page = Invoke-BridgeMethod $memory ReadExactB1 @($ver,0,'',$config,$true)
        Assert-Case ($page.Json.Contains($idea) -and $page.Json.Contains($pair[0].Text) -and $request.ReviewCalls -eq 3) 'Original or basis missing'
        Invoke-ThoughtStep $other -ExpectLimit
        $spent = (Invoke-BridgeMethod DeepSeekClient B1DirectoryJson @($shelf.B1Directory,$request)) | ConvertFrom-Json -AsHashtable
        Assert-Case (!$spent.records[0]['read_with']) 'Read beyond budget advertised'
        Write-Output 'PASS requested notes -> separate retained directory -> exact original and formation words, three ordinary reads'
    } finally { $request.Dispose() }
    $request = New-ThoughtRequest $true
    try {
        $searched = Register-ThoughtPage (Invoke-ThoughtStep ($focus+@{query='车站'}))
        Assert-Case ($searched.other_directory.query -ceq '车站') 'Directory link dropped the submitted query'
        $match = Register-ThoughtPage (Invoke-ThoughtStep $searched.other_directory)
        Assert-Case ($match.records.Count -eq 0) 'Filtered read expanded to all retained ideas'
        $last = Register-ThoughtPage (Invoke-ThoughtStep $focus)
        Assert-Case (!$last['other_directory']) 'Extra call offered after read limit'
        Write-Output 'PASS targeted search preserves scope, exhausted reads offer no redirect'
    } finally { $request.Dispose() }
    $request = New-ThoughtRequest $false
    try {
        $normal = Register-ThoughtPage (Invoke-ThoughtStep $focus)
        Assert-Case (!$normal['other_directory']) 'Player request acquired unsolicited direction'
        Write-Output 'PASS ordinary player turn unaffected'
    } finally { $request.Dispose() }
    $request = New-ThoughtRequest $true
    $cfg = Get-BridgeProperty $request RequestConfig
    $restore = $cfg.B1ProactiveReadOnlyEnabled
    try {
        $cfg.B1ProactiveReadOnlyEnabled = $false
        $limited = Register-ThoughtPage (Invoke-ThoughtStep $focus)
        Assert-Case (!$limited['other_directory']) 'Offered a disabled read-only shelf'
        Write-Output 'PASS read-only capability disabled'
    } finally { $cfg.B1ProactiveReadOnlyEnabled = $restore; $request.Dispose() }

    $request = New-ThoughtRequest $false
    try {
        $outcome = Invoke-ThoughtStep $focus
        $row = (Register-ThoughtPage $outcome).records[0]
        $note.Text = '同一个标识下已经变了。'
        $stale = Invoke-ThoughtStep $row.read_sources_with
        Assert-Case (($stale.Json | ConvertFrom-Json).status -ne 'ok' -and !$stale.Json.Contains($pair[0].Text)) 'Retargeted stale note'
        Assert-Case (!(Invoke-BridgeMethod $outcome.SourceSnapshot IsPermitted)) 'Old snapshot survived source change'
        Write-Output 'PASS stale note rejected'
    } finally { $request.Dispose() }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    $resolved = (Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $base -and [IO.Path]::GetFileName($resolved) -cmatch '^thought-sources-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
