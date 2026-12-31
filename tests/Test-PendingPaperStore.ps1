#requires -Version 7.2
# Production queue storage only. No model calls, game, native inbox or real history.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ReportPath,
      [string]$ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
$dll = (Resolve-Path -LiteralPath $AssemblyPath).Path
$base = (Resolve-Path -LiteralPath $ScratchRoot).Path
$run = Join-Path $base ('pending-paper-' + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$cases = [Collections.Generic.List[string]]::new()

function New-PaperArray([string]$type, [object[]]$items) {
    $array = [Array]::CreateInstance($assembly.GetType("LilithBridge.$type", $true), $items.Count)
    for ($i = 0; $i -lt $items.Count; $i++) { $array.SetValue($items[$i].PSObject.BaseObject, $i) }
    return ,$array
}
function Invoke-PaperDecision([object[]]$items, [string[]]$withdraw = @(), [string[]]$resume = @()) {
    $expected = New-PaperArray PendingPaperRecord $items
    Invoke-BridgeMethod $store TryDecidePending @($expected, $withdraw, $resume)
}
function Assert-PaperRefusal([string]$name, [object[]]$items, [string[]]$withdraw = @(), [string[]]$resume = @()) {
    $before = (Get-FileHash -LiteralPath $file).Hash
    $queue = @(Invoke-BridgeMethod $store GetPendingSnapshot)
    Assert-Case (!(Invoke-PaperDecision $items $withdraw $resume)) "Unexpected success in $name"
    Assert-Case ((Get-FileHash -LiteralPath $file).Hash -ceq $before) "Changed disk in $name"
    $after = @(Invoke-BridgeMethod $store GetPendingSnapshot)
    Assert-Case (($after.Id -join ',') -ceq ($queue.Id -join ',')) "Changed queue order in $name"
    foreach ($item in $queue) {
        Assert-Case (Invoke-BridgeMethod $store PendingMatches @($item)) "Changed pending item in $name"
    }
    $cases.Add($name)
}
function Add-TestPaper([string]$body) {
    $note = Invoke-BridgeMethod $store EnqueuePending @($body, 'reply', '', $null, $plain)
    Assert-Case ($null -ne $note) 'Failed to enqueue synthetic paper'
    $note.Id
}

$null = New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR = $run
    $assembly = [Reflection.Assembly]::LoadFrom($dll)
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $run) 'Isolation failure'
    $file = Join-Path $run 'v4-ai-papers.json'
    $store = New-BridgeObject PaperTraceStore @($run)
    $plain = Invoke-BridgeMethod PersistedPaperSourceProof NoHistory
    $prior = Invoke-BridgeMethod $store RecordDelivered @('上回的色样。', '', 'reply', $null, '', '', $plain)
    $target = Invoke-BridgeMethod PaperRevisionTarget From @($prior)
    $dep = New-BridgeObject DaySourceDependency @('raw', 'event-1', ('1' * 64))
    $source = New-BridgeObject PaperSourceRecordRef @('raw', 'event-2', 2, ('2' * 64),
        (New-PaperArray DaySourceDependency @($dep)), [string[]]@('event-3'))
    $b1 = New-BridgeObject PaperSourceB1Ref @('note', 'v1', ('3' * 64))
    $proof = New-BridgeObject PersistedPaperSourceProof @('tracked', (New-PaperArray PaperSourceRecordRef @($source)),
        (New-PaperArray PaperSourceB1Ref @($b1)), [string[]]@('scene-1'))
    $same = '画好后再来看天空。'
    $a = (Invoke-BridgeMethod $store EnqueuePending @($same, 'idle_reflection', $prior.Id, $target, $proof)).Id
    $b = Add-TestPaper $same
    $c = Add-TestPaper '这页先放着。'
    $d = Add-TestPaper '阳台上的薄荷长出了新叶。'
    Assert-Case (![IO.File]::ReadAllText($file).Contains('"AwaitingReview"')) 'Expected pre-review storage shape'
    $store = New-BridgeObject PaperTraceStore @($run)
    $old = @(Invoke-BridgeMethod $store GetPendingSnapshot)
    Assert-Case ($old.Count -eq 4 -and $old.AwaitingReview -notcontains $true) 'Legacy queue changed'
    $cases.Add('legacy-load')

    $first = $old[0]
    Assert-PaperRefusal 'duplicate-item' @($first, $first) @($a)
    Assert-PaperRefusal 'duplicate-withdraw' $old @($a, $a)
    Assert-PaperRefusal 'duplicate-resume' $old @() @($b, $b)
    Assert-PaperRefusal 'both-actions' $old @($a) @($a)
    Assert-PaperRefusal 'withdraw-outside-offer' @($first) @($b)
    Assert-PaperRefusal 'resume-outside-offer' @($first) @() @($c)
    Assert-PaperRefusal 'unknown-id' $old @('missing')
    foreach ($field in 'body','timestamp','parent','source-version','source-dependency','source-event','b1','scene') {
        $bad = @(Invoke-BridgeMethod $store GetPendingSnapshot)[0]
        switch ($field) {
            body { $bad.Text += '!' }
            timestamp { $bad.CreatedAt = $bad.CreatedAt.AddTicks(1) }
            parent { $bad.RevisionTarget = $null }
            source-version { $bad.SourceProof.Records[0] = New-BridgeObject PaperSourceRecordRef @('raw', 'event-2', 3,
                ('2' * 64), (New-PaperArray DaySourceDependency @($dep)), [string[]]@('event-3')) }
            source-dependency { $bad.SourceProof.Records[0].Dependencies[0] = New-BridgeObject DaySourceDependency @('raw','event-1',('9' * 64)) }
            source-event { $bad.SourceProof.Records[0].SourceEventIds[0] = 'different-event' }
            b1 { $bad.SourceProof.B1Refs[0] = New-BridgeObject PaperSourceB1Ref @('note','v2',('3' * 64)) }
            scene { $bad.SourceProof.SceneIds[0] = 'different-scene' }
        }
        Assert-Case (!(Invoke-BridgeMethod $store PendingMatches @($bad))) "Accepted stale $field"
        Assert-Case (Invoke-BridgeMethod $store PendingMatches @($first)) "Snapshot leaked into store for $field"
        Assert-PaperRefusal "wrong-$field" @($old[1], $bad) @($b) @($a)
    }
    Assert-Case (Invoke-PaperDecision $old[0..2]) 'Could not hold before dialogue'
    $store = New-BridgeObject PaperTraceStore @($run)
    $held = @(Invoke-BridgeMethod $store GetPendingSnapshot)
    Assert-Case (($held.AwaitingReview -join ',') -ceq 'True,True,True,False') 'Hold did not survive reload'
    $cases.Add('hold-reload')
    Assert-PaperRefusal 'stale-pre-hold' $old @($a)
    $e = Add-TestPaper '后来才写的另一张。'
    $offer = $held[0..2]
    [IO.File]::WriteAllText("$file.tmp", 'occupied')
    Assert-Case (Invoke-PaperDecision $offer) 'An abandoned temporary file blocked the hold'
    $cases.Add('occupied-stage')
    Assert-Case ([IO.File]::ReadAllText("$file.tmp") -ceq 'occupied') 'Overwrote foreign staging file'
    Remove-Item -LiteralPath "$file.tmp"
    if ($IsWindows) {
        # Permit the disk comparison, then make MoveFileEx reject replacement.
        $reader = [IO.File]::OpenRead($file)
        try { Assert-PaperRefusal 'blocked-replace' $offer @($a) @($b) }
        finally { $reader.Dispose() }
        Assert-Case (@(Get-ChildItem -LiteralPath $run -Filter '*.tmp').Count -eq 0) 'Failed save left a partial decision'
    }
    $other = New-BridgeObject PaperTraceStore @($run)
    Assert-Case ((Invoke-BridgeMethod $other MarkAllUnreadAsRead @([DateTimeOffset]::UtcNow)) -eq 1) 'Missing external read receipt'
    Assert-PaperRefusal 'changed-other-record' $offer @($a) @($b)
    $store = New-BridgeObject PaperTraceStore @($run)
    Assert-Case (Invoke-PaperDecision $offer @($a) @($b)) 'Mixed decision failed'
    $store = New-BridgeObject PaperTraceStore @($run)
    $left = @(Invoke-BridgeMethod $store GetPendingSnapshot)
    Assert-Case (($left.Id -join ',') -ceq "$b,$c,$d,$e") 'Wrong removal, reordered queue or lost new paper'
    Assert-Case (($left.AwaitingReview -join ',') -ceq 'False,True,False,False') 'Incorrect resume or undecided state'
    Assert-Case ($left[0].Text -ceq $same -and !(Invoke-BridgeMethod $store IsDelivered @($a))) 'Mistook withdrawal for delivery'
    $sent = @(Invoke-BridgeMethod $store GetDeliveredSnapshot)
    Assert-Case ($sent.Count -eq 1 -and $sent[0].Id -ceq $prior.Id -and $null -ne $sent[0].ReadAt) 'Damaged prior delivery'
    $cases.Add('mixed-decision-reload')
    Assert-PaperRefusal 'replay' $offer @($a) @($b)
    $null = Invoke-BridgeMethod $store RecordDelivered @($same, '', 'reply', $null, '', $b, $plain)
    Assert-PaperRefusal 'already-delivered' @($left[0], $left[1]) @($b, $c)
    Assert-Case (Invoke-PaperDecision @($left[1]) @() @($c)) 'Resume failed'
    $store = New-BridgeObject PaperTraceStore @($run)
    $ready = @(Invoke-BridgeMethod $store GetPendingSnapshot)
    Assert-Case (($ready.Id -join ',') -ceq "$c,$d,$e" -and $ready.AwaitingReview -notcontains $true) 'Resume did not persist'
    $cases.Add('resume-reload')
    # Exercise corrupt stores separately. A delivered/duplicate ID must not
    # become a valid pending target even if the offered body still matches.
    $valid = [IO.File]::ReadAllText($file)
    foreach ($entry in @{'duplicate-id'=$c; 'delivered-id'=$b}.GetEnumerator()) {
        [IO.File]::WriteAllText($file, $valid.Replace($d, $entry.Value))
        $store = New-BridgeObject PaperTraceStore @($run)
        $corrupt = @(Invoke-BridgeMethod $store GetPendingSnapshot)
        Assert-Case ($corrupt[1].Id -ceq $entry.Value) 'Invalid test fixture'
        Assert-Case (!(Invoke-BridgeMethod $store PendingMatches @($corrupt[1]))) "Accepted $($entry.Key)"
        Assert-Case (!(Invoke-PaperDecision @($corrupt[1]) @($entry.Value))) "Removed $($entry.Key)"
        Assert-Case ([IO.File]::ReadAllText($file) -ceq $valid.Replace($d, $entry.Value)) "Modified $($entry.Key)"
        $cases.Add($entry.Key)
    }
    if ($ReportPath) {
        [ordered]@{assemblyHash=(Get-FileHash -LiteralPath $dll).Hash; cases=$cases.ToArray()} |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output "PASS $($cases.Count) pending paper storage checks"
}
finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    $path = (Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($path) -ceq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($path) -cmatch '^pending-paper-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
