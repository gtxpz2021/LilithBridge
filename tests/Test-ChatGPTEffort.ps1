#requires -Version 7.2
# Fresh process, synthetic settings. Stop at the final JSON, before authentication or transport.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ReportPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$parent=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$root=Join-Path $parent ('plan-effort-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $root
function Assert-PlanRequest($cfg,[string]$kind,[string]$model,[string]$level) {
    $chat='{"messages":[{"role":"user","content":"example"}]}'
    $raw=Invoke-BridgeMethod OpenAIProtocol BuildRequest @($cfg,$chat,$kind)
    $wire=Invoke-BridgeMethod ChatGPTProtocol Adapt @($raw) | ConvertFrom-Json -AsHashtable
    Assert-Case ($wire.model -ceq $model -and $wire.stream -and !$wire.store -and !$wire.Contains('max_output_tokens')) "Wrong plan payload for $kind"
    if ($level -ceq 'api_default') {
        Assert-Case (!$wire.Contains('reasoning')) 'Default must omit reasoning'
    } else {
        Assert-Case ($wire.reasoning.effort -ceq $level) "Wrong $kind wire effort for $level"
    }
}
try {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Unexpected data root'
    $path=Join-Path $root 'config.json'
    $model='gpt-6.3-astra'
    $terra='gpt-6.1-terra'
    $levels=@('low','medium','high','xhigh','api_default')
    $labels=@('低','中','高','很高','默认')
    $plan=@{model=$model;reasoning_effort='api_default';background_model=$terra;background_reasoning_effort='low'}
    $doc=@{llm_provider='openai';meta=@{daily_defaults_version=1};openai=@{
        auth_mode='chatgpt';model=$model;reasoning_effort='api_default';chatgpt=$plan
    }}
    $doc | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $path -Encoding utf8
    $cfg=Invoke-BridgeMethod ConfigStore Refresh
    Assert-Case ($cfg.UsesChatGPT -and $cfg.OpenAIReasoningEffort -ceq 'api_default') 'Existing plan default replaced'
    Assert-PlanRequest $cfg main $model api_default
    $choices=@(Invoke-BridgeMethod DialogueProviderOptions Efforts @($cfg))
    Assert-Case (($choices -join ',') -ceq ($levels -join ',')) "Unexpected plan choices $choices"
    for($i=0;$i -lt $levels.Count;$i++) {
        $v=$levels[$i]
        Assert-Case ((Invoke-BridgeMethod DialogueProviderOptions EffortLabel @($cfg,$v)) -ceq $labels[$i]) "Wrong label for $v"
        $bound=Invoke-BridgeMethod DialogueProviderOptions BindEffort @($cfg,$v)
        $null=Invoke-BridgeMethod DialogueProviderOptions SaveEffort @($bound)
        $cfg=Invoke-BridgeMethod ConfigStore ReadUncached
        Assert-Case ($cfg.ChatGPTEffort -ceq $v -and (Invoke-BridgeMethod DialogueProviderOptions Effort @($cfg)) -ceq $v) "Lost $v after reload"
        Assert-PlanRequest $cfg main $model $v
        Assert-PlanRequest $cfg reflection $terra low
    }
    $cfg=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('background.model',$model)
    foreach($v in $levels) {
        $null=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('background.reasoning_effort',$v)
        $cfg=Invoke-BridgeMethod ConfigStore ReadUncached
        Assert-PlanRequest $cfg reflection $model $v
        Assert-PlanRequest $cfg main $model api_default
    }
    $cfg=Invoke-BridgeMethod ConfigStore SetDialogueProviderOption @('openai','reasoning_effort','high','chatgpt')
    $cfg=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('model',$model)
    Assert-PlanRequest $cfg main $model high
    $before=Get-Content -LiteralPath $path -Raw
    foreach ($v in 'none','max','invalid') {
        try { $null=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('reasoning_effort',$v); throw "Accepted $v" }
        catch { if ($_.Exception.GetBaseException() -isnot [ArgumentException]) { throw } }
    }
    Assert-Case ((Get-Content -LiteralPath $path -Raw) -ceq $before) 'Invalid choice changed settings'
    $cfg=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('auth_mode','api_key')
    $apiLevels=@('low','medium','high','xhigh','max','api_default')
    Assert-Case (!$cfg.UsesChatGPT -and (@(Invoke-BridgeMethod DialogueProviderOptions Efforts @($cfg)) -join ',') -ceq ($apiLevels -join ',') -and
        $cfg.OpenAIReasoningEffort -ceq 'api_default' -and $cfg.ChatGPTEffort -ceq 'high') 'API and plan profiles mixed'
    $chat='{"messages":[{"role":"user","content":"example"}]}'
    foreach ($level in $apiLevels) {
        $null=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('reasoning_effort',$level)
        $cfg=Invoke-BridgeMethod ConfigStore ReadUncached
        Assert-Case (!$cfg.UsesChatGPT -and $cfg.OpenAIReasoningEffort -ceq $level -and $cfg.ChatGPTEffort -ceq 'high') "API $level changed the plan or failed to reload"
        $wire=Invoke-BridgeMethod OpenAIProtocol BuildRequest @($cfg,$chat,'main') | ConvertFrom-Json -AsHashtable
        Assert-Case ($wire.model -ceq $model -and $wire.stream -and !$wire.store -and $wire.Contains('max_output_tokens')) 'Wrong API payload'
        if ($level -ceq 'api_default') {
            Assert-Case (!$wire.Contains('reasoning')) 'Default API request gained reasoning'
        } else {
            Assert-Case ($wire.reasoning.effort -ceq $level) "Wrong API wire effort for $level"
        }
    }
    $cfg=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('auth_mode','chatgpt')
    Assert-PlanRequest $cfg main $model high
    $cfg=Invoke-BridgeMethod ConfigStore SetOpenAIOption @('model','gpt-6.3-astra-unknown')
    Assert-Case ((@(Invoke-BridgeMethod DialogueProviderOptions Efforts @($cfg)) -join ',') -ceq 'api_default') 'Unrecognized model gained plan levels'
    Assert-PlanRequest $cfg main 'gpt-6.3-astra-unknown' api_default
    if ($ReportPath) {
        [ordered]@{assemblyHash=(Get-FileHash $AssemblyPath).Hash;model=$model;main=$choices;background=$levels
            defaultOmitsReasoning=$true;apiProfileIsolated=$true;sentRequests=0;result='pass'} |
            ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output 'PASS ChatGPT Astra settings, reload, main/background requests, default and API separation'
} finally {
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $actual=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($actual) -ceq $parent -and [IO.Path]::GetFileName($actual) -cmatch '^plan-effort-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
