#requires -Version 7.2
# Synthetic only. Commit the model's explicit choices using the ordinary
# reflection parser. Resolve returned references through the actual read tool.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Save-CitationQuestion([int[]] $chosen, [string] $idea, [string] $prior = '', [string] $relation = '') {
    $target = if ($prior) { New-BridgeObject B1Ref @('b1',$prior,'','history') }
    $window = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),
        $target,[Threading.CancellationToken]::None,$latest,$null)
    Assert-Case ($null -ne $window) 'No reflection window'
    try {
        $offered = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($window) | ConvertFrom-Json
        $references = @(foreach ($at in $chosen) {
            if ($at -eq -1) { $offered.prior_source_anchor.source_ref }
            else { $offered.recent_utterances[$at].source_ref }
        })
        $item = @{ question=$idea; from=$references; scope='当时我的猜测'; conditions='没有问过对方' }
        if ($relation) { $item[$relation] = $offered.target_source_ref }
        $json = @{b1=$item} | ConvertTo-Json -Depth 5 -Compress
        [object[]] $values = @($json.PSObject.BaseObject,$true,$null,$null,$false,$null,$null)
        $parser = $clientType.GetMethod('TryParseB1ReflectionPayload',$members)
        Assert-Case ($parser.Invoke($null,$values)) 'Cannot parse reflection'
        Assert-Case (Invoke-BridgeMethod $window Accept @($values[2],'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Reflection rejected'
        $saved = Invoke-BridgeMethod $memory CommitB1Reconsideration @($window)
        Assert-Case ($saved.Outcome -ceq 'retained') "Unexpected reflection result $($saved.Outcome)"
        $saved.Version
    } finally { $window.Dispose() }
}

function New-CitationRequest {
    $request = New-BridgeObject DialogueRequest @($config,'current',$null,$query,$null,'dialogue',$true)
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewConfigRoot $config.DataDirectory
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $request
}

function Read-CitationArguments($owner, [string] $ref, [string] $scope = 'my_trail', [string] $search = '') {
    $argsJson = @{scope=$scope; question='那时我还想过什么？'; ref=$ref; query=$search} | ConvertTo-Json -Compress
    [object[]] $values = @($argsJson.PSObject.BaseObject,$owner.PSObject.BaseObject,$null,$null)
    if ($parse.Invoke($null,$values)) { $values[2] }
}

function Invoke-CitationRead([string] $ref) {
    $parsed = Read-CitationArguments $request $ref
    Assert-Case ($null -ne $parsed -and $parsed.ThoughtDomain -ceq 'personal_links') "Rejected reference $ref"
    Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$request,$parsed,$memory,
        $derived,$null,[Threading.CancellationToken]::None)
}

function Get-CitationAnchor($turn) {
    $catalog = Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
    $unit = Invoke-BridgeMethod $catalog FindByEvent @($turn.EventId)
    Invoke-BridgeMethod $request RegisterVisibleArchiveUnit @($unit,$null)
}

function Test-CitationCase([string] $case) {
    $root = Join-Path $run $case
    $null = New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Wrong test storage'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $config.TraceEnabled = $false
    $config.SemanticRecallEnabled = $false
    $config.B1ContinuityEnabled = $true
    $config.B1ReflectionEnabled = $true
    $config.EmbodiedVerbsEnabled = $true
    $config.ReviewContextMode = 'on_demand'
    $config.ReviewMaxRecords = 6
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory = New-ReadingStore
    $query = '那天我说过什么？'
    $old = New-ReadingExchange '拐角的黄灯还亮着。' None '我以为那里已经关门了。'
    $seed = Save-ReadingSeed $old '也许那家店开到很晚。'
    $memory = New-ReadingStore
    $inert = New-ReadingExchange '在花架上找到了钥匙。' None '你先放在衣袋里。'
    $reply = if ($case -eq 'long') { ('灯'*699)+'🌙藏在最后的那句话' } else { '我也看见那张红招牌了。' }
    $latest = New-ReadingExchange '店主半夜才回家。' Clicked $reply
    $first = Save-CitationQuestion @(-1,0) '那盏灯是给店主留的吗？' $seed
    $second = Save-CitationQuestion @(-1,1) '红招牌会把黄灯遮住吗？' $seed
    $memory = New-ReadingStore
    $request = New-CitationRequest
    $late = ''
    try {
        $anchor = Get-CitationAnchor $old[0]
        Assert-Case ($anchor -cmatch '^#v[a-f0-9]+$') 'No shown-message handle'
        $outcome = Invoke-CitationRead $anchor
        $list = $outcome.Json | ConvertFrom-Json
        Assert-Case ($list.status -ceq 'ok' -and $list.直接引用.Count -eq 3 -and $list.原话.Count -eq 3) "Unexpected list: $($outcome.Json)"
        Assert-Case ($list.直接引用.my_trail_ref -contains ('b1:'+$seed) -and $list.直接引用.my_trail_ref -contains ('b1:'+$first) -and
            $list.直接引用.my_trail_ref -contains ('b1:'+$second)) 'Lost a direct citation'
        Assert-Case (!$outcome.Json.Contains($old[1].Text) -and !$outcome.Json.Contains($inert[0].Text)) 'Supply or adjacency mistaken for citation'
        $read = Invoke-CitationRead ('b1:'+$first)
        $one = $read.Json | ConvertFrom-Json
        Assert-Case ($one.直接引用.Count -eq 1 -and $one.原话.Count -eq 2 -and
            $one.原话.文字 -contains $old[0].Text -and $one.原话.文字 -contains $latest[0].Text -and
            $one.原话.来源 -contains '玩家点选了莉莉丝给出的选项' -and !$read.Json.Contains($reply)) 'Wrong note or source attribution'
        $never = [Func[bool]] { throw 'Stale dispatch' }
        switch ($case) {
            directory {
                # The separate reflection directory can be empty while a B1 idea exists.
                $options = New-BridgeObject ChatHistoryReadOptions @('focus','',0,0,'',700,'')
                $directory = Invoke-BridgeMethod $memory ReadThoughts @('','',$options,$query,$config)
                Assert-Case ($directory.Status -ceq 'ok' -and $directory.AvailableCount -eq 0) 'Need an empty reflection directory'
                $null = Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$null)
                $empty = Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($directory,$request) | ConvertFrom-Json
                Assert-Case ($empty.next_action.Contains('my_trail') -and $empty.next_action.Contains('b1') -and
                    $empty.remaining_calls -eq 1 -and $empty.records.Count -eq 0) 'Wrong domain or unsolicited content'
                Set-BridgeProperty $directory AvailableCount 1
                $nonempty = Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($directory,$request) | ConvertFrom-Json
                Assert-Case ($null -eq $nonempty.next_action) 'Hint on nonempty directory'
                Set-BridgeProperty $directory AvailableCount 0
                $config.B1ContinuityEnabled = $false
                $disabled = Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($directory,$request) | ConvertFrom-Json
                Assert-Case ($null -eq $disabled.next_action) 'Hint with B1 disabled'
                $config.B1ContinuityEnabled = $true
                $config.ReviewContextSlimSchema = $false
                $wide = Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($directory,$request) | ConvertFrom-Json
                Assert-Case ($null -eq $wide.next_action) 'Slim hint on full schema'
                $config.ReviewContextSlimSchema = $true
                $config.PreviousSessionOnDemandEnabled = $false
                $off = Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($directory,$request) | ConvertFrom-Json
                Assert-Case ($null -eq $off.next_action) 'Unavailable trail offered'
                $config.PreviousSessionOnDemandEnabled = $true
                $null = Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$null)
                $last = Invoke-BridgeMethod DeepSeekClient ThoughtReadJson @($directory,$request) | ConvertFrom-Json
                Assert-Case ($null -eq $last.next_action -and $last.remaining_calls -eq 0) 'Offered new reading past the call limit'
                return
            }
            navigation {
                $uncited = Invoke-CitationRead (Get-CitationAnchor $old[1])
                Assert-Case ($uncited.Json.Contains('no_matching_retained_trail')) 'Same-page answer was counted as a citation'
                $unrelated = Invoke-CitationRead (Get-CitationAnchor $inert[0])
                Assert-Case ($unrelated.Json.Contains('no_matching_retained_trail')) 'Unrelated event acquired an edge'
                $ref = ($one.原话 | Where-Object 文字 -CEQ $latest[0].Text).archive_search_ref
                Assert-Case ($null -eq (Read-CitationArguments $request $ref 'archive_search')) 'Unpublished handle accepted'
                $null = Invoke-BridgeMethod $request RegisterReviewOutcome @($read, [Action]{})
                $go = Read-CitationArguments $request $ref 'archive_search'
                Assert-Case ($null -ne $go -and $go.Traversal.ShownOnly -and $go.Message.Reference -ceq ('utterance/'+$latest[0].EventId)) 'Cannot return to exact shown utterance'
                $client = New-BridgeObject DeepSeekClient @($null,$null)
                try {
                    $back = Invoke-BridgeMethod $client ExecuteExperienceTraversal @($config,$request,$go,$memory,
                        [Threading.CancellationToken]::None,$derived,$null)
                    Assert-Case ($back.Json.Contains($latest[0].Text) -and $back.Json.Contains($latest[1].Text)) 'Did not read original exchange'
                } finally { $client.Dispose() }
                $third = New-CitationRequest
                try { Assert-Case ($null -eq (Read-CitationArguments $third $ref)) 'Cross-request reference accepted' }
                finally { $third.Dispose() }
                Assert-Case ($null -eq (Read-CitationArguments $request $anchor 'my_trail' '其它话题')) 'Reference and query merged'
                Assert-Case ($null -eq (Read-CitationArguments $request '#vnotreal')) 'Forged reference accepted'
                Assert-Case ($null -eq (Read-CitationArguments $request 'b1:broken')) 'Malformed note accepted'
                $deps = (Get-BridgeProperty $outcome OpenedTrail).Evidence
                Assert-Case ($deps.Id -contains $first -and $deps.Id -contains $second -and $deps.Id -contains $old[0].EventId -and
                    $deps.Id -notcontains $inert[0].EventId -and $null -eq $outcome.SourceRecords) 'Missing private-line dependencies or added write aliases'
                return
            }
            omission {
                Set-BridgeProperty $outcome InspectionBodiesOmitted $true
                $null = Invoke-BridgeMethod $request RegisterReviewOutcome @($outcome,[Action]{})
                foreach ($ref in $list.原话.archive_search_ref) {
                    Assert-Case ($null -eq (Read-CitationArguments $request $ref)) 'Omitted quote gained a handle'
                }
                $config.ReviewMaxRecords = 2
                $small = Invoke-CitationRead ('b1:'+$first) | Select-Object -ExpandProperty Json | ConvertFrom-Json
                Assert-Case ($small.原话.Count -eq 1 -and $small.直接引用[0].略去引文数 -eq 1) 'Read cap ignored or omission hidden'
            }
            long {
                Assert-Case (!$outcome.Json.Contains('藏在最后') -and $outcome.Json.Contains('〔以下略〕')) 'Long reply not bounded'
                $row = $list.原话 | Where-Object { $_.文字 -like '灯*' }
                Assert-Case ($null -ne $row -and !$row.archive_search_ref) 'Truncated reply got a handle'
                return
            }
            revision {
                $new = Save-CitationQuestion @(-1,0) '黄灯也可能是给过路人留的吧？' $first revises
                $now = (Invoke-CitationRead $anchor).Json
                Assert-Case ($now.Contains($new) -and !$now.Contains($first) -and $now.Contains($second)) 'Head not replaced independently'
                Assert-Case ((Invoke-CitationRead ('b1:'+$first)).Json.Contains('no_matching_retained_trail')) 'Old head still opened'
            }
            withdrawn { Set-ReadingBoundary ('撤回判断：b1:'+$first) }
            suppressed { Set-ReadingBoundary ('收起判断：b1:'+$first) }
            correction { Set-ReadingBoundary '更正原话：“拐角的黄灯还亮着。”→“那是对面的红灯。”' source_corrected }
            restricted { Set-ReadingBoundary '限制提及：拐角的黄灯' }
            changed { Set-ReadingArchive $latest[0] '' }
            permission {
                $config.PreviousSessionOnDemandEnabled = $false
                $null = Invoke-BridgeMethod ConfigStore Publish @($config)
            }
        }
        Assert-Case (!(Invoke-BridgeMethod $outcome.SourceSnapshot TryUse @($never))) "Stale list in $case"
        Assert-Case (!(Invoke-BridgeMethod $read.SourceSnapshot TryUse @($never))) "Stale note in $case"
    } finally { $request.Dispose() }
}

$base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run = Join-Path $base ('reverse-links-'+[guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR = $run
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $clientType = $assembly.GetType('LilithBridge.DeepSeekClient')
    $parse = $clientType.GetMethods($members) | Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    $derived = [Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    foreach ($case in 'navigation','directory','omission','long','revision','withdrawn','suppressed','correction','restricted','changed','permission') {
        Test-CitationCase $case
        Write-Output "PASS reverse links $case"
    }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    $resolved = (Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $base -and [IO.Path]::GetFileName($resolved) -cmatch '^reverse-links-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
