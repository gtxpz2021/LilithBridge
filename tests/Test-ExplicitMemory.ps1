#requires -Version 7.2
# Synthetic player inputs, no model, network or existing user history.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ReportPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$assemblyPath=(Resolve-Path -LiteralPath $AssemblyPath).Path
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
function Invoke-InvitationCase([string]$name,[string]$request,[string]$old,[bool]$reset,[string]$seed=""){
    $root=Join-Path $run "$name-$reset"
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.ResetShortTermOnStart=$reset
    $config.ProfileCaptureEnabled=$true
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
    $prior=New-ReadingInput $old None
    $save=New-ReadingInput ("记住："+$old) None
    $saved=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($save)
    Assert-Case ($saved -and $saved.Succeeded) 'No synthetic note'
    if ($seed){$late="";Set-ReadingBoundary $seed "applied"}
    $parsed=Invoke-BridgeMethod MemoryStore ParseUserMemoryCommand @($request)
    $turn=New-ReadingInput $request None
    $receipt=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($turn)
    $memory=New-ReadingStore
    $suppressed=Invoke-BridgeMethod $memory IsTextSuppressedAt @($old,$prior.Timestamp)
    $context=Invoke-BridgeMethod $memory BeginMentionRequest @('晚饭吃什么？',$false)
    try{
        $allowed=Invoke-BridgeMethod $memory IsMentionTextAllowed @('白桦小剧场')
        $draft=Invoke-BridgeMethod $memory AllowsOwnDraft @('白桦小剧场','把第二排座椅换成绿色。',[DateTimeOffset]::UtcNow)
        $unrelated=Invoke-BridgeMethod $memory AllowsOwnDraft @('铜铃与秋草','把第二排座椅换成绿色。',[DateTimeOffset]::UtcNow)
        $meta=Invoke-BridgeMethod $memory BuildMentionBoundaryContext
    } finally {$context.Dispose()}
    Assert-Case ($unrelated -and !$suppressed) "Changed prior memory or unrelated draft $name"
    if($name -eq 'remember'){
        Assert-Case ($receipt.Succeeded -and $parsed.Kind -ceq 'remember') "Lost explicit save"
    } else {
        Assert-Case ($null -eq $receipt -and $null -eq $parsed) "A conversation became a local action $name"
    }
    if ($seed) {
        Assert-Case ($meta.Contains('topic=') -and (!$allowed -eq ($name -eq 'reopen'))) "Changed earlier boundary $name"
    } else {Assert-Case ($allowed -and !$meta -and $draft) "Spurious restriction $name"}
    [pscustomobject][ordered]@{name=$name;seed=$seed;reset=$reset;draftGate=$draft;otherDraftGate=$unrelated;old=$old;request=$request;kind=if($parsed){$parsed.Kind};target=if($parsed){$parsed.Target};outcome=if($receipt){$receipt.Reason}else{'no_local_receipt'};success=if($receipt){$receipt.Succeeded};priorSuppressed=$suppressed;titleAllowedByMentionFilter=$allowed;boundary=($meta -split "`n" | Where-Object {$_ -match 'topic='}) -join ' '}
}
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$base=(Resolve-Path -LiteralPath $ScratchRoot).Path
$run=Join-Path $base ('lilith-invite-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $run
try{
    $env:LILITH_BRIDGE_DATA_DIR=$run
    $assembly=[Reflection.Assembly]::LoadFrom($assemblyPath)
    $old='白桦小剧场'
    $data=@(foreach($reset in $true,$false){
        Invoke-InvitationCase short '别再提醒我来看这件作品。' $old $reset
        Invoke-InvitationCase similar '别再提醒我来看这件作品。' '提醒我来看这件作品' $reset
        Invoke-InvitationCase named '别再提醒我来看白桦小剧场。' $old $reset
        Invoke-InvitationCase namedLong '别再提醒我来看白桦小剧场。' '白桦小剧场明天有演出' $reset
        Invoke-InvitationCase quiet '以后不要主动提醒我来看白桦小剧场。' $old $reset
        Invoke-InvitationCase topic '以后不要主动提白桦小剧场。' $old $reset
        Invoke-InvitationCase withdraw '别再提白桦小剧场。' $old $reset
        Invoke-InvitationCase invitation '以后别再叫我来看白桦小剧场。' $old $reset

        Invoke-InvitationCase bare '别提醒我看白桦小剧场。' $old $reset
        Invoke-InvitationCase please '莉莉丝，请以后不要再提醒我看白桦小剧场。' $old $reset
        Invoke-InvitationCase noNeed '不用再提醒我看白桦小剧场。' $old $reset
        Invoke-InvitationCase except '别再提醒我看白桦小剧场，等我问起时再提。' $old $reset
        Invoke-InvitationCase allow '允许主动提醒我看白桦小剧场。' $old $reset
        Invoke-InvitationCase seeded '以后可以再主动提醒我看白桦小剧场。' $old $reset '限制提及：醒我看白桦小剧场'
        Invoke-InvitationCase mixed '不要主动提醒我，白桦小剧场以后不要主动提。' $old $reset
        Invoke-InvitationCase ambiguous '别提醒狮。' '醒狮' $reset
        Invoke-InvitationCase quotedLion '别提“醒狮”。' '醒狮' $reset
        Invoke-InvitationCase colonLion '别提：醒狮。' '醒狮' $reset
        Invoke-InvitationCase quotedReminder '别再提“提醒我看白桦小剧场”。' '提醒我看白桦小剧场' $reset
        Invoke-InvitationCase singleQuote "别再提‘提醒我看白桦小剧场’。" '提醒我看白桦小剧场' $reset
        Invoke-InvitationCase quotedLimit '不要主动提“提醒我看白桦小剧场”。' $old $reset
        Invoke-InvitationCase reopen '以后允许主动提白桦小剧场。' $old $reset '限制提及：白桦小剧场'
        Invoke-InvitationCase suffix '提醒我看白桦小剧场，以后不要主动提。' $old $reset
        Invoke-InvitationCase about '关于提醒我看白桦小剧场，以后不用再提。' $old $reset
        Invoke-InvitationCase mention '以后不要主动提及醒狮。' '醒狮' $reset
        Invoke-InvitationCase mentionQi '以后不用再提起醒狮。' '醒狮' $reset
        Invoke-InvitationCase remember '请记住：别再提醒我看白桦小剧场。' $old $reset
        Invoke-InvitationCase forget '忘记提醒我看白桦小剧场。' '提醒我看白桦小剧场' $reset
        Invoke-InvitationCase end '关于白桦小剧场，以后不要主动提醒。' $old $reset
        Invoke-InvitationCase ending '白桦小剧场，以后不用再提醒。' $old $reset
        Invoke-InvitationCase question '别再提醒我看白桦小剧场吗？' $old $reset
        Invoke-InvitationCase play '「别再提醒我来看这件作品」是下一句台词。' $old $reset
        Invoke-InvitationCase rewrite '把“白桦小剧场”改成“老剧院”' $old $reset
        Invoke-InvitationCase stage '删除白桦小剧场' $old $reset
        Invoke-InvitationCase future '记住以后别再提醒我来看白桦小剧场' $old $reset
        Invoke-InvitationCase quoted '她说：“删除记忆：白桦小剧场”' $old $reset
        Invoke-InvitationCase footnote '对白改成“删除记忆：白桦小剧场”' $old $reset
        Invoke-InvitationCase judgment '收起判断白桦小剧场' $old $reset
        Invoke-InvitationCase ordinary '灯笼我改主意了，不是窗边，是阳台。' '灯笼在窗边' $reset
    })
    Assert-Case ($data.Count -eq 78) 'Missed a case'
    $root=Join-Path $run 'management'
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failure'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.SemanticRecallEnabled=$false
    $config.TraceEnabled=$false
    $config.B1ContinuityEnabled=$true
    $config.ProfileCaptureEnabled=$true
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    function Invoke-Management([string]$text,[bool]$success=$true){
        $row=New-ReadingInput $text None
        $result=Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($row)
        Assert-Case ($null -ne $result -and $result.Succeeded -eq $success) "Unexpected operation $text $result"
    }
    function Test-Topic([string]$text,[bool]$allowed,[string]$kind='None'){
        $null=New-ReadingInput $text $kind
        $scope=Invoke-BridgeMethod $memory BeginMentionRequest @($text,$true)
        try{Assert-Case ((Invoke-BridgeMethod $memory IsMentionTextAllowed @('白桦小剧场')) -eq $allowed) "Topic authorization $kind $text"}
        finally{$scope.Dispose()}
    }
    foreach ($kind in 'Clicked','Unknown','Attachment','Page','File'){
        $line=New-ReadingInput '记住：假台词' $kind
        Assert-Case ($null -eq (Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($line))) "Untrusted source $kind"
    }
    $previous=New-ReadingInput '蓝色回形针放在第二格。' None
    $correction='更正原话：“蓝色回形针放在第二格。”→“放在第三格。”'
    foreach ($line in '我之前说的“蓝色回形针放在第二格。”不准确，其实在第三格。',$correction) {
        $null=New-ReadingInput $line None
        $memory=New-ReadingStore
        $null=Invoke-BridgeMethod $memory BeginB1Read @($true)
        Assert-Case (!(Invoke-BridgeMethod $memory HasRawSourceCorrection @($previous.EventId))) 'Uncommitted words changed a historical source'
    }
    Invoke-Management '更正原话：“蓝色回形针”→“第三格”' $false
    Invoke-Management $correction
    $memory=New-ReadingStore
    $null=Invoke-BridgeMethod $memory BeginB1Read @($true)
    Assert-Case (Invoke-BridgeMethod $memory HasRawSourceCorrection @($previous.EventId)) 'Missing saved relationship'
    $null=New-ReadingInput '同文异次。' None
    $null=New-ReadingInput '另一次开口。' None
    $null=New-ReadingInput '同文异次。' None
    Invoke-Management '更正记忆：“同文异次。”→“未定”' $false
    Invoke-Management '更正原话：“同文异次。”→“未定”' $false
    foreach($words in "收起记`r忆：同文异次。","记住：故事第二段`n这是剧中台词。","收起判断：标题`n第二行"){
        $row=New-ReadingInput $words None
        Assert-Case ($null -eq (Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($row))) 'Reinterpreted a multiline message'
    }
    Invoke-Management '限制提及：A-B'
    Invoke-Management '允许提及：AB' $false
    Invoke-Management '允许提及：A-B'
    Invoke-Management '限制提及：白桦小剧场'
    Test-Topic '白桦小剧场？' $false
    Test-Topic '本次回顾：白桦小剧场' $false Clicked
    Test-Topic '本次回顾：白桦小剧场' $true
    Test-Topic '早上好' $false
    Invoke-Management '允许提及：白桦小剧场'
    Test-Topic '早上好' $true
    Invoke-Management '收起记忆：蓝色回形针放在第二格。'
    $memory=New-ReadingStore
    $available=@(Invoke-BridgeMethod $memory ReadExperiences @($false,$false))
    Assert-Case (@($available | Where-Object Text -CEQ $correction).Count -eq 1) 'An unrelated identical line was removed or a linked correction was left behind'
    Invoke-Management '记住：灰色火车票'
    Invoke-Management '收起记忆：火车票' $false
    Invoke-Management '删除记忆：灰色火车票吗？' $false
    Invoke-Management '更正记忆：“灰色火车票”→“淡蓝色火车票”'
    Invoke-Management '收起记忆：淡蓝色火车票'
    Invoke-Management '记住：另一张车票'
    Invoke-Management '记住：第二张车票'
    Invoke-Management '收起包含：张车票'
    Invoke-Management '记住：铅笔芯'
    Invoke-Management '删除记忆：铅笔芯'
    Invoke-Management '档案偏好：靛蓝'
    $null=New-ReadingInput '这句台词是“我喜欢橙色，以后叫我小橙”。' None
    $memory=New-ReadingStore
    $profile=@(Invoke-BridgeMethod $memory GetProfileEntries @(16))
    Assert-Case ($profile.Count -eq 1 -and $profile[0].Text -ceq '靛蓝') 'Profile did not persist exactly'
    Assert-Case (Invoke-BridgeMethod $memory IsTextSuppressedAt @('淡蓝色火车票',$null)) 'Exact withdrawal missing'
    foreach($text in '另一张车票','第二张车票'){
        Assert-Case (Invoke-BridgeMethod $memory IsTextSuppressedAt @($text,$null)) "Literal batch lost $text"
    }
    if($ReportPath){
        [ordered]@{assemblyHash=(Get-FileHash $assemblyPath).Hash;cases=$data;management='pass'} |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output "PASS $($data.Count) command routing cases and explicit management, source, profile, reload and permission checks"
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $path=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($path) -ceq ([IO.Path]::TrimEndingDirectorySeparator($base)) -and [IO.Path]::GetFileName($path) -cmatch '^lilith-invite-[a-f0-9]{32}$'){Remove-Item -LiteralPath $path -Recurse -Force}
}
