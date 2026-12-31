#requires -Version 7.2
# Synthetic handovers at the WitnessDelivery boundary. No JS, model, HTTP or game.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ScratchRoot=[IO.Path]::GetTempPath(), [string]$ReferenceRoot='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

# The integrated workbench resolves Unity types when constructing a desk.
# Load compile-time references only, with the same fallback as Test-QuietDraft.
if (!$ReferenceRoot) {
    for ($p=(Get-Item -LiteralPath $AssemblyPath).Directory; $p; $p=$p.Parent) {
        $candidate=Join-Path $p.FullName '.temp/publicizer/refs'
        if (Test-Path -LiteralPath "$candidate/UnityEngine.CoreModule.dll") { $ReferenceRoot=$candidate; break }
    }
}
if ($ReferenceRoot) {
    foreach ($name in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath "$ReferenceRoot/$name").Path)
    }
}
function New-DeskOwner($turn) {
    $owner=New-BridgeObject DialogueRequest @($config,$turn.EventId,$null,$turn.Text,$null,'dialogue',$true)
    Set-BridgeProperty $owner ReviewStore $memory
    Set-BridgeProperty $owner ReviewDataRoot $root
    Set-BridgeProperty $owner ReviewConfigRoot $root
    Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $desk=New-BridgeObject CellSession @($owner,$null,$null,$root,[Func[bool]]{return $true})
    $type=$owner.GetType().GetProperty('CellHandler',$members).PropertyType
    Set-BridgeProperty $owner CellHandler ($desk.GetType().GetMethod('CallAsync',$members).CreateDelegate($type,$desk))
    return $owner
}

function New-DeskHandover([string]$question,[string[]]$names) {
    $turn=New-ReadingInput $question None
    $owner=New-DeskOwner $turn
    try {
        foreach ($name in $names) {
            $json=@{action='keep';result_ref='#r1';output=$name} | ConvertTo-Json -Compress
            $call=Invoke-BridgeMethod LilithCode Parse @($json,$null)
            $null=Invoke-BridgeMethod $owner WitnessDelivery @($name,(Invoke-BridgeMethod MemoryStore SemanticTextHash @($name)),$call)
        }
        $reply=New-BridgeObject ApiResult
        $reply.RequestId=$owner.Id
        $reply.SourceUserEventId=$turn.EventId
        Set-BridgeProperty $reply DialogueRequest $owner
        $i=0
        foreach ($part in '放在这儿了。','看看吧。') {
            $row=Invoke-BridgeMethod $memory AddDisplayedReply @($reply,$part,($owner.Id+':'+$i),[DateTimeOffset]::UtcNow,$true)
            Assert-Case ($row.DeliveredWorks.Length -eq $names.Length) 'Synthetic handover failed'
            $i++
            $row
        }
    } finally { $owner.Dispose() }
}

function Read-DeskReply([string]$scope,$anchor=$null) {
    $ref=''
    if ($anchor) {
        $unit=Invoke-BridgeMethod (Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog) FindByEvent @($anchor.EventId)
        $ref=Invoke-BridgeMethod $request RegisterVisibleArchiveUnit @($unit,$null)
    }
    $json=@{scope=$scope;question=$current.Text;ref=$ref} | ConvertTo-Json -Compress
    [object[]]$params=@($json.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    Assert-Case ($parser.Invoke($null,$params)) "Invalid read $scope"
    $step=$params[2]
    Assert-Case (Invoke-BridgeMethod $request TryAcceptReviewCall @($false,$null,$step)) 'Read refused'
    if ($scope -eq 'previous_session') {
        $result=Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$request,$step,$memory,$sources,$null,$token)
    } elseif ($scope -eq 'back_then') {
        $result=(Invoke-BridgeMethod $client ExecuteContextDiscoveryAsync @($config,$request,$step,$memory,$token,$sources,$null)).GetAwaiter().GetResult()
    } else {
        $raw=Invoke-BridgeMethod $client ExecuteExperienceTraversal @($config,$request,$step,$memory,$token,$sources,$null)
        $result=Invoke-BridgeMethod $request WithVisibleTraversalReferences @($raw)
    }
    Assert-Case ($null -ne $result -and $null -ne $result.SourceSnapshot) "No read proof for $scope"
    Assert-Case (Invoke-BridgeMethod $request RegisterReviewOutcome @($result,[Action]{})) 'Registration refused'
    $request.GetType().GetProperty('ReviewSuppliedText',$members).GetValue($request).Add($result.Json)
    $null=Invoke-BridgeMethod $request OfferReading @($result)
}

function Get-DeskIndex {
    $call=Invoke-BridgeMethod LilithCode Parse @('{"action":"list"}',$null)
    $fn=Get-BridgeProperty $request CellHandler
    $out=$fn.Invoke($call,$token).GetAwaiter().GetResult()
    $out.Item1 | ConvertFrom-Json -Depth 32
}

$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$root=Join-Path $base ('desk-'+[guid]::NewGuid().ToString('N').Substring(0,12))
$null=New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.ReviewContextMode='on_demand'
    $config.ReviewContextSlimSchema=$true
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $one=@(New-DeskHandover '岛上看日出。' @('a.png','b.png'))
    $two=@(New-DeskHandover '岛上看日落。' @('c.png'))
    $memory=New-ReadingStore
    $current=New-ReadingInput '那次我看日出还是日落？' None
    $token=[Threading.CancellationToken]::None
    $sources=[Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    $client=New-BridgeObject DeepSeekClient @($null,$null)
    $parser=$client.GetType().GetMethods($members)|Where-Object {$_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4}
    $request=New-DeskOwner $current
    try {
        Assert-Case ($null -eq (Get-DeskIndex).delivered_then) 'Unopened work advertised'
        Read-DeskReply previous_session
        $items=(Get-DeskIndex).delivered_then
        Assert-Case (($items.delivered -join ',') -ceq 'a.png,b.png,c.png') 'Directory changed'
        Assert-Case ($null -ne $items[0].PSObject.Properties['delivered_with_reply']) 'Directory has no link to the supplied reply'
        Assert-Case (($items.delivered_with_reply.row -join ',') -ceq 'messages[1],messages[1],messages[3]') 'Identical replies or split bubbles confused'
        Assert-Case (($items.delivered_with_reply.reading -join ',') -ceq '#seen1,#seen1,#seen1') 'Wrong page'
        # Remove only the supply receipt. A retained private snapshot cannot stand in for it.
        $request.GetType().GetProperty('ReviewSuppliedText',$members).GetValue($request).Clear()
        $without=(Get-DeskIndex).delivered_then
        Assert-Case ($without.Count -eq 3 -and $null -eq $without[0].PSObject.Properties['delivered_with_reply']) 'Missing receipt still linked'
        Write-Output 'PASS two identical answers, two bubbles each, three files on a previous-session page without #v'
    } finally { $request.Dispose() }
    $request=New-DeskOwner $current
    try {
        $carry=[array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$two.Count)
        for ($i=0;$i -lt $two.Count;$i++) { $carry[$i]=$two[$i].PSObject.BaseObject }
        $null=Invoke-BridgeMethod $request CaptureResultPointers @(,$carry)
        $old=(Get-DeskIndex).delivered_then[0]
        Assert-Case ($old.delivered -ceq 'c.png' -and $null -eq $old.PSObject.Properties['delivered_with_reply']) 'Unopened history was linked'
        Read-DeskReply back_then
        $items=(Get-DeskIndex).delivered_then
        Assert-Case ($items.Count -eq 1 -and $items[0].id -ceq $old.id -and $items[0].delivered_with_reply.reading -ceq '#seen1.answer') 'Displayed answer lost'
        Set-ReadingArchive $two[0] 'changed-kind'
        Assert-Case ((Get-DeskIndex).status -ceq 'unavailable') 'Same text, changed source stayed available'
        Set-ReadingArchive $two[0] $two[0].RequestKind
        Write-Output 'PASS back_then uses the actual #seen answer and rejects a stale version'
    } finally { $request.Dispose() }
    $request=New-DeskOwner $current
    try {
        Read-DeskReply archive_search $two[0]
        Read-DeskReply archive_search $one[0]
        $before=Invoke-BridgeMethod $request WorksInHand
        $items=(Get-DeskIndex).delivered_then
        Assert-Case (($items.delivered_with_reply.reading -join ',') -ceq '#seen2,#seen2,#seen1') 'Reads reordered'
        foreach ($item in $items) {
            $link=$item.delivered_with_reply
            $page=(Invoke-BridgeMethod $request Reading @($link.reading)).Text | ConvertFrom-Json -Depth 32
            Assert-Case ($link.row -cmatch '^entries\[(\d+)\]$' -and $page.entries[[int]$Matches[1]].text -ceq '放在这儿了。看看吧。') 'Invalid index into the receipt'
        }
        Assert-Case ($before -ceq (Invoke-BridgeMethod $request WorksInHand) -and (Get-BridgeProperty $request ReviewCalls) -eq 2) 'List changed capacity or read budget'
        $late=''
        Set-ReadingBoundary '限制提及：放在这儿了'
        Assert-Case ((Get-DeskIndex).status -ceq 'unavailable') 'Withdrawn source reached desk'
        Write-Output 'PASS two selected exchanges in reverse order, readable receipt locations, original budget and withdrawal'
    } finally { $request.Dispose() }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^desk-[a-f0-9]{12}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
