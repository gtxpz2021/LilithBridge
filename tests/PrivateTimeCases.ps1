# Dot-sourced by Test-PrivateLines.ps1. Only the input clock and model choices
# are synthetic. The controller selects, binds, dispatches and settles each turn.
$base = [datetime]::new(2026,12,28,8,0,0,[DateTimeKind]::Local)
function At-Minute([int]$minute) {
    $script:local = $base.AddMinutes($minute)
    $script:clock = [single](3600 + $minute*60)
}
function Probe-Time([int]$minute) {
    At-Minute $minute
    $pacing = Get-BridgeProperty $br ProactivePacing
    $suppressed = @(Invoke-BridgeMethod $pacing BuildSuppressedKinds @([single]$script:clock,$script:local))
    if ('own_draft' -in $suppressed) { return }
    $item = Invoke-BridgeMethod $br QuietDraftOpportunity @([single]$script:clock,[double]600,[double]3,$false,[datetimeoffset]$script:local)
    if ($null -ne $item) { Get-BridgeProperty $item Kind }
}
function Book-Time($owner,[string]$name,[int]$minutes) {
    Set-Choice $owner @{when='quiet';text=$name;after_minutes=$minutes}
    $staged = Get-BridgeProperty $owner StagedLine
    Set-BridgeProperty $staged WrittenAt ([datetimeoffset]$script:local)
    Set-BridgeProperty $staged NotBeforeUtc ([datetimeoffset]$script:local.AddMinutes($minutes))
    Complete-Turn $owner
}
function Visit-At([int]$minute,[string]$name) {
    $kind = Probe-Time $minute
    if (!$kind) { return }
    if (!$name) {
        $picked = $type.GetField('_quietCandidate',$members).GetValue($br)
        $name = (Get-BridgeProperty $picked Value).Text
    }
    $q = Open-Turn $kind $name
    $pacing = Get-BridgeProperty $br ProactivePacing
    $null = Invoke-BridgeMethod $pacing MarkDispatched @([single]$script:clock,$kind,$script:local,$config)
    $null = Invoke-BridgeMethod $pacing ObserveQuiet @([single]$script:clock,$kind,$config)
    return $q
}
function New-TimeRoot([string]$group) {
    $script:caseName = $group + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)
    Start-IsolatedController $caseName
    At-Minute 0
}
if ($Phase -in 'clockwrite','clockread') {
    Start-IsolatedController 'across'
    $config.ProactiveCooldownSeconds = 600
    $config.ProactiveQuietRecheckSeconds = 90
    if ($Phase -eq 'clockwrite') {
        At-Minute 0
        Send-Player
        Book-Time (Open-Turn 'player') '暗房' 10
        At-Minute 3
        Send-Player
        Book-Time (Open-Turn 'player') '泳池' 32
        Book-Time (Visit-At 10 '暗房') '暗房' 1
        Book-Time (Visit-At 20 '暗房') '暗房' 1
        return
    }
    Assert-Case ($null -eq (Probe-Time 30)) 'New process reset a reserved interval'
    Complete-Turn (Visit-At 35 '泳池')
    Assert-Case ($null -eq (Probe-Time 46)) 'A sibling removed transport pacing'
    Complete-Turn (Visit-At 50 '暗房')
    Assert-Order ''
    Write-Output 'fresh-process=quiet30,泳池35,quiet46,暗房50'
    return
}
foreach ($path in 'alone','aside','silent','restart','reply') {
    New-TimeRoot $path
    Send-Player
    Book-Time (Open-Turn 'player') '显影' 50
    At-Minute 3
    Send-Player
    $q = Open-Turn 'player'
    if ($path -eq 'alone') { Complete-Turn $q } else {
        Book-Time $q '窗外' 10
        $earlier = Visit-At 15 '窗外'
        Assert-Case ($null -ne $earlier) 'First appointment missing'
        if ($path -eq 'aside') { Set-Choice $earlier @{when='set_aside'} }
        Complete-Turn $earlier
    }
    if ($path -eq 'restart') { Start-IsolatedController $caseName }
    if ($path -eq 'reply') { At-Minute 24; Send-Player; Complete-Turn (Open-Turn 'player') }
    Assert-Case ($null -eq (Probe-Time 45)) 'Not-before time violated'
    $later = Visit-At 55 '显影'
    $seen = $null -ne $later
    if ($seen) { Complete-Turn $later }
    $held = @(Read-Entries | Where-Object { $_.Text -eq '显影' -and $_.WaitForPlayer }).Count
    $extra = $null -ne (Probe-Time 120)
    Write-Output "path=$path later=$seen locked=$held extra=$extra"
    Assert-Case ($seen -eq (!$PriorPolicy -or $path -in 'alone','reply')) "Unexpected later choice on $path"
    Assert-Case (!$extra) 'A completed or set-aside entry woke the backlog'
}

# A and B coincide: no automatic processing of a due pile, even if the game
# restarts. The next player turn gives the remaining item a new opening.
New-TimeRoot 'same'
Send-Player
Book-Time (Open-Turn 'player') '桥面' 15
At-Minute 3
Send-Player
Book-Time (Open-Turn 'player') '河床' 12
Complete-Turn (Visit-At 16 '桥面')
Start-IsolatedController $caseName
Assert-Case ($null -eq (Probe-Time 60)) 'Co-due backlog consumed another opportunity'
At-Minute 61
Send-Player
Complete-Turn (Visit-At 77 '河床')
Assert-Order ''
Write-Output 'same-window=1 restart=0 after-player=1'

if ($PriorPolicy -and !$ControlPacing) { return }

# Two pre-existing appointments, one clock. Five-minute sample spacing,
# 10-minute ordinary cooldown, occupied/focus/idle gates left clear.
function Replay-Day([string]$scenario) {
    New-TimeRoot $scenario
    $config.ProactiveCooldownSeconds = 600
    $config.ProactiveQuietRecheckSeconds = 90
    Send-Player
    Book-Time (Open-Turn 'player') '甲' 10
    At-Minute 3
    Send-Player
    $q = Open-Turn 'player'
    if ($scenario -in 'brief','both','both_reload','withdraw','six','six_long') { Book-Time $q '乙' 62 }
    else { Complete-Turn $q }
    if ($scenario -in 'six','six_long') {
        foreach ($pair in @(@('丙线',90),@('丁线',145),@('戊线',200),@('己线',300))) {
            At-Minute 4
            Send-Player
            Book-Time (Open-Turn 'player') $pair[0] ($pair[1] - 4)
        }
    }
    $log = [Collections.Generic.List[string]]::new()
    $messages = [Collections.Generic.List[int]]::new()
    $resets = @(switch ($scenario) { 'reload' {35} 'both_reload' {35,95,205} 'quick_reload' {15} })
    $resetCount = 0
    $horizon = if ($scenario -eq 'six_long') { 2880 } else { 480 }
    for ($m=10; $m -le $horizon; $m+=5) {
        if ($m -in $resets) {
            $resetCount++
            Start-IsolatedController $caseName
            $config.ProactiveCooldownSeconds = 600
            $config.ProactiveQuietRecheckSeconds = 90
        }
        if ($scenario -eq 'reply' -and $m -eq 30) {
            At-Minute $m
            Send-Player
            Complete-Turn (Open-Turn 'player')
            $messages.Add($m)
        }
        if ($messages.Count -and $m - $messages[$messages.Count-1] -lt 10) { continue }
        $q = Visit-At $m ''
        if ($null -eq $q) { continue }
        $id = (Get-BridgeProperty (Get-BridgeProperty $q LineAtStart) Value).Text
        $log.Add("$id$m")
        if ($id -eq '乙' -and $scenario -in 'brief','withdraw') {
            if ($scenario -eq 'withdraw') { Set-Choice $q @{when='set_aside'} }
            Complete-Turn $q
        } else {
            if ($scenario -eq 'work') { Set-BridgeProperty $q HasPlacedPage $true }
            Book-Time $q $id 1
        }
    }
    $steps = $log -join ','
    Assert-Case ($resetCount -eq $resets.Count) 'Missed simulated restart'
    return [pscustomobject]@{Trace=$steps;Count=$log.Count;Resets=$resetCount}
}
$steps = @{}
foreach ($key in 'alone','brief','withdraw','work','both','reload','both_reload','reply','quick_reload','six','six_long') {
    $result = Replay-Day $key
    $steps[$key] = $result.Trace
    Write-Output "day=$key n=$($result.Count) resets=$($result.Resets) trace=$($result.Trace)"
}
Assert-Case ($steps.alone -eq $steps.work) 'Changing work markers altered the rhythm'
Assert-Case ($steps.alone -eq '甲10,甲20,甲50,甲110,甲230,甲470') 'Single timer diverged from own_time'
Assert-Case ($steps.reply -eq '甲10,甲20,甲40,甲50,甲80,甲140,甲260') 'Reply did not restart pacing'
if (!$PriorPolicy) {
    Assert-Case ($steps.alone -eq $steps.reload -and $steps.alone -eq $steps.quick_reload) 'Restart moved the renewal'
    Assert-Case ($steps.both -eq $steps.both_reload) 'Restart changed competition'
    Assert-Case ($steps.brief -eq $steps.withdraw -and $steps.brief.Contains('乙65') -and
        ($steps.brief -replace ',乙65','') -eq $steps.alone) 'A different activity moved the first appointment'
    Assert-Case (($steps.both -split ',').Count -le 7 -and $steps.both.Contains('乙65')) 'Independent loops reset the common pace'
    Assert-Case (($steps.six -split ',').Count -le 11 -and $steps.six.Contains('己线300')) 'Many appointments reset the common pace'
    foreach ($label in '甲','乙','丙线','丁线','戊线','己线') {
        Assert-Case ([regex]::Matches($steps.six_long,$label).Count -ge 2) 'Some appointments never got their second visit'
    }
    New-TimeRoot 'own-choice'
    Send-Player
    Book-Time (Open-Turn 'player') '等天亮' 10
    Book-Time (Visit-At 10 '等天亮') '等天亮' 1
    Book-Time (Visit-At 20 '等天亮') '等天亮' 150
    At-Minute 30
    Send-Player
    Complete-Turn (Open-Turn 'player')
    Assert-Case ($null -eq (Probe-Time 160)) 'Player overrode her chosen floor'
    Complete-Turn (Visit-At 170 '等天亮')
    Assert-Order ''
    Write-Output 'player30 respects personal floor=170'

    New-TimeRoot 'memory-only'
    $config.PersistedSelfDraftEnabled = $false
    Send-Player
    Book-Time (Open-Turn 'player') '仅此会话' 10
    Book-Time (Visit-At 10 '仅此会话') '仅此会话' 1
    Book-Time (Visit-At 20 '仅此会话') '仅此会话' 1
    At-Minute 25
    Complete-Turn (Open-Turn 'quiet_presence')
    Assert-Case ($null -eq (Probe-Time 40)) 'Opening another turn reset memory-only timing'
    Complete-Turn (Visit-At 50 '仅此会话')
    Assert-Case (!(Test-Path $file)) 'Disabled storage wrote private lines'
    Write-Output 'memory-only other-turn25=quiet40,ready50 disk=off'

    $new = Join-Path $ScratchRoot ('cross-' + [guid]::NewGuid().ToString('N').Substring(0,8))
    $null = New-Item -ItemType Directory -Path $new
    foreach ($step in 'clockwrite','clockread') {
        & "$PSHOME/pwsh.exe" -NoProfile -NonInteractive -File "$PSScriptRoot/Test-PrivateLines.ps1" -Phase $step -ScratchRoot $new -ReferenceRoot $ReferenceRoot -AssemblyPath $AssemblyPath
        if ($LASTEXITCODE -ne 0) { throw "Failed $step" }
    }
}
