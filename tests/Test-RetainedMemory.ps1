#requires -Version 7.2
# Synthetic legacy ledger and original speech, written offline by 728E634E.
# No old binaries or model calls are required. Never point the store at a user profile.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath(),[string]$ReportPath,[switch]$BeforeFix)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$base=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$root=Join-Path $base ('retained-memory-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $root
$previous=$env:LILITH_BRIDGE_DATA_DIR

function Invoke-RetainedOperation([string]$line) {
    $entry=New-ReadingInput $line None
    $result=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($entry)
    Assert-Case ($null -ne $result -and $result.Succeeded) 'Existing management operation failed'
}
function Test-RetainedWithdrawal {
    $visible=@(Invoke-BridgeMethod $memory ReadExperiences @($false,$false))
    foreach ($id in $hidden) {
        Assert-Case (Invoke-BridgeMethod $memory IsExperienceSuppressed @($id)) 'Lost a withdrawal'
        Assert-Case ($visible.EventId -cnotcontains $id) 'Withdrawn speech in permitted history'
    }
    foreach ($word in '纽扣在陶罐里','衣夹在木柜里') {
        $hits=@(Invoke-BridgeMethod $memory GetRecallCandidates @($word,10))
        Assert-Case (@($hits | Where-Object { $_.Text.Contains($word) }).Count -eq 0) 'Suppressed fact in recall'
    }
}
function Test-RetainedRevision([string]$question,[bool]$available,[bool]$direct=$true) {
    if ($direct) { $null=New-ReadingInput $question None }
    $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($question,$direct)
    try {
        foreach ($reader in 'GetRecallCandidates','GetUserRequestedMemories') {
            $hits=@(Invoke-BridgeMethod $memory $reader @('橡皮章',10))
            $family=@($hits | Where-Object RecallId -CEQ $familyId)
            if (!$available) {
                Assert-Case ($family.Count -eq 0) "Restricted family from $reader"
                continue
            }
            Assert-Case ($family.Count -eq 1 -and $family[0].Revision -eq 3 -and $family[0].Text -ceq $third) "Unexpected current version from $reader"
            $context=Get-BridgeProperty $family[0] NaturalMemoryReadContext
            foreach ($words in $first,$second,$third) {
                Assert-Case ($context.Contains($words)) "Missing revision provenance from $reader"
            }
        }
    } finally { $scope.Dispose() }
}

# Only the search hit is supplied by the test. Use the real semantic selector,
# its emitted source context, its request revalidation, and its renderer.
function Get-RetainedSemantic($event,[bool]$corrected) {
    $hash=Invoke-BridgeMethod MemoryStore SemanticTextHash @($query)
    $digest=Invoke-BridgeMethod MemoryStore SemanticTextHash @($event.Text)
    $hits=[array]::CreateInstance($assembly.GetType('LilithBridge.SemanticRecallCandidate'),1)
    $hits.SetValue((New-BridgeObject SemanticRecallCandidate @($event.EventId,$digest,0.95,0,0,'utterance','',1)),0)
    $domain=[Enum]::Parse($assembly.GetType('LilithBridge.SemanticDomain'),'Events')
    $revision=$assembly.GetType('LilithBridge.SemanticRecallWorker').GetField('ModelRevision',$members).GetRawConstantValue()
    $result=New-BridgeObject SemanticRecallResult @('mock',$hash,$revision,'test',$hits,'',$true,$root,'',$domain,1L,1L,1L)
    $trace=New-BridgeObject SemanticRecallTrace
    $rows=$memory.GetType().GetMethod('SelectSemanticExperiences',$members).Invoke($memory,@($query,$result,[string[]]@(),$false,$trace))
    Assert-Case ($trace.Status -ceq 'available' -and $rows.DirectHitEventIds.Contains($event.EventId)) 'Missing semantic direct hit'
    $body=Invoke-BridgeMethod MemoryStore RenderSemanticExperiences @(,$rows)
    foreach ($word in $first,$second,$third) {
        $bound=@($rows | Where-Object Text -CEQ $word)
        Assert-Case ($bound.Count -eq 1 -and $body.Contains($word)) 'Revision source missing from historical projection'
        $context=Get-BridgeProperty $bound[0] NaturalMemoryReadContext
        Assert-Case ($context.Length -gt 0 -and $context.Contains('当前记录=') -eq !$corrected) 'Wrong current association in a historical source'
    }
    Assert-Case (Invoke-BridgeMethod $memory SemanticSupplyPermitted @($trace,$query)) 'Fresh semantic read refused'
    return $trace
}

try {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Root not isolated'
    # Each record retains every field serialized by the old build. Only the
    # containing JSON layout changed. Do not parse and rewrite timestamps in PowerShell.
    $data=[Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText("$PSScriptRoot/RetainedMemory.v1.json"))
    try {
        $seed=$data.RootElement.GetProperty('seed').GetString()
        $ledger=$data.RootElement.GetProperty('ledger')
        $events=$data.RootElement.GetProperty('experiences')
        $session=$events[0].GetProperty('SessionId').GetString()
        Assert-Case ($session -cmatch '^[a-f0-9]{32}$' -and $events.GetArrayLength() -eq 15 -and $ledger.GetArrayLength() -eq 8) 'Invalid legacy sample'
        $directory=Join-Path $root 'sessions/experiences-v1'
        $null=New-Item -ItemType Directory -Path $directory
        $ledgerPath=Join-Path $root 'v4-native-autonomous-memory.json'
        [IO.File]::WriteAllText($ledgerPath,$ledger.GetRawText())
        $lines=[string[]]@($events.EnumerateArray() | ForEach-Object { $_.GetRawText() })
        [IO.File]::WriteAllLines((Join-Path $directory "session-$session.jsonl"),$lines)
        $hidden=@(6..11 | ForEach-Object { $events[$_].GetProperty('EventId').GetString() })
        $familyId=$ledger[0].GetProperty('RecallId').GetString()
        $first,$second,$third,$other=@(0,2,4,12 | ForEach-Object { $events[$_].GetProperty('Text').GetString() })
        $otherId=$events[12].GetProperty('EventId').GetString()
    } finally { $data.Dispose() }
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $config.MemoryLifecycleEnabled=$false
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $all=@(Invoke-BridgeMethod $memory ReadExperiences @($true,$false))
    Assert-Case ($all.Count -eq 15) 'Did not open the original exchanges'
    Test-RetainedWithdrawal
    Test-RetainedRevision '橡皮章？' $false
    Test-RetainedRevision '本次回顾：橡皮章' $true
    Test-RetainedRevision '本次回顾：橡皮章' $false $false
    Test-RetainedRevision '早上好' $false
    Invoke-RetainedOperation '允许提及：橡皮章'
    $memory=New-ReadingStore
    Test-RetainedRevision '橡皮章' $true
    $ordinary=New-ReadingInput '请记住，橡皮章换了个地方。' None
    Assert-Case ($null -eq (Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($ordinary))) 'Conversational request became a local mutation'
    $memory=New-ReadingStore
    Assert-Case (Invoke-BridgeMethod $memory VerifyUserEvidence @($ordinary.EventId,$ordinary.Text)) 'New speech lost its archive source'
    Test-RetainedRevision '橡皮章' $true
    $query='橡皮章放在哪里？'
    $hit=($all | Where-Object Text -CEQ $first)
    $prior=Get-RetainedSemantic $hit $false
    $edit='更正原话：“'+$third+'”→“现在放在草稿夹里。”'
    Invoke-RetainedOperation $edit
    Assert-Case ((Invoke-BridgeMethod $memory SemanticSupplyPermitted @($prior,$query)) -eq $BeforeFix.IsPresent) 'Wrong authorization for an old semantic snapshot'
    $memory=New-ReadingStore
    $null=Get-RetainedSemantic $hit (!$BeforeFix)
    Test-RetainedRevision '橡皮章' $BeforeFix.IsPresent
    foreach ($reader in 'GetRecallCandidates','GetUserRequestedMemories') {
        $items=@(Invoke-BridgeMethod $memory $reader @('现在放在抽屉里',10))
        Assert-Case ((@($items | Where-Object Text -CEQ $third).Count -eq 1) -eq $BeforeFix.IsPresent) 'Outdated copy entered current-fact recall'
        Assert-Case (@($items | Where-Object Text -CEQ $edit).Count -eq 1) 'Lost the explicit correction'
    }
    Invoke-RetainedOperation ('收起记忆：'+$third)
    $memory=New-ReadingStore
    Test-RetainedRevision '橡皮章' $false
    Test-RetainedWithdrawal
    $score=@(Invoke-BridgeMethod $memory GetRecallCandidates @('曲谱在背包里',10))
    Assert-Case (@($score | Where-Object Text -CEQ $other).Count -eq 1) 'Unrelated legacy save disappeared'
    Invoke-RetainedOperation ('更正原话：“'+$other+'”→“曲谱在桌上。”')
    $memory=New-ReadingStore
    $score=@(Invoke-BridgeMethod $memory GetRecallCandidates @('曲谱在背包里',10))
    Assert-Case ((@($score | Where-Object Text -CEQ $other).Count -eq 1) -eq $BeforeFix.IsPresent) 'Stale original save in current facts'
    Invoke-RetainedOperation ('删除记忆：'+$other)
    $memory=New-ReadingStore
    $all=@(Invoke-BridgeMethod $memory ReadExperiences @($true,$false))
    Assert-Case ($all.EventId -cnotcontains $otherId) 'Deleted raw source survived'
    $records=@(Get-Content -LiteralPath $ledgerPath -Encoding utf8 -Raw | ConvertFrom-Json)
    Assert-Case (@($records | Where-Object { $_.Text.Contains($other) -or $_.Evidence.Contains($other) }).Count -eq 0) 'Deleted body left in ledger'
    Test-RetainedWithdrawal
    Test-RetainedRevision '橡皮章' $false
    # Older profiles can also admit raw history to recall. A bound correction
    # must remove that raw sentence from facts without erasing its history entry.
    $config.MemoryRecallIsolationEnabled=$false
    $memory=New-ReadingStore
    $raw=New-ReadingInput '铅笔盒放在窗台上。' None
    $phrase='铅笔盒放在窗台上'
    $facts=@(Invoke-BridgeMethod $memory GetRecallCandidates @($phrase,10))
    Assert-Case (@($facts | Where-Object EventId -CEQ $raw.EventId).Count -eq 1) 'Non-isolated reader did not see the raw line'
    Invoke-RetainedOperation ('更正原话：“'+$raw.Text+'”→“铅笔盒放在床头。”')
    $facts=@(Invoke-BridgeMethod $memory GetRecallCandidates @($phrase,10))
    Assert-Case ((@($facts | Where-Object EventId -CEQ $raw.EventId).Count -eq 1) -eq $BeforeFix.IsPresent) 'Archived speech incorrectly available as a current fact'
    $archive=@(Invoke-BridgeMethod $memory ReadExperiences @($false,$false))
    Assert-Case ($archive.EventId -ccontains $raw.EventId) 'Source removed from history'
    if ($ReportPath) {
        [ordered]@{sha256=(Get-FileHash -LiteralPath $AssemblyPath).Hash;seed=$seed;revisions=3;originalEvents=15;withdrawnEvents=$hidden.Count;mentionScope='pass';legacySuppression='pass';legacyDeletion='pass';staleFactExpected=$BeforeFix.IsPresent;semanticStaleReadAccepted=$BeforeFix.IsPresent} |
            ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output 'PASS old memory read, previous and first wording, mention scope, withdrawal, explicit management and reload'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$previous
    $path=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($path) -ceq $base -and [IO.Path]::GetFileName($path) -cmatch '^retained-memory-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
