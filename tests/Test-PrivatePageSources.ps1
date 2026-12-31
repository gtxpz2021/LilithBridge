#requires -Version 7.2
# Synthetic conversations and production my_pages receipts. Run in a fresh pwsh.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function New-PageRequest($row) {
    $request = New-BridgeObject DialogueRequest @($config,$row.EventId,$null,$row.Text,$null,'dialogue',$true)
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewConfigRoot $root
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $request FutureAvailable $true
    # Only the controller's two callbacks are wired here. Use the actual store for selection and rechecks.
    $callbacks = @{
        SeekFuture = { param($query,$question) Invoke-BridgeMethod $memory SeekFutureLeaf @($reader,$query,$question,$room) }
        ViewPermitted = {
            param($page)
            $scope = Invoke-BridgeMethod $memory BeginMentionRequest @((Get-BridgeProperty $reader ReviewCurrentText),$true)
            try { Invoke-BridgeMethod $memory FutureCurrent @($page,$config,$room) } finally { $scope.Dispose() }
        }
    }
    foreach ($name in $callbacks.Keys) {
        $prop = $request.GetType().GetProperty($name,$members)
        $prop.SetValue($request,[Management.Automation.LanguagePrimitives]::ConvertTo($callbacks[$name],$prop.PropertyType))
    }
    Assert-Case (Get-BridgeProperty $request CanSeekFuture) 'Private page lookup unavailable'
    $request
}
function Read-PrivatePage($reader) {
    $arguments = New-BridgeObject ReviewToolArgs @('那时呢？','read',$cue,[string[]]@('my_pages'),$false,0,'','',$null,$null,$null,$null,$null,'','','reflection')
    $derived = [Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$reader,$arguments,$memory,$derived,$null,[Threading.CancellationToken]::None)
}
function Test-PrivateExcerpt([string] $mode,[string] $kind,[switch] $opened,[switch] $long) {
    $root = Join-Path $run "$mode-$kind-$opened-$long"
    $room = Join-Path $root 'LilithRoom'
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $null = New-Item -ItemType Directory -Path $root
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Not isolated'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.SemanticRecallEnabled = $false
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory = New-ReadingStore
    $seed = New-ReadingInput '有只兔子。' None
    $dep = New-BridgeObject PrivateLineDependency @('utterance',$seed.EventId,(Invoke-BridgeMethod $memory ComputePrivateLineEntityFingerprint @('utterance',$seed.EventId)))
    $deps = [Array]::CreateInstance($dep.GetType(),1)
    $deps.SetValue($dep.PSObject.BaseObject,0)
    $line = New-BridgeObject 'SessionState+PrivateLine' @('它会去哪儿？',[DateTimeOffset]::UtcNow.AddSeconds(-2),'next_exchange',$seed.EventId)
    Set-BridgeProperty $line Dependencies $deps
    Set-BridgeProperty $line AfterEvidence $mode
    $cue = '去晒太阳'
    Assert-Case (Invoke-BridgeMethod $memory NewFuture @($cue,$line,$config,$room)) 'Could not leave a page'

    $words = $cue + '吧。'
    $limit = if ($mode -eq 'try') { 420 } else { 600 }
    if ($long) { $words = $cue.PadRight(($limit-1),'甲') + '🐇尾段' }
    $expected = if ($long) { $words.Substring(0,$limit-1) } else { $words }
    $pair = New-ReadingExchange $words $kind '我也想去。'
    $turn = New-PageRequest $pair[0]
    $id = $pair[1].EventId.Split(':')[0]
    $hit = Invoke-BridgeMethod $memory PickFuture @($turn,'',$room)
    if ($mode -eq 'try') {
        Assert-Case ($hit.Via -eq 'try_once') 'Missing first encounter'
        Invoke-BridgeMethod $turn TakeFuture @($hit)
    } elseif ($opened) {
        $hit = Get-BridgeProperty (Read-PrivatePage $turn) OpenedFuture
        Assert-Case ($hit.Via -eq 'unfold_now') 'Expected immediate read'
        Invoke-BridgeMethod $turn TakeFuture @($hit)
    } else { Invoke-BridgeMethod $memory MarkAfterTurn @($turn,$id,$config,$room) }
    if ($mode -eq 'try' -or $opened) {
        Assert-Case ((Invoke-BridgeMethod $memory RecordFuture @($turn,$null,$id,$config,$room)) -eq 'available') 'Unsettled page'
    }
    $other = if ($kind -eq 'Clicked') { 'None' } else { 'Clicked' }
    $next = New-ReadingInput $words $other
    if ($mode -eq 'try') {
        $live = Read-PrivatePage (New-PageRequest $next)
        $liveJson = Get-BridgeProperty $live Json | ConvertFrom-Json
        Assert-Case ($liveJson.later.紧接着的输入 -ceq '就是眼前这次输入') 'Duplicated live input'
    }
    $memory = New-ReadingStore
    $reader = New-PageRequest (New-ReadingInput '雨停了吗？' None)
    $outcome = Read-PrivatePage $reader
    $json = Get-BridgeProperty $outcome Json
    $data = $json | ConvertFrom-Json
    Assert-Case ($null -ne (Get-BridgeProperty $outcome OpenedFuture)) "No page $mode $kind $json"
    Assert-Case ($json -notmatch '当时没有把这页递给你|那时对方说') 'Unverified statement in page'
    if ($mode -eq 'try') {
        $first = $data.later.当时的输入
        Assert-Case ($first.后文省略 -eq $long.IsPresent) 'Wrong first cut marker'
        $last = $data.later.紧接着的输入
        Assert-Case ($data.later.你当时发出.内容 -ceq '我也想去。' -and $data.later.你当时发出.来源 -ceq '莉莉丝') 'Mixed speakers'
        Assert-Case ($last.来源 -ceq $labels[$other] -and $last.内容 -ceq $expected -and $last.后文省略 -eq $long.IsPresent) 'Wrong next submission'
    } else {
        $first = $data.later
        Assert-Case ($first.后面还有 -eq $long.IsPresent) 'Wrong after cut marker'
    }
    Assert-Case ($first.来源 -ceq $labels[$kind] -and $first.内容 -ceq $expected) "Wrong source $mode $kind $json"
    $snapshot = Get-BridgeProperty $outcome SourceSnapshot
    Assert-Case (Invoke-BridgeMethod $snapshot IsPermitted) 'Valid read rejected'
    if ($kind -eq 'Clicked') {
        Set-ReadingArchive $pair[0] 'input:direct'
        Assert-Case (!(Invoke-BridgeMethod $snapshot IsPermitted)) 'Changed source accepted'
    }
    if ($kind -eq 'TableFlipped' -and $mode -eq 'try') {
        Set-ReadingArchive $next 'input:direct'
        Assert-Case (!(Invoke-BridgeMethod $snapshot IsPermitted)) 'Changed following input accepted'
    }
    if ($kind -eq 'None') {
        $late = $words
        Set-ReadingBoundary '限制提及：去晒太阳'
        Assert-Case (!(Invoke-BridgeMethod $snapshot IsPermitted)) 'Withdrawn source accepted'
        $denied = Read-PrivatePage $reader
        Assert-Case ($null -eq (Get-BridgeProperty $denied OpenedFuture)) 'Withdrawn source reopened'
    }
    Write-Output "PASS $mode $kind early=$opened cut=$long"
}
$base = [IO.Path]::GetFullPath($ScratchRoot,$PWD.Path)
$run = Join-Path $base ('private-pages-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $run
$previous = $env:LILITH_BRIDGE_DATA_DIR
$labels = @{ None='玩家直接提交（未点选）'; Clicked='玩家点选了莉莉丝给出的选项'; TableFlipped='玩家收起选项后另行输入'
    Unknown='玩家（输入方式未记录）'; Attachment='玩家只递来附件，文字标记由程序代记'; Page='玩家只指了你递来的稿页，文字标记由程序代记' }
try {
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach ($kind in 'None','Clicked','TableFlipped','Unknown','Attachment','Page') {
        Test-PrivateExcerpt try $kind
        Test-PrivateExcerpt talk $kind
    }
    Test-PrivateExcerpt talk Clicked -opened
    Test-PrivateExcerpt try None -long
    Test-PrivateExcerpt talk None -long
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $previous
    $resolved = (Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($resolved) -cmatch '^private-pages-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
