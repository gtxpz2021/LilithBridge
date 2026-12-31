#requires -Version 7.2
# Run each assembly in a fresh pwsh process. Synthetic data only. Uses production
# selection and later independent reads. No transport, model, game or UI.
# -Baseline expects the former raw count, including unreadable later pages.
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [switch] $Baseline,
    [string] $ReportPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"

. "$PSScriptRoot/ReadingTestSupport.ps1"

function Test-ReadablePage([string]$version) {
    $ref=New-BridgeObject B1Ref @('b1',$version,'','history')
    $view=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$ref,[Threading.CancellationToken]::None,$null,$null)
    if (!$view) { return $false }
    try { return [bool](Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($view)) } finally { $view.Dispose() }
}
function Invoke-RecurrenceCase([string]$name,[int]$n=2,[string]$mode='plain',[bool]$cold=$false) {
    $root = Join-Path $run $name
    $null = New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $null = Invoke-BridgeMethod DataPaths ResetCacheForTests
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

    $early='我想你了，今天下雨。'
    $late='我想你了'
    $memory = New-ReadingStore
    $old = New-ReadingExchange $early 'None' '这可能得等过几天再看。'
    $idea='他说我想你了，想你这句话与下雨有关吗？'
    $seed = Save-ReadingSeed $old $idea
    $memory = New-ReadingStore
    $words=@('蓝色水壶还在门口','要走哪条街呢？','下午几点到达？')
    $ideas=@('我还不清楚那天的情形。','也许该走青苔小巷。','那天还有些细节没记清。')
    $refs=[Collections.Generic.List[string]]::new()
    for($i=0;$i -lt $n;$i++) {
        $episode=New-ReadingExchange $words[$i] 'None' '你想从哪里开始？'
        if ($i -eq 0) { $first=$episode }
        $refs.Add((Save-ReadingSeed $episode $ideas[$i] $seed $false))
    }
    if($mode -eq 'deny') { Set-ReadingBoundary '限制提及：蓝色水壶' }
    if($mode -eq 'deny_note') { Set-ReadingBoundary '限制提及：青苔小巷' }
    if($mode -eq 'deny_both') { Set-ReadingBoundary '限制提及：蓝色水壶'; Set-ReadingBoundary '限制提及：青苔小巷' }
    if($mode -eq 'unrelated') { Set-ReadingBoundary '限制提及：紫色贝壳' }
    if($mode -eq 'correction') { Set-ReadingBoundary '更正原话：“蓝色水壶还在门口”→“其实是暖瓶。”' 'source_corrected' }
    if($mode -eq 'deny_original') { Set-ReadingBoundary '限制提及：今天下雨' }
    if($cold) { $memory=New-ReadingStore }
    # Remove evidence only after selecting a store instance. A restart can
    # recover an incomplete synthetic line from the other retained history.
    if($mode -eq 'unreadable') { Set-ReadingArchive $first[0] 'unreadable' }
    $latest=New-ReadingExchange $late 'None' '是今天吗？'
    $prep=Invoke-BridgeMethod $memory PrepareReflection @($latest,1L)
    $step=Invoke-BridgeMethod $memory SelectB1Reflection @($config,$prep,'')
    try {
        Assert-Case ($null -ne $step) "Selection failed $name"
        $material=Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)
        $paired=Get-BridgeProperty $step OriginalWordsOnly
        $branch=if ($paired){'pair'} elseif ($material.Contains($idea)){'ordinary'} else {'other'}
        $current=Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step)
        $anyOther=$material.Contains('青苔小巷') -or $material.Contains('蓝色水壶')
        # Resolve each page through the explicit history path after selection,
        # so these reads cannot prime or otherwise alter the automatic choice.
        $resolved=@(foreach ($version in $refs){Test-ReadablePage $version})
        $valid=@($resolved | Where-Object {$_}).Count
        $prior=Test-ReadablePage $seed
        $expected=if ($mode -eq 'deny_original') { 0 }
            elseif ($mode -eq 'deny_both') { $n - 2 }
            elseif ($mode -in 'deny','deny_note','unreadable') { $n - 1 }
            else { $n }
        $wantPair=if ($Baseline) { $n -ge 2 } else { $expected -ge 2 }
        $wantBranch=if (!$prior) { 'other' } elseif ($wantPair) { 'pair' } else { 'ordinary' }
        Assert-Case ($current -and !$anyOther) "Unexpected, invalid or restricted content in $name"
        Assert-Case ($prior -eq ($mode -ne 'deny_original') -and $material.Contains($early) -eq $prior) "First page availability in $name"
        Assert-Case ($valid -eq $expected) "Expected $expected readable later pages in $name, got $valid"
        Assert-Case ($branch -ceq $wantBranch) "Expected $wantBranch in $name, got $branch"
        [ordered]@{
            name=$name; initial=$n; mode=$mode; reopened=$cold; available=$valid
            members=$resolved; selected=$branch; current=$current; containsSideText=$anyOther
            priorAvailable=$prior; containsRain=$material.Contains($early)
        }
    } finally {
       if ($step) { $step.Dispose() }
       $prep.Dispose()
    }
}
$base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run = Join-Path $base ('reading-recurrence-' + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR = $run
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)

    $cases = @(
        foreach($cold in @($false,$true)){
            $suffix=if($cold){'reopen'}else{'now'}
            foreach($n in 1,2,3){Invoke-RecurrenceCase "plain-$n-$suffix" $n 'plain' $cold}
            foreach($mode in 'deny','deny_note','deny_both','unrelated','unreadable','correction','deny_original'){
                Invoke-RecurrenceCase "$mode-$suffix" 2 $mode $cold
            }
            foreach($mode in 'deny','deny_note','deny_both','unreadable'){
                Invoke-RecurrenceCase "$mode-3-$suffix" 3 $mode $cold
            }
        }
    )
    Assert-Case ($cases.Count -eq 28 -and @($cases.name | Sort-Object -Unique).Count -eq 28) 'Missing recurrence tests'
    $report=[ordered]@{dll=(Get-FileHash -LiteralPath $AssemblyPath).Hash;baseline=$Baseline.IsPresent;cases=$cases}
    if ($ReportPath) { $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
    Write-Output "PASS $($cases.Count) reading recurrence cases"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($run) -eq $base -and
        [IO.Path]::GetFileName($run) -match '^reading-recurrence-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
