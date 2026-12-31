#requires -Version 7.2
# Fresh process, synthetic profiles only. No UI, game, model or account access.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ReportPath,
      [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
$oldRoot=$env:LILITH_BRIDGE_DATA_DIR
$parent=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$root=Join-Path $parent ('reflection-settings-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $root
try {
    $env:LILITH_BRIDGE_DATA_DIR=$root
    $assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $null=Invoke-BridgeMethod DataPaths ResetCacheForTests
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Unexpected data root'
    $configType=$assembly.GetType('LilithBridge.BridgeConfig',$true)
    foreach($name in 'AutonomousMemoryExtractEveryTurn','NaturalMemoryPreGateEnabled'){
        Assert-Case ($null -eq $configType.GetProperty($name,$members)) "Retired setting still bound: $name"
    }
    $path=Join-Path $root 'config.json'
    foreach($legacy in 'true','false','missing'){
        $doc=[ordered]@{
            llm_provider='deepseek'
            active_provider='deepseek'
            provider_profiles=@{deepseek=@{model='deepseek-flash'}}
            model_tasks=@{memory=@{model='repair-test';max_tokens=218};reflection=@{model='reflection-test'}}
            meta=@{daily_defaults_version=1;reflection_enabled=$false;touch_event_repair_enabled=$false}
            b1=@{retrospective_development_enabled=$false}
            openai=@{background=@{enabled=$false};chatgpt=@{background_enabled=$false}}
            memory=@{user_write_enabled=$false;autonomous_memory_enabled=$false}
        }
        if ($legacy -ne 'missing') {
            $doc.memory.extract_every_turn=($legacy -eq 'true')
            $doc.memory.natural_memory_pre_gate_enabled=($legacy -eq 'false')
            $doc.b1.paired_reading_for_later=($legacy -eq 'false')
        }
        $doc | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
        $cfg=Invoke-BridgeMethod ConfigStore ReadUncached
        Assert-Case ($cfg.PairedReadingForLater -eq ($legacy -eq 'false')) 'Pair choice opt-in read incorrectly'
        Assert-Case (!$cfg.ReflectionEnabled -and !$cfg.B1ReflectionEnabled) 'Old reflection choices lost on read'
        $result=Invoke-BridgeMethod ConfigStore SetNormalUse @($cfg,$null,$null,$null,$null)
        $cfg=$result.Config
        Assert-Case ($cfg.PairedReadingForLater -eq ($legacy -eq 'false')) 'Recommended settings changed optional private choice'
        Assert-Case (!$cfg.ReflectionEnabled -and !$cfg.B1ReflectionEnabled) 'Recommended settings overwrote legacy opt-out'
        $before=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
        Assert-Case (($before.memory.Contains('extract_every_turn')) -eq ($legacy -ne 'missing')) 'Extraction key inserted or removed'
        if($legacy -ne 'missing'){
            Assert-Case ($before.memory.extract_every_turn -eq $doc.memory.extract_every_turn -and
                $before.memory.natural_memory_pre_gate_enabled -eq $doc.memory.natural_memory_pre_gate_enabled) 'Unknown keys rewritten'
        }
        foreach($on in $true,$false){
            $result=Invoke-BridgeMethod ConfigStore SetNormalUse @($cfg,$null,$null,$on,$null)
            $cfg=$result.Config
            Assert-Case ($cfg.ReflectionEnabled -eq $on -and !$cfg.B1ReflectionEnabled) 'Reflection state mismatch'
            Assert-Case (!$cfg.MemoryUserWriteEnabled -and !$cfg.AutonomousMemoryEnabled) 'Memory was re-enabled'
            Assert-Case ($cfg.AuxModel -ceq 'repair-test' -and $cfg.AuxMaxTokens -eq 218 -and !$cfg.TouchEventRepairEnabled -and
                $cfg.ReflectionModel -ceq 'reflection-test') 'DeepSeek profiles changed'
            $before.meta.reflection_enabled=$on
            $after=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
            Assert-Case (($after | ConvertTo-Json -Depth 20 -Compress) -ceq ($before | ConvertTo-Json -Depth 20 -Compress)) 'Another setting changed'
        }
        foreach($on in $true,$false){
            $result=Invoke-BridgeMethod ConfigStore SetNormalUse @($cfg,$null,$null,$null,$on)
            $cfg=$result.Config
            Assert-Case ($cfg.AutonomousMemoryEnabled -eq $on -and !$cfg.ReflectionEnabled -and !$cfg.MemoryUserWriteEnabled) 'Ordinary memory changed another permission'
            $before.memory.autonomous_memory_enabled=$on
            $after=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
            Assert-Case (($after | ConvertTo-Json -Depth 20 -Compress) -ceq ($before | ConvertTo-Json -Depth 20 -Compress)) 'Ordinary memory changed another setting'
        }
    }
    # Exercise provider-specific recommendation in memory without loading credentials.
    foreach ($mode in 'api_key','chatgpt'){
        $cfg=New-BridgeObject BridgeConfig
        $cfg.ModelProvider='openai'
        $cfg.OpenAIAuthMode=$mode
        $tree=[System.Text.Json.Nodes.JsonNode]::Parse('{"openai":{"background":{"enabled":false},"chatgpt":{"background_enabled":false}},"meta":{"reflection_enabled":false}}')
        $null=Invoke-BridgeMethod NormalUseSetup Recommend @($tree,$cfg,[string[]]@('gpt-6.1-terra'))
        foreach($on in $true,$false){
            $null=Invoke-BridgeMethod NormalUseSetup SetReflection @($tree,$on)
            $actual=$tree.ToJsonString() | ConvertFrom-Json
            Assert-Case ($actual.meta.reflection_enabled -eq $on -and !$actual.openai.background.enabled -and
                !$actual.openai.chatgpt.background_enabled) "$mode background switch changed"
        }
    }
    if($ReportPath){
        [ordered]@{assemblyHash=(Get-FileHash $AssemblyPath).Hash;legacy=@('true','false','missing')
            providers=@('deepseek','api_key','chatgpt');result='pass'} |
            ConvertTo-Json | Set-Content -LiteralPath $ReportPath -Encoding utf8
    }
    Write-Output 'PASS reflection toggle, legacy extraction keys, memory permissions and provider settings'
}finally{
    $env:LILITH_BRIDGE_DATA_DIR=$oldRoot
    $actualPath=(Resolve-Path -LiteralPath $root).Path
    if([IO.Path]::GetDirectoryName($actualPath) -ceq $parent -and [IO.Path]::GetFileName($actualPath) -cmatch '^reflection-settings-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $actualPath -Recurse -Force
    }
}
