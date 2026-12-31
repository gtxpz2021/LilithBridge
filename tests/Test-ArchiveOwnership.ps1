#requires -Version 7.2
# Same words, different source. Compare the ordinary page with an owned search.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ReportPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
function Read-ArchivePage([string]$source, [string]$cursor='') {
    $options=New-BridgeObject ContextDiscoveryOptions @($cursor,8192,$null)
    Set-BridgeProperty $options Reading $true
    Set-BridgeProperty $options CurrentInputId $source
    $r=Invoke-BridgeMethod $memory CaptureContextDiscovery @($words,'渡口',$config,$null,$options,[Threading.CancellationToken]::None,$null)
    return $r
}
function Get-PlayerEvents($page){
    foreach ($row in $page.Items){
        if ($row.Unit -and $row.Unit.Role -eq 'user') { $row.Unit.AnchorEventId }
    }
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=(Resolve-Path -LiteralPath $ScratchRoot).Path
$root=Join-Path $base ('archive-owner-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Unexpected data root'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $config.PreviousSessionOnDemandEnabled=$true
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $words='渡口那一晚我们说过什么？'
    $prior=New-ReadingExchange $words None '小船晚点了。'
    $other=New-ReadingExchange '这座渡口有一棵白杨。' None '还有一把长椅。'
    $current=New-ReadingInput $words None
    $unbound=@(Get-PlayerEvents (Read-ArchivePage ''))
    $owned=@(Get-PlayerEvents (Read-ArchivePage $current.EventId))
    Assert-Case ($unbound.Count -eq 3 -and $unbound -contains $current.EventId) 'Control page did not contain the current input'
    Assert-Case ($owned.Count -eq 2 -and $owned -notcontains $current.EventId -and $owned -contains $prior[0].EventId -and $owned -contains $other[0].EventId) 'Current question echoed or identical older question lost'
    Assert-Case ($memory.VerifyUserEvidence($current.EventId,$words)) 'Original destroyed'
    for($i=0;$i -lt 14;$i++){ $null=New-ReadingInput ("渡口 " + $i) None }
    $page=Read-ArchivePage $current.EventId
    Assert-Case ($page.NextCursor.Length -gt 0) 'Missing continuation'
    Assert-Case ($null -eq (Read-ArchivePage $prior[0].EventId $page.NextCursor)) 'Continuation crossed input identity'
    $next=Read-ArchivePage $current.EventId $page.NextCursor
    Assert-Case ($null -ne $next -and @(Get-PlayerEvents $next) -notcontains $current.EventId) 'Current question returned on continuation'
    if ($ReportPath) {
        [ordered]@{assemblyHash=(Get-FileHash $AssemblyPath).Hash;unbound=$unbound.Count;owned=$owned.Count;continuation='pass'} |
            ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output 'PASS archive search ownership, identical earlier messages, continuation and original evidence'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $full=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($full) -cmatch '^archive-owner-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $full -Force -Recurse
    }
}
