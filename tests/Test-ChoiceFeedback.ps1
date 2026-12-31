#requires -Version 7.2
# Run in a fresh pwsh for each Mono build. Only the two field-type references
# are needed. No Unity controller, game, model or saved session is started.
param(
    [Parameter(Mandatory)][string] $AssemblyPath,
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [string] $ReferenceRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
$plugin = Get-Item -LiteralPath $AssemblyPath
if (!$ReferenceRoot) {
    $ReferenceRoot = $plugin.DirectoryName
    if (!(Test-Path -LiteralPath "$ReferenceRoot/UnityEngine.CoreModule.dll")) {
        foreach ($start in @($plugin.Directory, (Get-Item -LiteralPath $PSScriptRoot))) {
            for ($p = $start; $p; $p = $p.Parent) {
                $candidate = Join-Path $p.FullName '.temp/publicizer/refs'
                if (Test-Path -LiteralPath "$candidate/UnityEngine.CoreModule.dll") {
                    $ReferenceRoot = $candidate
                    break
                }
            }
        }
    }
}
foreach ($name in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
    $ref = Join-Path $ReferenceRoot $name
    Assert-Case (Test-Path -LiteralPath $ref -PathType Leaf) "Use -ReferenceRoot pointing to the Mono build references ($name)"
    $null = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ref).Path)
}
$assembly = [Reflection.Assembly]::LoadFrom($plugin.FullName)
$failures = [Collections.Generic.List[string]]::new()
function Test-ChoiceFact([bool]$Ok, [string]$Fact) {
    if (!$Ok) { $failures.Add("$caseName $Fact") }
}
function Test-ChoiceOutcome([int]$Count, [string]$Trick, [string]$Action) {
    $caseName = "$Count/$Trick/$Action"
    $slot = $Count - 1
    $items = @(@{label='蓝色'})
    if ($Count -eq 3) { $items += @{label='白色'} }
    $last = @{label='红色'; trick=$Trick}
    if ($Trick -eq 'strike_rewrite') { $last.rewrite_label = '绿色' }
    if ($Action -eq 'same') { $last.label = '蓝色' }
    $items += $last
    $json = @{choices=$items} | ConvertTo-Json -Depth 4 -Compress
    $parsed = [object[]]@($json,$null,$null)
    Assert-Case (Invoke-BridgeMethod LilithChoicePlan TryParse $parsed) "$caseName invalid plan"
    $session = New-BridgeObject LilithChoiceSession @($parsed[1])
    $hover = $Action -notin 'same','plain'
    $blocked = $Trick -eq 'strike_block'
    if ($hover) {
        $first = Invoke-BridgeMethod $session OnHover @($slot)
        $again = Invoke-BridgeMethod $session OnHover @($slot)
        Test-ChoiceFact ($first.Changed -and !$again.Changed -and $first.DisableButton -eq $blocked) 'hover must apply once'
        if ($blocked) {
            Test-ChoiceFact ($null -eq (Invoke-BridgeMethod $session ResolveClick @($slot)) -and $session.IsActive) 'blocked click accepted or closed menu'
        }
    }
    $pick = if ($Action -eq 'other') { 0 } else { $slot }
    $resolution = switch ($Action) {
        'close'   { Invoke-BridgeMethod $session ResolveTableFlip }
        'cancel'  { Invoke-BridgeMethod $session ResolveTimeoutOrCancel @($false) }
        'timeout' { Invoke-BridgeMethod $session ResolveTimeoutOrCancel @($true) }
        default   { Invoke-BridgeMethod $session ResolveClick @($pick) }
    }
    Assert-Case ($null -ne $resolution) "$caseName missing resolution"
    $scene = Invoke-BridgeMethod LilithChoiceSession BuildSceneEvent @($resolution)
    $silent = $Action -in 'cancel','timeout'
    $click = !$silent -and $Action -ne 'close'
    Test-ChoiceFact (($null -eq $scene) -eq $silent) 'unexpected event presence'
    Test-ChoiceFact (!$session.IsActive -and $null -eq (Invoke-BridgeMethod $session ResolveClick @(0))) 'duplicate resolution'
    $texts = @($resolution.StageContextNote)
    if ($null -ne $scene) {
        Test-ChoiceFact ($scene.Kind -eq 'StageChoiceInteraction') 'scene event kind'
        $texts += $scene.Details
    }
    if ($click) {
        $expected = if ($Action -eq 'rewrite') { '绿色' } else { $items[$pick].label }
        Test-ChoiceFact ($resolution.Outcome -eq 'Clicked' -and $resolution.SelectedIndex -eq $pick -and
            $resolution.PlayerSubmissionText -ceq $expected -and $resolution.WasRewrittenOnHover -eq ($Action -eq 'rewrite')) 'wrong click or submission'
    } else {
        $outcome = @{close='TableFlipped';cancel='Cancelled';timeout='TimedOut'}[$Action]
        Test-ChoiceFact ($resolution.Outcome -eq $outcome -and !$resolution.PlayerSubmissionText) 'dismissal produced input'
    }
    foreach ($text in $texts) {
        Test-ChoiceFact ($text -notmatch '看见|看到|还是点|故意|拒绝|愿意') 'unsupported intent or perception'
        if (!$hover) {
            Test-ChoiceFact ($text.Contains($expected) -and $text -notmatch '悬停|绿色|改写|禁用') 'unused trick reported'
            continue
        }
        $effect = if ($blocked) { '禁用' } else { '改写' }
        Test-ChoiceFact ($text -notmatch '悬停|鼠标|第[123]项|白色') 'pointer or unrelated text disclosed'
        Test-ChoiceFact (($text -match '红色') -eq ($Action -eq 'rewrite')) 'selected item history'
        if ($click) {
            Test-ChoiceFact ($text -match $effect -and $text -match '点选' -and $text.Contains($expected)) 'missing state or submitted text'
            Test-ChoiceFact (($text -match '另有一项') -eq ($Action -eq 'other')) 'wrong changed item'
            $unused = if ($Action -eq 'other') { '绿色' } else { '蓝色' }
            Test-ChoiceFact (!$text.Contains($unused)) 'unused text included'
        } else {
            $status = @{close='关闭';cancel='取消';timeout='超时'}[$Action]
            Test-ChoiceFact ($text.Contains($status) -and $text.Contains('未点选') -and $text -notmatch '绿色|蓝色') 'dismissal attribution'
        }
    }
}
$prior = $env:LILITH_BRIDGE_DATA_DIR
try {
    $base = [IO.Path]::GetFullPath($ScratchRoot,$PWD.Path)
    $env:LILITH_BRIDGE_DATA_DIR = Join-Path $base ('choices-' + [guid]::NewGuid().ToString('N'))
    foreach ($count in 2,3) {
        foreach ($action in 'same','plain','rewrite','other','close','cancel','timeout') {
            Test-ChoiceOutcome $count strike_rewrite $action
        }
        foreach ($action in 'plain','other','close','cancel','timeout') {
            Test-ChoiceOutcome $count strike_block $action
        }
    }
    # Equal UserInput text, distinct recorded provenance. Exercise the projections
    # directly. This does not exercise the Unity input callback or screen display.
    foreach ($click in $false,$true) {
        $caseName = "UserInput/click=$click"
        $state = New-BridgeObject SessionState
        $event = New-BridgeObject LilithSceneEvent
        Set-BridgeProperty $event Kind ([Enum]::Parse($assembly.GetType('LilithBridge.SceneEventKind'),'UserInput'))
        Set-BridgeProperty $event Details '蓝色'
        if ($click -and $event.GetType().GetProperty('FromChoiceClick',$members)) {
            Set-BridgeProperty $event FromChoiceClick $true
        }
        Invoke-BridgeMethod $state AddSceneEvent @($event)
        $views = @(
            Invoke-BridgeMethod $state BuildSceneSummary @(,$null)
            Invoke-BridgeMethod $state BuildLilithPerspective @(,$null)
            Invoke-BridgeMethod SessionState DescribeSceneEvent @($event)
        )
        Test-ChoiceFact ($views.Count -eq 3) 'missing projection'
        foreach ($view in $views) {
            Test-ChoiceFact ($view.Contains('蓝色') -and $view.Contains('玩家点选') -eq $click -and $view.Contains('玩家说') -ne $click) 'input attribution'
        }
    }
    Write-Output "Choice feedback: 24 outcomes, 2 inputs x 3 projections, violations=$($failures.Count)"
    $failures | Select-Object -Unique | Select-Object -First 8
    Assert-Case ($failures.Count -eq 0) 'Choice outcome or provenance mismatch'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $prior
}