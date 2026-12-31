#requires -Version 7.2
# Test final B1 source bindings and re-use of previously readable reply quotes.
# Local synthetic archive only. Run from a fresh PowerShell process.
param(
    [Parameter(Mandatory)][string]$AssemblyPath,
    [string]$ScratchRoot = [IO.Path]::GetTempPath()
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Add-BudgetReply([string[]]$parts,[switch]$Standalone) {
    $rid=[guid]::NewGuid().ToString('N')
    $null=Invoke-BridgeMethod $memory BeginReflectionDelivery @($inputRow.EventId,$rid)
    for ($i=0;$i -lt $parts.Count;$i++) {
        $id=if ($Standalone) {'old-delivered-'+$rid} else {$rid+':'+$i}
        $row=Invoke-BridgeMethod $memory AddHistory @('assistant',$parts[$i],$id,'chat',$inputRow.EventId,$false,[DateTimeOffset]::UtcNow,$true)
        Assert-Case ($row.EventId -ceq $id -and $row.Text -ceq $parts[$i] -and $row.Origin -ceq 'model' -and $row.DeliveryState -ceq 'delivered') 'Bad synthetic display'
        $window.Add($row)
    }
    $null=Invoke-BridgeMethod $memory EndReflectionDelivery @($inputRow.EventId,$rid,'completed',$true,$id,$parts.Count,[DateTimeOffset]::UtcNow)
}

function Invoke-BudgetCase([string]$name) {
    $root=Join-Path $run $name
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.EmbodiedRoomEnabled=$false
    $config.EmbodiedCodeEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $config.ReviewContextMode='on_demand'
    $config.B1ContinuityEnabled=$true
    $config.B1ReflectionEnabled=$true
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $late='给这幅画再加点什么？'
    $inputRow=New-ReadingInput $late None
    $window=[Collections.Generic.List[object]]::new()
    $window.Add($inputRow)
    $left='我想画一盏翡'
    $right='翠宫灯。'
    $safe='再添一座小石桥。'
    switch($name) {
        chars {
            $pad='风'*(3600-$late.Length-$left.Length-$right.Length)
            Add-BudgetReply @(($pad+$left),$right)
            Assert-Case ((($window.Text -join '').Length) -eq 3600) 'Wrong character boundary'
            Add-BudgetReply @($safe)
        }
        slots {
            Add-BudgetReply (@('云。')*21+@($left,$right))
            Assert-Case ($window.Count -eq 24) 'Wrong record boundary'
            Add-BudgetReply @($safe)
        }
        standalone {Add-BudgetReply @($safe) -Standalone}
        separate {Add-BudgetReply @($left); Add-BudgetReply @($right)}
        old_page {Add-BudgetReply @($left,$right)}
        same {Add-BudgetReply @($left,$right); Add-BudgetReply @($safe)}
    }
    $expected=if ($name -eq 'separate') { @(1,2) } else {$window.Count-1}
    $latest=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),$window.Count)
    for ($i=0;$i -lt $window.Count;$i++) {$latest.SetValue($window[$i].PSObject.BaseObject,$i)}
    if ($name -eq 'old_page') {
        $note='试着把街边那点光留在画里。'
        $null=Save-ReadingSeed $latest $note
        $request=New-BridgeObject DialogueRequest @($config,'current',$null,'那页笔记呢？',$null,'dialogue',$true)
        Set-BridgeProperty $request ReviewStore $memory
        Set-BridgeProperty $request ReviewDataRoot $root
        Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        $trail=Invoke-BridgeMethod $memory ReadThoughtTrail @($request,$note,'当时呢？')
        Assert-Case ($trail -and (Get-BridgeProperty $trail Json).Contains($left+$right)) 'Joined quote missing'
        $before=Invoke-BridgeMethod $memory TryUseThoughtTrail @($trail,'',$config,[Func[bool]]{$true})
        Assert-Case $before 'Original quote not usable'
        Set-ReadingBoundary '限制提及：翡翠宫灯'
        $after=Invoke-BridgeMethod $memory TryUseThoughtTrail @($trail,'',$config,[Func[bool]]{throw 'Stale quote used'})
        Assert-Case (!$after) 'Stale quote accepted'
        return
    }
    Set-ReadingBoundary '限制提及：翡翠宫灯'
    $step=Invoke-BridgeMethod $memory CaptureB1Reconsideration @($config,[guid]::NewGuid().ToString('N'),$null,[Threading.CancellationToken]::None,$latest,$null)
    Assert-Case ($null -ne $step) "Missing capture in $name"
    try {
        $page=(Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)) | ConvertFrom-Json
        $packet=$step.GetType().GetField('Packet',$members).GetValue($step)
        $refs=Get-BridgeProperty $packet ShortRefs
        $indices=@(foreach ($item in $page.recent_utterances) {
            $id=$refs[$item.source_ref].Version
            $index=[array]::IndexOf([string[]]$window.EventId,[string]$id)
            Assert-Case ($index -ge 0 -and $item.text -ceq $window[$index].Text -and $item.speaker -ceq $window[$index].Role) 'Bad source binding'
            $index
        })
        $want=@(0)+@($expected)
        $current=Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step)
        $fp=@((Get-BridgeProperty $packet Footprint) | ForEach-Object Version)
        $pass=$current -and ($indices -join ',') -ceq ($want -join ',') -and $refs.Count -eq $want.Count -and ($fp -join ',') -ceq ($window.EventId[$want] -join ',')
        Assert-Case $pass "Bad materials, source bindings or permissions in $name"
    } finally {$step.Dispose()}
}
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$run=Join-Path $base ('budget-'+[guid]::NewGuid().ToString('N'))
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$null=New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    foreach ($name in 'chars','slots','standalone','separate','same','old_page') {
        Invoke-BudgetCase $name
    }
    Write-Output 'PASS 6 reply permission and reading budget cases'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    if ([IO.Path]::GetDirectoryName($run) -eq $base -and [IO.Path]::GetFileName($run) -match '^budget-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
