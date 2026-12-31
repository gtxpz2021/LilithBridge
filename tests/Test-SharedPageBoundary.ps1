#requires -Version 7.2
# Synthetic shared manuscript. No network, Unity or existing records. Keep the scratch folder as evidence.
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [switch] $Baseline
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
function Read-ToolArguments($Fields) {
    Invoke-BridgeMethod EncounterTextTool TryParse @(($Fields | ConvertTo-Json -Compress), $null)
}
function Invoke-Encounter($Turn, $Fields) {
    $parsed = Read-ToolArguments $Fields
    Assert-Case ($null -ne $parsed) "Rejected arguments for $($Fields.action)"
    $workspace = Get-BridgeProperty $Turn EncounterWorkspace
    Invoke-BridgeMethod EncounterTextTool Execute @($workspace, $parsed, $Turn) | ConvertFrom-Json
}
. "$PSScriptRoot/ReadingTestSupport.ps1"
function Record-Command([string] $text) {
    $event = New-ReadingInput $text None
    $receipt = Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($event)
    Assert-Case ($null -ne $receipt -and $receipt.Succeeded) 'Explicit boundary operation failed'
}
function Inspect-Page([string]$words, [bool]$access, [string]$mode='None') {
    $entry = New-ReadingInput $words $mode
    $turn = New-Turn $ws
    Set-BridgeProperty $turn ReviewCurrentText $words
    # The same path used by the public request in the respective version.
    $notice = if ($Baseline) { Invoke-BridgeMethod $ws BuildUnexpandedNoticeLine }
              else { Invoke-BridgeMethod $ws BuildUnexpandedNoticeLine @($turn) }
    $catalogue = Invoke-Encounter $turn @{action='list_state'}
    $listed = @($catalogue.saved_drafts | ForEach-Object { $_.name })
    $edition = Invoke-Encounter $turn @{action='read_draft';target=$title;revision=1}
    Assert-Case (($edition.status -ceq 'ok') -eq $access) "Unexpected read $words"
    Assert-Case ($listed -ccontains $other) 'Lost unrelated draft'
    Assert-Case ($notice.Contains($title) -eq ($access -or $Baseline)) "Unexpected automatic notice $words"
    Assert-Case (($listed -ccontains $title) -eq ($access -or $Baseline)) "Unexpected draft directory $words"
    Assert-Case (!$notice.Contains($body)) 'Body appeared in automatic notice'
    [ordered]@{words=$words;origin=(Invoke-BridgeMethod UtteranceAttribution InputEvidence @($entry));notice=$notice;listed=$listed;read=$edition.status}
}
$base = [IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)
$root = Join-Path $base ("shared-" + [guid]::NewGuid().ToString('N'))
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

    $ws = New-BridgeObject SealedEncounterWorkspace @($root)
    $title='雨巷换书摊'
    $other='周六的菜谱'
    $body="带一本书来，换一场雨。"
    $revised="带一本书来，换一场晴。"
    $setup = New-ReadingExchange '周末换书摊缺一块小牌子。我来想名字，叫雨巷换书摊。底下的一行你来写吧。' None '带一本书来，换一场雨。你看这样行吗？'
    $writer=New-Turn $ws
    $first=Invoke-Encounter $writer @{action='write_draft';target=$title;content=$body}
    Assert-Case ($first.status -ceq 'saved' -and $first.revision -eq 1) 'First save failed'
    $sent=Invoke-Encounter $writer @{action='share_draft';target=$title;revision=1}
    Assert-Case ($sent.status -ceq 'shared' -and $null -eq $sent.last_opened_at) 'Handoff counted as opened'
    $view=New-BridgeObject SharedManuscriptView @($ws,$memory)
    $page=Invoke-BridgeMethod $view BuildPage
    Assert-Case ($null -eq (Invoke-BridgeMethod $view PointAt @(0,0))) 'Unshown text was pointable'
    Assert-Case (Invoke-BridgeMethod $view Displayed) 'Open failed'
    $point=Get-BridgeProperty (Invoke-BridgeMethod $view PointAt @(0,0)) PageReference
    $comment=Invoke-BridgeMethod $memory AddPageSubmission @('路上都淋湿了，末尾换成一个晴字好不好？',$point,$false)
    $owner=New-Turn $ws
    $old=Invoke-BridgeMethod $point Resolve @($ws,$memory)
    Assert-Case (Invoke-BridgeMethod $old Bind @($owner)) 'Could not bind shared first edition'
    $null=Invoke-Encounter $owner @{action='read_draft';target=$title;revision=1}
    $second=Invoke-Encounter $owner @{action='write_draft';target=$title;content=$revised}
    Assert-Case ($second.revision -eq 2 -and $second.changes.Contains('晴')) 'No edition delta'
    $reply=Invoke-BridgeMethod $memory AddHistory @('assistant','我把晴字试着写进第二版了，摊主那句还没落笔。','','chat',$comment.EventId,$false,$null,$true)
    $decline=New-ReadingInput '第二版先存你那儿，别再提醒我来看这块牌子啦，我有空自己翻。' None
    Assert-Case ($null -eq (Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($decline))) 'Free speech became a local command'
    $null=Invoke-Encounter (New-Turn $ws) @{action='write_draft';target=$other;content='韭菜煎蛋'}
    $memory=New-BridgeObject MemoryStore @($config,$root)
    $ws=New-BridgeObject SealedEncounterWorkspace @($root)
    $archive=Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
    $bound=(Invoke-BridgeMethod $archive FindByEvent @($comment.EventId)).Members[0]
    $source=Invoke-BridgeMethod PointedManuscript Read @($bound,$ws,$memory)
    Assert-Case ($source.Revision -eq 1 -and $source.Excerpt -ceq $body) 'Crossed edition after reopen'
    $now=Invoke-Encounter (New-Turn $ws) @{action='read_draft';target=$title;revision=2}
    Assert-Case ($now.content -ceq $revised -and !$now.shared_at -and !$now.last_opened_at) 'Private revision published'
    $cases=@(
        Inspect-Page '我去烧壶水。' $true
        Record-Command "限制提及：$title"
        $memory=New-BridgeObject MemoryStore @($config,$root)
        Inspect-Page '家里还有茶叶吗？' $false
        Inspect-Page "本次回顾：$title" $false Clicked
        Inspect-Page "本次回顾：$title" $true
        Inspect-Page '我翻到一小罐红茶。' $false
        Record-Command "允许提及：$title"
        Inspect-Page '水烧好了。' $true
    )
    [ordered]@{proposed=$setup[0].Text;line=$setup[1].Text;first=$first;shared=$sent;pointer=$source;comment=$bound.Text;
        inputKind=(Invoke-BridgeMethod UtteranceAttribution InputEvidence @($bound));second=$second;reply=$reply.Text;
        decline=$decline.Text;latest=$now;checks=$cases} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$root/proof.json" -Encoding utf8
    Write-Output "PASS $root/proof.json"
} finally { $env:LILITH_BRIDGE_DATA_DIR=$oldRoot }
