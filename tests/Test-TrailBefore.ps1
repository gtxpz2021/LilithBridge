#requires -Version 7.2
# Fresh pwsh process, synthetic history. No model, Unity or existing player data.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"

function Add-TrailInput([string] $text, [string] $kind = 'None') {
    $choice = [Enum]::Parse($assembly.GetType('LilithBridge.ChoiceOutcomeKind'), $kind)
    Invoke-BridgeMethod $memory AddPlayerInput @($text, $choice)
}
function Add-TrailBubble($parent, [string] $text, [string] $id = ([guid]::NewGuid().ToString('N') + ':0')) {
    Invoke-BridgeMethod $memory AddHistory @('assistant', $text, $id, 'chat', $parent.EventId, $false, [DateTimeOffset]::UtcNow, $true)
}
function New-TrailRequest {
    $q = '想看那回关于结局的记录。'
    $request = New-BridgeObject DialogueRequest @($config, 'current', $null, $q, $null, 'dialogue', $true)
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $request
}
function Save-TrailIdea($row, $reply, [string] $idea) {
    $turns = [Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'), 2)
    $turns.SetValue($row.PSObject.BaseObject, 0)
    $turns.SetValue($reply.PSObject.BaseObject, 1)
    $step = Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config, [guid]::NewGuid().ToString('N'), $null, [Threading.CancellationToken]::None, $turns, $null)
    Assert-Case ($null -ne $step) 'No B1 window'
    try {
        $page = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step) | ConvertFrom-Json
        $payload = @{ b1 = @{ maybe = $idea; from = @($page.recent_utterances[0].source_ref) } } | ConvertTo-Json -Depth 5 -Compress
        [object[]] $fields = @($payload.PSObject.BaseObject, $true, $null, $null, $false, $null, $null)
        $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('TryParseB1ReflectionPayload', $members)
        Assert-Case ($parser.Invoke($null, $fields)) 'Invalid reflection fixture'
        Assert-Case (Invoke-BridgeMethod $step Accept @($fields[2], 'accepted', $false, [guid]::NewGuid().ToString('N'), 1)) 'B1 not accepted'
        $result = Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
        Assert-Case ((Get-BridgeProperty $result Outcome) -eq 'retained') 'B1 not retained'
    } finally { $step.Dispose() }
}
function Read-TrailArguments($turn, $values) {
    [object[]] $fields = @(($values | ConvertTo-Json -Compress).PSObject.BaseObject, $turn.PSObject.BaseObject, $null, $null)
    $p = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
        Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    if ($p.Invoke($null, $fields)) { $fields[2] }
}
$base = [IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)
$root = Join-Path $base ('trail-before-' + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Data root not isolated'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $config.SemanticRecallEnabled = $false
    $config.B1ContinuityEnabled = $true
    $config.B1ReflectionEnabled = $true
    $config.ReviewContextMode = 'on_demand'
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory = New-BridgeObject MemoryStore @($config, $root)
    $null = Invoke-BridgeMethod $memory ReadB1Storage @($false, $true)
    $same = '我想过很久，还是想不出一个结局。'
    $idea = '潮水退下，纸船会留在哪里？'
    $parent = Add-TrailInput '让它漂远一点。'
    $null = Add-TrailBubble $parent '上一种答法。'
    $id = [guid]::NewGuid().ToString('N')
    $null = Add-TrailBubble $parent '你觉得我们' ($id + ':0')
    $null = Add-TrailBubble $parent '最后会变成什么样？' ($id + ':1')
    $selected = Add-TrailInput $same 'Clicked'
    $reply = Add-TrailBubble $selected '是今天吗？'
    Save-TrailIdea $selected $reply $idea
    $null = Add-TrailBubble (Add-TrailInput '换张唱片吧。') '刚才那首歌结束了。'
    $null = Add-TrailBubble (Add-TrailInput $same) '另一回的回答。'
    $request = New-TrailRequest
    $trail = Invoke-BridgeMethod $memory ReadThoughtTrail @($request, $idea, '这页从哪里来？')
    Assert-Case ($null -ne $trail) 'No retained trail'
    $text = Get-BridgeProperty $trail Json
    Assert-Case ($text.Contains('玩家点选了莉莉丝给出的选项') -and !$text.Contains('最后会变成什么样')) 'Wrong source or unsolicited context'
    Assert-Case ($text -match '前句 (#prev-[a-f0-9]+)') 'No bookmark'
    $bookmark = $Matches[1]
    $values = @{scope='my_trail'; question='前面那句是什么？'; ref=$bookmark}
    Assert-Case ($null -eq (Read-TrailArguments $request $values)) 'Unpublished bookmark accepted'
    # Simulate registration. Only a fitted, delivered tool result normally sets this.
    Set-BridgeProperty $request SuppliedTrail $trail
    $read = Read-TrailArguments $request $values
    Assert-Case ($null -ne $read) 'Bookmark not accepted'
    $before = Invoke-BridgeMethod $memory ReadBeforeTrailInput @($request, $bookmark)
    Assert-Case ($null -ne $before) 'Failed to retrieve prior answer'
    $body = Get-BridgeProperty $before Json
    Assert-Case ($body.Contains('你觉得我们最后会变成什么样？') -and $body.Contains('玩家点选') -and $body.Contains($same)) 'Mixed exchange'
    foreach ($x in '上一种答法','让它漂远','刚才那首歌','另一回的回答','是今天吗') {
        Assert-Case (!$body.Contains($x)) 'Leaked unrelated text'
    }
    Assert-Case ($null -eq (Read-TrailArguments $request ($values + @{query=$same}))) 'Mixed search and bookmark'
    Assert-Case ($null -eq (Read-TrailArguments $request @{scope='recent_chat'; ref=$bookmark; question='前面呢？'})) 'Wrong scope fell back to keyword search'
    Assert-Case ($null -eq (Invoke-BridgeMethod $memory ReadBeforeTrailInput @($request, '#prev-missing'))) 'Stale bookmark opened'
    $other = New-TrailRequest
    Set-BridgeProperty $other SuppliedTrail $trail
    Assert-Case ($null -eq (Read-TrailArguments $other $values)) 'Cross-turn bookmark accepted'
    $use = [Func[bool]]{ $true }
    Assert-Case (Invoke-BridgeMethod $memory TryUseThoughtTrail @($before, '', $config, $use)) 'Valid before-page refused'
    $config.PreviousSessionOnDemandEnabled = $false
    Assert-Case (!(Invoke-BridgeMethod $memory TryUseThoughtTrail @($before, '', $config, $use))) 'Stale permission'
    $config.PreviousSessionOnDemandEnabled = $true
    Write-Output 'PASS B1 attribution, optional look-back, identical text, retry, split display, parser, scope and live checks'

    # A long prior reply ends with a question. Exercise a UTF-16 surrogate
    # exactly across each cut, both the leading and the trailing omission.
    $end = '蓝窗下的碎花帽，谁还记得？'
    $long = '只在开头' + ('远' * 60) + '🌙' + ('海' * (599 - $end.Length)) + $end
    $null = Add-TrailBubble (Add-TrailInput '翻到上一张照片。') $long
    $target = Add-TrailInput (('风' * 399) + '🌙' + '只在后面') 'TableFlipped'
    $longIdea = '旧相册里的一顶帽子。'
    Save-TrailIdea $target (Add-TrailBubble $target '收到。') $longIdea
    $longRequest = New-TrailRequest
    $longTrail = Invoke-BridgeMethod $memory ReadThoughtTrail @($longRequest, $longIdea, '是哪一次？')
    $first = Get-BridgeProperty $longTrail Json
    Assert-Case ($first.Contains('收起选项后另行输入') -and $first -match '前句 (#prev-[a-f0-9]+)') 'Missing long-page marker'
    $ref = $Matches[1]
    Set-BridgeProperty $longRequest SuppliedTrail $longTrail
    $pair = Invoke-BridgeMethod $memory ReadBeforeTrailInput @($longRequest, $ref)
    $wire = Get-BridgeProperty $pair Json | ConvertFrom-Json
    Assert-Case ($wire.紧邻在前的气泡.文字 -ceq ('〔前略〕' + ('海' * (599 - $end.Length)) + $end)) 'Lost question or broken surrogate'
    Assert-Case ($wire.当次提交.文字 -ceq (('风' * 399) + '〔以下略〕')) 'Wrong target prefix'
    Write-Output 'PASS long answer tail, submission prefix and both UTF-16 boundaries'

    # The topic straddles two shown bubbles. No single fragment matches.
    $command = Add-TrailInput '限制提及：我们最后会变成'
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($command)
    Assert-Case (Get-BridgeProperty $receipt Succeeded) 'Could not install mention boundary'
    Assert-Case (!(Invoke-BridgeMethod $memory TryUseThoughtTrail @($before, '', $config, $use))) 'Old receipt still usable'
    Assert-Case ($null -eq (Invoke-BridgeMethod $memory ReadBeforeTrailInput @($request, $bookmark))) 'Restricted phrase across bubbles'
    $fresh = Invoke-BridgeMethod $memory ReadThoughtTrail @($request, $idea, '再翻一次。')
    Assert-Case ($null -ne $fresh -and !(Get-BridgeProperty $fresh Json).Contains('#prev-')) 'Unusable marker'
    Write-Output 'PASS mention boundary across two bubbles, including revalidation'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($root) -match '^trail-before-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
