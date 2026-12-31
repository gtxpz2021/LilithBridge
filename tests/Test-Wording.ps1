#requires -Version 7.2
# One fresh pwsh per assembly, with BridgeTestSupport.ps1 and ReadingTestSupport.ps1.
param([Parameter(Mandatory)][string]$AssemblyPath,
      [string]$SupportRoot=$PSScriptRoot, [string]$ScratchRoot=[IO.Path]::GetTempPath(),
      [string]$ReferenceRoot='')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$SupportRoot/BridgeTestSupport.ps1"
. "$SupportRoot/ReadingTestSupport.ps1"
Add-Type -TypeDefinition @'
using System.Net; using System.Net.Http; using System.Text;
using System.Threading; using System.Threading.Tasks;
public sealed class WordingCapture : HttpMessageHandler {
    public int Calls; public string Json;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken t) {
        ++Calls;
        Json = await r.Content.ReadAsStringAsync(t).ConfigureAwait(false);
        return new HttpResponseMessage(HttpStatusCode.OK) {Content=new StringContent(
            "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"收到。\"}}]}",
            Encoding.UTF8,"application/json")};
    }
}
'@
function Test-WordingPacket([string]$mode,[string]$name,[string]$query,[int]$count) {
    $root=Join-Path $run "$mode-$name"
    $null=New-Item -ItemType Directory -Path $root
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Isolation failed'
    $config=New-BridgeObject BridgeConfig
    $config.DataDirectory=$root
    $config.ApiKey='synthetic-no-network'
    # The host selects the provider branch. The injected handler has no transport.
    $config.BaseUrl='https://api.deepseek.com'
    $config.ModelProvider='deepseek'
    $config.DialogueThinkingMode=$mode
    $config.B1MaterialPresentation='json'
    $config.InterventionInquiryEnabled=$true
    $config.HistoryArrangementMode='preserve_turns'
    $config.ReviewContextMode='on_demand'
    foreach ($key in 'DialogueAutoThinkingEnabled','TraceEnabled','ExperimentalPublicFinalStream','SemanticRecallEnabled','PreviousStoryEnabled','VisionEnabled','EmbodiedVerbsEnabled','Depth1PostureAnchorEnabled','LegacyReplyShaping','RuntimeContextAfterPlayer') { $config.$key=$false }
    foreach ($key in 'HistoryWindowInMessages','RuntimeContextSeparateMessage','DialogueSourceEnvelopeEnabled','DialogueNativeToolsEnabled','ReviewContextSlimSchema') { $config.$key=$true }
    # The live permission check reloads this isolated provider from disk.
    # Match only the synthetic identity supplied to WordingCapture.
    @{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl;model=$config.Model};memory=@{};dialogue=@{intervention_inquiry_enabled=$true}} |
        ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$root/config.json" -Encoding utf8
    $null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null=Invoke-BridgeMethod ConfigStore Publish @($config)
    $memory=New-ReadingStore
    $prior='我在南门拿到爸爸寄的柿子了。'
    $answer='那就跟他说一声吧。'
    $first=$name -eq 'relay'
    if (!$first) { $null=New-ReadingExchange $prior None $answer }
    $current=New-ReadingInput $query None
    $history=$memory.GetType().GetMethod('GetRequestHistory',$members).Invoke($memory,@($config))
    $owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$true)
    $capture=[WordingCapture]::new()
    $client=New-BridgeObject DeepSeekClient @($capture,$null)
    try {
        Set-BridgeProperty $owner ReviewDataRoot $root
        Set-BridgeProperty $owner ReviewConfigRoot $root
        Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
        Set-BridgeProperty $owner ReviewStore $memory
        Set-BridgeProperty $owner ReviewCurrentText $query
        $null=Invoke-BridgeMethod $client BindSelectionStore @($memory)
        $task=Invoke-BridgeMethod $client SendAsync @($config,$query,'',$null,[Threading.CancellationToken]::None,$history,$false,$null,$true,$null,$true,
            'dialogue',(Get-BridgeProperty $owner Id),$true,$owner,$memory,$null,$null,$null,$null,$null,$null)
        $reply=$task.GetAwaiter().GetResult()
        Assert-Case ($capture.Calls -eq 1 -and $reply.Text -ceq '收到。' -and $reply.SourceUserEventId -ceq $current.EventId) "$mode $name failed $($reply.Error)"
        $packet=$capture.Json|ConvertFrom-Json -Depth 55
        $m=$packet.messages
        Assert-Case (($packet.thinking.type -ceq 'enabled') -eq ($mode -ceq 'high')) 'Incorrect thinking setting'
        if ($mode -ceq 'high') {Assert-Case ($packet.reasoning_effort -ceq 'high') 'Not high'}
        $roles='system user'+(' user assistant'*[int](!$first))+(' system'*$count)+' user'
        $hits=[regex]::Matches(($m.content -join "`n"),[regex]::Escape($reminder)).Count
        $bytes=[Text.Encoding]::UTF8
        $same=[Convert]::ToBase64String($bytes.GetBytes($query)) -ceq [Convert]::ToBase64String($bytes.GetBytes($m[-1].content))
        $actual=$m.role -join ' '
        Write-Output "$mode $name hits=$hits intact=$same roles=$actual"
        Assert-Case ($hits -eq $count -and $actual -ceq $roles -and (!$count -or $m[-2].content -ceq $reminder)) "Unexpected $name reminder"
        Assert-Case ($same -and ($first -or ($m[2].content -ceq $prior -and $m[3].content -ceq $answer))) 'Text changed'
        $c=Get-BridgeProperty (Get-BridgeProperty $reply Response) Conditions
        Assert-Case ($null -ne $c) 'No dispatch conditions'
        if ($count) {
            Assert-Case ($c.WordingReminderIncluded -eq $true) 'Missing sent flag'
            $m[-2].role='user'
            $forged=Invoke-BridgeMethod $owner AtAnswerDispatch @($reply,'dialogue',($packet|ConvertTo-Json -Compress -Depth 55))
            Assert-Case ($null -ne $forged -and $null -eq $forged.WordingReminderIncluded) 'Wrong role retained a sent flag'
        } else { Assert-Case ($null -eq $c.WordingReminderIncluded) 'Unexpected flag on chat' }
    } finally { $client.Dispose();$owner.Dispose() }
}
if ($ReferenceRoot) {
    foreach ($file in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll') {
        $null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath (Join-Path $ReferenceRoot $file)).Path)
    }
}
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$reminder=$assembly.GetType('LilithBridge.DeepSeekClient').GetField('WordingReminder',$members).GetRawConstantValue()
$run=Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path ('wording-'+[guid]::NewGuid().ToString('N'))
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
try {
    foreach ($mode in 'high','off') {
        Test-WordingPacket $mode draft '爸爸说他记得前台代收。我一边剥柿子一边乐，回他一句什么好？🍊' 1
        Test-WordingPacket $mode relay '帮我给爸爸拟条消息，口气随意一点。' 1
        Test-WordingPacket $mode speech '轮到我给同事带句话了，我该怎么说比较好？' 1
        Test-WordingPacket $mode greet '帮我向大家道一声谢。' 1
        Test-WordingPacket $mode story '帮我写一段关于月亮的童话。' 0
        Test-WordingPacket $mode chat '剥到第二个了，好甜。🍊' 0
        Test-WordingPacket $mode noise '刚才听见咚的一声，这是怎么回事呀？' 0
        Test-WordingPacket $mode home '这么晚了，你怎么回家？' 0
        Test-WordingPacket $mode gift '这个小碗是朋友送给我的。' 0
    }
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
    $full=(Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^wording-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
