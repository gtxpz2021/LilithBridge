#requires -Version 7.2
# Synthetic, offline. The expected source is an event, citation or edition,
# never a string match. No active player data or model connection required.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"

function Get-ReadArguments([string]$alias,[string]$words) {
    $body=@{scope='archive_search';question=$query;ref="related:$alias";query=$words}|ConvertTo-Json -Compress
    [object[]]$p=@($body.PSObject.BaseObject,$request.PSObject.BaseObject,$null,$null)
    if ($parser.Invoke($null,$p)) { return $p[2] }
}
function Get-ArchiveMatches([string]$words,$options=$null) {
    if(!$options) {
        $options=New-BridgeObject ContextDiscoveryOptions @('',8192,$null)
        Set-BridgeProperty $options Reading $true
    }
    Set-BridgeProperty $options CurrentInputId $current.EventId
    Invoke-BridgeMethod $memory CaptureContextDiscovery @($query,$words,$config,$null,$options,[Threading.CancellationToken]::None,$null)
}
function Test-ReadingAccess($page) {
    Invoke-BridgeMethod $memory TryUseContextDiscovery @($page,$query,$config,[Func[bool]]{$true})
}
$previous=$env:LILITH_BRIDGE_DATA_DIR
$base=(Resolve-Path -LiteralPath $ScratchRoot).Path
$root=Join-Path $base ('archive-self-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $root
try {
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $parser=$assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) | Where-Object {
        $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Wrong test root'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.TraceEnabled=$false
    $config.EmbodiedCodeEnabled=$false
    $config.EmbodiedRoomEnabled=$false
    $config.SemanticRecallEnabled=$false
    $config.B1ContinuityEnabled=$true
    $config.B1ReflectionEnabled=$true
    $config.EmbodiedVerbsEnabled=$true
    $config.ReviewContextMode='on_demand'
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $worked=New-ReadingExchange '车票背面画一排芦苇，蓝印子留着当水面好吗？' None '我想把岸上的小灯画歪一点，就叫睡帽渡口。'
    $note=Save-ReadingSeed $worked '他也许想留下那个蓝印子。'
    $null=New-ReadingExchange '周日下午一起去看电影吧？' None '想看哪部？'
    $memory=New-ReadingStore
    $changed=New-ReadingExchange '周日先不接着画了，等手好。' None '那幅先放着。'
    $null=New-ReadingExchange '你可以另写故事，不要再提醒我了。' None '知道了。'
    $memory=New-ReadingStore
    $query='最初怎么开始的？'
    $current=New-ReadingInput $query None
    $request=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewConfigRoot $root
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $catalog=Invoke-BridgeMethod $memory CurrentLogicalMessageCatalog
    $original=Invoke-BridgeMethod $catalog FindByEvent @($worked[0].EventId)
    $answer=Invoke-BridgeMethod $catalog FindByEvent @($worked[1].EventId)
    $anchor=Invoke-BridgeMethod $catalog FindByEvent @($changed[0].EventId)
    # Give an equal sentence a second owner. A text hash is not an edition
    # number or a speaker identity.
    $duplicate=New-ReadingExchange '把刚才那句复述一遍。' None $changed[0].Text
    # Only the answer supplies lookup words. Check the stored relationship even
    # when later conversations repeat part of the historical quotation.
    foreach($repeat in 0,1,2) {
        if($repeat) { $null=New-ReadingExchange '车票背面画一排芦苇，你还记得我问过几次吗？' None '记得你说过蓝印子。' }
        $page=Get-ArchiveMatches $answer.Text
        $found=@($page.Items|Where-Object Reference -ceq $answer.Key)
        Assert-Case ((Test-ReadingAccess $page) -and $found.Count -eq 1 -and $found[0].SourceQuestion.Key -ceq $original.Key -and $found[0].SourceQuestionBodyIncluded) 'A later mention displaced the original question'
    }
    $trail=Invoke-BridgeMethod $memory ReadCitationTrail @($request,"b1:$note")
    Assert-Case ($null -ne $trail -and (Get-BridgeProperty $trail Citations).Words.Units[0].Key -ceq $original.Key) 'Wrong event behind a note'
    # Hold the edition title back. Use the original gesture bound to the
    # historical source, not the current head or a second file with equal text.
    $ws=New-BridgeObject SealedEncounterWorkspace @($root)
    $title='河的这一面'
    $body='岸边有一盏歪歪的小灯。'
    $saved=Invoke-BridgeMethod $ws WriteDraft @($title,$body,[DateTimeOffset]::UtcNow,'dialogue',$null)
    $shared=Invoke-BridgeMethod $ws Publish @($saved.Item4)
    $pos=New-BridgeObject ManuscriptReference @((Get-BridgeProperty $shared SourceKey),$shared.Sha256,0,$body.Length)
    $gesture=Invoke-BridgeMethod $memory AddPageSubmission @('那一行是哪版写的？',$pos,$true)
    $null=Invoke-BridgeMethod $ws WriteDraft @($title,'第二版删掉了那一行。',[DateTimeOffset]::UtcNow,'dialogue',$null)
    $null=Invoke-BridgeMethod $ws WriteDraft @('相同文字的另一篇',$body,[DateTimeOffset]::UtcNow,'dialogue',$null)
    $ws=New-BridgeObject SealedEncounterWorkspace @($root)
    $read=Invoke-BridgeMethod PointedManuscript Read @($gesture,$ws,$memory)
    Assert-Case ($null -ne $read -and $read.Title -ceq $title -and $read.Revision -eq 1 -and $read.Excerpt -ceq $body) 'Gesture did not recover original edition'
    $alias=Invoke-BridgeMethod $request RegisterVisibleArchiveUnit @($anchor,$null)
    Assert-Case ($alias -cmatch '^#v[0-9a-f]{8}$') 'Invalid shown reference'
    Assert-Case ($null -eq (Get-ReadArguments $alias '电影') -and $null -eq (Get-ReadArguments '#vwrong' '画')) 'Unseen words or alias accepted'
    $argsForRead=Get-ReadArguments $alias '画'
    $page=Get-ArchiveMatches $argsForRead.Query $argsForRead.Discovery
    Assert-Case ((Get-BridgeProperty $page FollowingClue) -and (Test-ReadingAccess $page) -and $page.Items.Count -le 6 -and $page.NextCursor -eq '') 'Invalid detour'
    Assert-Case ($page.Items.Reference -ccontains $original.Key -and $page.Items.Reference -cnotcontains $anchor.Key) 'Lost the old ticket or repeated the seed'
    Assert-Case (@($page.Items | Where-Object { $_.Unit.Role -eq 'assistant' -and $_.Text -ceq $anchor.Text }).Count -eq 1) 'Identical wording from a different person was erased'
    $priorLimit=$config.ReviewMaxRecords
    $config.ReviewMaxRecords=1
    Assert-Case (!(Test-ReadingAccess $page) -and (Get-ArchiveMatches $argsForRead.Query $argsForRead.Discovery).Items.Count -eq 1) 'Read cap bypassed'
    $config.ReviewMaxRecords=$priorLimit
    Assert-Case ((Test-ReadingAccess $page) -and $null -eq (Get-ReadArguments $alias ('画'*301))) 'Invalid length or lost page'
    Assert-Case (@($page.Items | Where-Object { $_.Generated -or $_.Reference -ceq ('utterance/'+$current.EventId) }).Count -eq 0) 'Unexpected sources'
    $config.ExperienceArchiveEnabled=$false
    Assert-Case (!(Test-ReadingAccess $page) -and $null -eq (Get-ReadArguments $alias '画')) 'Disabled archive still visible'
    $config.ExperienceArchiveEnabled=$true
    $late=''
    Set-ReadingBoundary '限制提及：等手好'
    Assert-Case (!(Test-ReadingAccess $page) -and $null -eq (Get-ReadArguments $alias '画')) 'Seed revoked between selection and dispatch'
    Assert-Case ($null -ne (Get-ArchiveMatches '车票')) 'Lost ordinary search'
    Write-Output 'PASS source-bound replies after 0/1/2 repeats, exact note, edition without title, single-character detour, revoked seed and normal search'
} finally {
    if (Get-Variable request -ErrorAction SilentlyContinue) { $request.Dispose() }
    $env:LILITH_BRIDGE_DATA_DIR=$previous
    $resolved=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($resolved) -ceq [IO.Path]::TrimEndingDirectorySeparator($base) -and
        [IO.Path]::GetFileName($resolved) -cmatch '^archive-self-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
