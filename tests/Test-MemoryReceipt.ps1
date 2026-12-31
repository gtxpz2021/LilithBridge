#requires -Version 7.2
# Exercise the command controller and the status queue. No game, real input,
# model, provider or renderer is created. A fresh store owns each test run.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ReferenceRoot, [string]$ReportPath,
      [string]$ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$plugin = Get-Item -LiteralPath $AssemblyPath
if (!$ReferenceRoot) {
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
foreach ($name in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
    $ref = Join-Path $ReferenceRoot $name
    Assert-Case (Test-Path -LiteralPath $ref -PathType Leaf) "Provide -ReferenceRoot with the Mono build references ($name)"
    $null = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ref).Path)
}
function Invoke-ReceiptFrame([double]$clock, [bool]$visible, [string]$save = '') {
    Invoke-BridgeMethod $presentation Update @($save,$visible,$clock)
}
function Invoke-ReceiptInput([string]$text, [bool]$expected) {
    $turn = New-ReadingInput $text None
    $handled = $type.GetMethod('TryHandleMemoryCommand',$members).Invoke($controller, @($turn.PSObject.BaseObject))
    Assert-Case ($handled -eq $expected) 'Wrong input route'
    Assert-Case ((Invoke-BridgeMethod $memory ReflectionDeliverySettled @($turn,$null)) -eq $expected) 'Management stalled later reflection or prematurely closed ordinary speech'
    if (!$handled) {
        $null = Invoke-BridgeMethod $memory EndUnstartedReflectionDelivery @($turn.EventId)
        $script:afterOrdinary = $turn.EventId
    }
    Assert-Case ($null -eq $type.GetField('_queuedReply',$members).GetValue($controller)) 'Local notice queued as speech'
    Assert-Case (!$type.GetField('_requestPending',$members).GetValue($controller)) 'Unexpected model request'
}
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$base = (Resolve-Path -LiteralPath $ScratchRoot).Path
$root = Join-Path $base ('lilith-receipts-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom($plugin.FullName)
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.TraceEnabled = $false
    $config.SemanticRecallEnabled = $false
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory = New-ReadingStore
    $type = $assembly.GetType('LilithBridge.BridgeController',$true)
    $controller = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($type)
    [GC]::SuppressFinalize($controller)
    $status = New-BridgeObject NativeSaveStatus
    $type.GetField('_saveStatus',$members).SetValue($controller,$status)
    $type.GetField('_memory',$members).SetValue($controller,$memory)
    $type.GetField('_reflectionWindow',$members).SetValue($controller,(New-BridgeObject ReflectionWindowCursor))
    $statusType = $assembly.GetType('LilithBridge.NativeSaveStatus',$true)
    $presentation = $statusType.GetField('_receipts',$members).GetValue($status)
    $pending = $statusType.GetProperty('HasMemoryReceipt',$members)
    Invoke-ReceiptInput '帮我记一下，晚风吹走了画纸。' $false
    Assert-Case (!$pending.GetValue($status)) 'Unrequested notice'
    Invoke-ReceiptInput '更正记忆：缺少箭头' $true
    Assert-Case ((Invoke-BridgeMethod $memory CountAutonomousMemoriesReadOnly) -eq 0) 'Invalid operation wrote a record'
    Invoke-ReceiptInput '记住：小票上的车站叫歪歪站。' $true
    Assert-Case ((Invoke-BridgeMethod $memory CountAutonomousMemoriesReadOnly) -eq 1) 'Explicit save failed'
    Assert-Case ($pending.GetValue($status)) 'No management notice'
    $failure = 'Primary disk error'
    Assert-Case ((Invoke-ReceiptFrame 0 $false $failure) -ceq $failure) 'Primary save notice changed'
    $first = Invoke-ReceiptFrame 100 $true
    Assert-Case ($first.StartsWith('LilithBridge 记忆管理') -and $first.Contains('更正')) 'Missing failure notice'
    $combined = Invoke-ReceiptFrame 101 $true $failure
    Assert-Case ($combined.StartsWith($failure) -and $combined.EndsWith($first)) 'Concurrent save status hidden'
    $null = Invoke-ReceiptFrame 102 $false
    Assert-Case ((Invoke-ReceiptFrame 350 $true) -ceq $first) 'Background time consumed the notice'
    $second = Invoke-ReceiptFrame 359 $true $failure
    Assert-Case ($second.StartsWith($failure) -and $second.Contains('LilithBridge 记忆管理') -and !$second.Contains($first)) 'Primary failure blocked second notice'
    Assert-Case (($first + $second) -notmatch '歪歪站|缺少箭头|好，|我会') 'Receipt exposed input or used dialogue voice'
    Assert-Case ((Invoke-ReceiptFrame 365 $true $failure) -ceq $failure) 'Stale command masked primary status'
    Assert-Case (!$pending.GetValue($status)) 'Receipt never expired'
    Invoke-ReceiptInput '限制提及：纸船夜航' $true
    $topicNotice = Invoke-ReceiptFrame 470 $true
    Assert-Case ($topicNotice.StartsWith('LilithBridge 记忆管理') -and $topicNotice.Contains('提及') -and !$topicNotice.Contains('纸船夜航')) 'Topic exposed or receipt lost'
    Assert-Case ((Invoke-ReceiptFrame 476 $true) -ceq '') 'Old receipt leaked into the next batch'
    $history = @(Invoke-BridgeMethod $memory GetRecentHistory @(10))
    $request = @(Invoke-BridgeMethod $memory GetRequestHistory @($config))
    Assert-Case ($history.Count -eq 1 -and $request.Count -eq 1 -and $request[0].EventId -eq $afterOrdinary) 'Command supplied as a conversational request'
    $pendingHistory = @(Invoke-BridgeMethod $memory GetPendingReflectionHistory @($afterOrdinary))
    Assert-Case ($pendingHistory.Count -eq 0) 'A local operation can trigger extra reflection'
    $archive = @(Invoke-BridgeMethod $memory ReadExperiences @($false,$false))
    Assert-Case (@($archive | Where-Object Text -ceq '更正记忆：缺少箭头').Count -eq 1) 'Command outcome lost player evidence'
    Assert-Case (@($archive | Where-Object Role -ceq 'assistant').Count -eq 0) 'Local receipt in archive'

    foreach ($entry in ($history + $request)) {
        Assert-Case ($entry.Role -cne 'assistant' -and !$entry.Text.Contains('LilithBridge 记忆管理')) 'Notice leaked into chat'
    }
    Assert-Case ((Invoke-BridgeMethod $memory CountUncoveredDayEvents) -eq 1) 'Local management counted towards day tasks'
    Assert-Case ($null -eq (Invoke-BridgeMethod $memory CaptureDayTask)) 'Local management caused a day request'
    $claim = Invoke-BridgeMethod $memory CaptureClaimBoundary @('你还记得我说过缺少箭头吗？')
    Assert-Case ($claim.RequiresSourceCheck -and $claim.Sources.Count -eq 0) 'Management-only match or unrelated utterance used to verify a claim'
    # The positive path must find the one ordinary utterance even when a management command also matches.
    $mixed = Invoke-BridgeMethod $memory CaptureClaimBoundary @('你还记得我说过晚风吹走了画纸和缺少箭头吗？')
    Assert-Case ($mixed.RequiresSourceCheck -and $mixed.Sources.Count -eq 1 -and $mixed.Sources[0].EventId -ceq $afterOrdinary) 'Claim probe lost its matching ordinary source'
    Assert-Case (@($mixed.Sources | Where-Object Text -ceq '更正记忆：缺少箭头').Count -eq 0) 'Command used to verify a claim'
    $receipts = @(Get-Content -LiteralPath "$root/v4-reflection-delivery-v1.json" -Raw | ConvertFrom-Json |
        ForEach-Object { $_ } | Where-Object Outcome -eq 'local_management')
    Assert-Case ($receipts.Count -eq 3) 'Lost command closure'
    foreach ($receipt in $receipts) {
        Assert-Case (!$receipt.Complete -and !$receipt.InteractionOrder -and !$receipt.ShownChunks -and !$receipt.LastShownEventId) 'Invented a full exchange'
    }
    foreach ($i in 1..3) { $null = New-ReadingExchange "再聊一会儿 $i" None "翻到第 $i 页" }
    $day = Invoke-BridgeMethod $memory CaptureDayTask
    Assert-Case ($null -ne $day) 'Expected a day window with ordinary events'
    $before = Invoke-BridgeMethod $memory CountUncoveredDayEvents
    $dreams = $memory.GetType().GetField('_dreams',$members).GetValue($memory)
    $count = $dreams.Count
    $type.GetField('_dayTaskInProgress',$members).SetValue($controller,$true)
    $type.GetField('_nextDreamAt',$members).SetValue($controller,[single]123)
    $type.GetMethod('OnDayTaskResult',$members).Invoke($controller, @($null,$day.PSObject.BaseObject))
    Assert-Case (!$type.GetField('_dayTaskInProgress',$members).GetValue($controller)) 'Day task stuck'
    Assert-Case ($type.GetField('_nextDreamAt',$members).GetValue($controller) -eq 123) 'Failed day task rescheduled early'
    Assert-Case ($dreams.Count -eq $count -and (Invoke-BridgeMethod $memory CountUncoveredDayEvents) -eq $before) 'Null day task invented a dream or marked coverage'
    $capture = $memory.GetType().GetMethods($members) | Where-Object { $_.Name -eq 'CaptureReflectionRequest' -and $_.GetParameters().Count -eq 1 }
    Assert-Case ($null -ne $capture.Invoke($memory,@($null))) 'Local commands blocked later reflection'
    Assert-Case (@(Invoke-BridgeMethod $memory GetPendingReflectionHistory @($afterOrdinary)).Count -eq 6) 'Later ordinary window changed'
    $reloaded = New-ReadingStore
    Assert-Case (@(Invoke-BridgeMethod $reloaded GetPendingReflectionHistory @($afterOrdinary)).Count -eq 6) 'Lost operation identity after restart'
    Assert-Case (@(Invoke-BridgeMethod $reloaded GetAutonomousMemoryTextsReadOnly) -ccontains '小票上的车站叫歪歪站。') 'Explicit save did not survive reload'
    $config.LongTermMemoryEnabled = $false
    $config.ExperienceArchiveEnabled = $false
    $config.ResetShortTermOnStart = $false
    $memory = New-ReadingStore
    $type.GetField('_memory',$members).SetValue($controller,$memory)
    Invoke-ReceiptInput '更正记忆：短期命令' $true
    $reloaded = New-ReadingStore
    Assert-Case (@(Invoke-BridgeMethod $reloaded GetRecentHistory @(50) | Where-Object Text -ceq '更正记忆：短期命令').Count -eq 0) 'Command became a message when archive disabled'
    if ($ReportPath) {
        [ordered]@{assemblyHash=(Get-FileHash $plugin.FullName).Hash;commands=4;queuedSpeech=0;reflectionAfterCommands=$true;naturalHandled=$false;saveReloaded=$true;renderedInUnity=$false} |
            ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output 'PASS local memory receipts, FIFO, hidden time, concurrent failure, no speech, null day result, retained save'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    $path = (Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($path) -ceq [IO.Path]::TrimEndingDirectorySeparator($base) -and [IO.Path]::GetFileName($path) -cmatch '^lilith-receipts-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
