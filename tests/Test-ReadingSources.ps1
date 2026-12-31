#requires -Version 7.2
# Run each assembly in a fresh pwsh process. Synthetic data only. Uses production
# selection, parsing, commit and trail reads. No transport, model, game or UI.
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

function Test-ReadingTrail {
    $request = New-BridgeObject DialogueRequest @($config,'current',$null,'从前那页笔记的来由呢？',$null,'dialogue',$true)
    Set-BridgeProperty $request ReviewStore $memory
    Set-BridgeProperty $request ReviewDataRoot $root
    Set-BridgeProperty $request ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    $trail = Invoke-BridgeMethod $memory ReadThoughtTrail @($request,$noteText,'当时呢？')
    Assert-Case ($null -ne $trail) 'Missing retained page'
    $json = Get-BridgeProperty $trail Json
    $lines = ($json | ConvertFrom-Json).按当时先后
    $origin = if ($Baseline) { '后台只重读了两次提交的文字' } else { '后台重读了两次提交的记录' }
    Assert-Case ($json.Contains($origin) -and $json.Contains($noteText)) 'Trail misidentifies the reading'
    foreach ($item in @(@($early,$oldKind),@($late,$newKind))) {
        $row = @($lines | Where-Object { $_.EndsWith('　' + $item[0],[StringComparison]::Ordinal) })
        Assert-Case ($row.Count -eq 1) 'Missing or duplicate original source in the trail'
        $source = ($row[0].Split('　')[1] -split ' · 前句 ')[0]
        Assert-Case ($source -ceq ('当时 · ' + $labels[$item[1]])) "Trail mismatch $source"
    }
    Assert-Case ($row[0] -match '前句 (#prev-[a-f0-9]+)') 'Missing recent bookmark'
    $bookmark = $Matches[1]
    # Simulate receipt registration by the review tool. No language model chooses a read.
    Set-BridgeProperty $request SuppliedTrail $trail
    $before = Invoke-BridgeMethod $memory ReadBeforeTrailInput @($request,$bookmark)
    Assert-Case ($null -ne $before) 'Blocked a readable previous bubble'
    $pair = Get-BridgeProperty $before Json | ConvertFrom-Json
    Assert-Case ($pair.紧邻在前的气泡.文字 -ceq '你还想说什么？' -and
        $pair.当次提交.来源 -ceq $labels[$newKind] -and $pair.当次提交.文字 -ceq $late) 'Previous bubble linked to wrong event'
    $result.trail = $pair.当次提交.来源
    if ($name -eq 'main') {
        $use = [Func[bool]]{ $true }
        Assert-Case (Invoke-BridgeMethod $memory TryUseThoughtTrail @($before,'',$config,$use)) 'Valid receipt denied'
        Set-ReadingBoundary '更正原话：“我想你了”→“其实是歌词。”' 'source_corrected'
        Assert-Case (!(Invoke-BridgeMethod $memory TryUseThoughtTrail @($before,'',$config,$use))) 'Stale receipt after correction'
        $fresh = Invoke-BridgeMethod $memory ReadThoughtTrail @($request,$noteText,'再看一次。')
        $current = (Get-BridgeProperty $fresh Json | ConvertFrom-Json).按当时先后
        $corrected = @($current | Where-Object { $_.EndsWith('　' + $late) })
        Assert-Case ($corrected.Count -eq 1 -and $corrected[0] -match '前句 (#prev-[a-f0-9]+)') 'Correction lost backlink'
        Set-BridgeProperty $request SuppliedTrail $fresh
        $update = Invoke-BridgeMethod $memory ReadBeforeTrailInput @($request,$Matches[1])
        $now = Get-BridgeProperty $update Json | ConvertFrom-Json
        Assert-Case ($now.当次提交.后来 -ceq '有过更正' -and $now.当次提交.文字 -ceq $late -and
            $now.当次提交.来源 -ceq $labels[$newKind]) 'Correction rewrote original wording or source'
        $result.correction = $now.当次提交.后来
    }
}

function Test-PairedLater {
    $read = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('ReadPairedChoice',$members)
    function Check-Choice([string]$json, [bool]$accept, [string]$line='', [string]$when='',
        [bool]$personal=$true, [bool]$topics=$true) {
        [object[]] $a = @($json.PSObject.BaseObject,$material.PSObject.BaseObject,$personal,$topics,$null,$null,$null)
        Assert-Case ($read.Invoke($null,$a) -eq $accept) "Unexpected paired response handling: $json"
        if (!$accept) { return }
        Assert-Case ([string]$a[5] -ceq $line -and [string]$a[6] -ceq $when) 'Wrong private destination'
        if (($json | ConvertFrom-Json).b1) {
            Assert-Case (((Get-BridgeProperty $a[4] Sources) -join '|') -ceq ($rows.source_ref -join '|')) 'Changed pair'
        } else { Assert-Case ($null -eq $a[4]) 'Surreptitious judgment' }
    }
    Assert-Case (!$config.PairedReadingForLater) 'Should be opt-in'
    Check-Choice '{"b1":null}' $true
    Check-Choice '{"b1":"暂不下结论。"}' $true
    Check-Choice '{"b1":null,"for_later":"保留疑问。"}' $true '保留疑问。'
    Check-Choice '{"b1":"雾散了。","for_later":{"when":"又遇到大雾","text":"看看桥。"}}' $true '看看桥。' '又遇到大雾'
    Check-Choice '{"b1":null,"for_later":{"when":"next_exchange","text":"看看桥。"}}' $true '看看桥。' 'next_exchange' -topics $false
    Check-Choice '{"b1":null,"for_later":{"when":"又遇到大雾","text":"看看桥。"}}' $false -topics $false
    Check-Choice '{"b1":null,"for_later":"保留疑问。"}' $false -personal $false
    Check-Choice '{"b1":null,"for_later":"甲","for_later":"乙"}' $false
    Check-Choice '{"b1":null,"for_later":{"when":"next_exchange","text":"甲","source":"旧记录"}}' $false
    Check-Choice '{"b1":null,"optional_paper":"甲"}' $false
    Check-Choice ('{"b1":null,"for_later":"' + ('啊' * 241) + '"}') $false
}

function Invoke-ReadingCase([string] $name, [string] $oldKind='None', [string] $newKind='Clicked',
    [string] $early='我想你了，今天下雨', [string] $late='我想你了') {
    $result = [ordered]@{name=$name; old=$oldKind; recent=$newKind; branch=''; outcome=''}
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
    # Two fixture notes share an origin so automatic selection can choose
    # the earlier event. Only the newest exchange is in the supplied window.
    $memory = New-ReadingStore
    $old = New-ReadingExchange $early $oldKind '这可能得等过几天再看。'
    $seed = Save-ReadingSeed $old ('旧解释，' + $early + '。')
    $memory = New-ReadingStore
    $middle = New-ReadingExchange '那件事我们上次是怎么说的？' 'None' '你还想说什么？'
    $null = Save-ReadingSeed $middle '我还不清楚那天的情形。' $seed
    $latest = New-ReadingExchange $late $newKind '是今天吗？'
    if ($name -eq 'deny_old') { Set-ReadingBoundary '限制提及：今天下雨' }
    if ($name -eq 'deny_recent') { Set-ReadingBoundary '限制提及：那座灯塔' }
    if ($name -eq 'missing_old') { Set-ReadingArchive $old[0] 'unreadable' }
    if ($name -eq 'correction') { Set-ReadingBoundary $late 'source_corrected' }
    $prep = Invoke-BridgeMethod $memory PrepareReflection @($latest,1L)
    Assert-Case ($null -ne $prep) 'Preparation failed'
    $step = Invoke-BridgeMethod $memory SelectB1Reflection @($config,$prep,'')
    try {
        if ($name -in 'deny_recent','over_limit') {
            Assert-Case ($null -eq $step) "$name unexpectedly produced a packet"
            $result.branch='unavailable'
            $result.outcome='no_selection'
            return $result
        }
        Assert-Case ($null -ne $step) "Selection failed $name"
        $material = Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($step)
        $page = $material | ConvertFrom-Json
        # Stable comparison across independent runs. Preserve source positions and
        # every other field including wording, roles and ordinary reading labels.
        $stable = $material -creplace '"at":"[^"]+"','"at":"<time>"' -creplace 'm[a-f0-9]{8}-([0-9]+)','ref-$1'
        if ($name -eq 'main') { $result.example = $stable | ConvertFrom-Json }
        $paired = Get-BridgeProperty $step OriginalWordsOnly
        if ($paired) {
            $stable = $stable -creplace ',"speaker_label":"[^"]+"',''
        }
        $result.bodySHA256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($stable)))
        $result.branch = if ($paired) { 'pair' } else { 'ordinary' }
        if ($name -in 'same','missing_old','deny_old','unrelated') {
            Assert-Case (!$paired) "$name incorrectly paired"
            if ($name -in 'missing_old','deny_old') {
                Assert-Case (!$material.Contains($early) -and !$material.Contains('旧解释')) 'Unreadable prior leaked'
            }
            if ($name -eq 'same') {
                Assert-Case ($page.prior_source_anchor.speaker_label -ceq '玩家' -and
                    $page.recent_utterances[0].speaker_label -ceq $labels[$newKind] -and
                    $page.recent_utterances[1].speaker_label -ceq '莉莉丝') 'Ordinary reading changed'
            }
            $result.outcome='ordinary'
            return $result
        }
        Assert-Case ($paired -and $material.StartsWith('{"work_kind":"experience_anchored_b1_retrospective","original_words_only":true,')) "No pair for $name"
        Assert-Case ($page.recent_utterances.Count -eq 1 -and $page.PSObject.Properties.Name.Count -eq 4) 'Unexpected material'
        $rows = @($page.prior_source_anchor,$page.recent_utterances[0])
        $fallback = $name -eq 'close_limit'
        $result.labels = @()
        Assert-Case ($material.Length -le 8000) 'Reading exceeded B1MaterialLimit'
        if ($name -in 'close_limit','within_limit') {
            $result.chars=$material.Length
            if ($fallback) { Assert-Case ($material.Length -gt 7948) 'Fixture was not close enough to 8000' }
        }
        for ($i=0; $i -lt 2; $i++) {
            $row = $rows[$i]
            $expected = $labels[@($oldKind,$newKind)[$i]]
            $text = @($early,$late)[$i]
            $turn = @($old[0],$latest[0])[$i]
            Assert-Case ([DateTimeOffset]$row.at -eq $turn.Timestamp) "Wrong timestamp in row $i of $name"
            $keys = @($row.PSObject.Properties.Name | Sort-Object) -join ','
            $expectedKeys = if ($Baseline -or $fallback) { 'at,source_ref,speaker,text' } else { 'at,source_ref,speaker,speaker_label,text' }
            Assert-Case ($keys -ceq $expectedKeys -and $row.text -ceq $text -and $row.speaker -ceq 'user') "Wrong fields or text in row $i of $name"
            if (!$Baseline -and !$fallback) {
                Assert-Case ($row.speaker_label -ceq $expected) "Wrong label in row $i of $name"
                $result.labels += $row.speaker_label
            }
        }
        Assert-Case ($rows[0].source_ref -and $rows[1].source_ref -and $rows[0].source_ref -cne $rows[1].source_ref) 'Missing or duplicate references'
        Assert-Case (!$material.Contains('旧解释') -and !$material.Contains('你还想说什么？') -and !$material.Contains('是今天吗？')) 'Unexpected context'
        $result.labelChars = $material.Length - ($material -creplace ',"speaker_label":"[^"]+"','').Length
        Assert-Case (Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step)) 'Pair not qualified'
        $cursor = New-BridgeObject ReflectionWindowCursor
        Assert-Case (Invoke-BridgeMethod $memory BeginB1ReflectionWork @($prep,$step,$cursor)) 'Work did not start'
        $work = Get-BridgeProperty (Invoke-BridgeMethod $memory ReadB1ReflectionJournal) Work
        Assert-Case ((Get-BridgeProperty $work EarlierPlayer) -ceq $old[0].EventId -and
            (Get-BridgeProperty $work LaterPlayer) -ceq $latest[0].EventId) 'Pair conflated two submissions'
        $parser = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethod('ReadOriginalWords',$members)
        $noteText = '旧笔记中两段话的来由还不清楚。'
        $raw = if ($name -eq 'null') { '{"b1":null}' } else { @{b1=$noteText} | ConvertTo-Json -Compress }
        [object[]] $fields = @($raw.PSObject.BaseObject,$material.PSObject.BaseObject,$null)
        Assert-Case ($parser.Invoke($null,$fields)) 'Pair response parser rejected fixture'
        $choice = $fields[2]
        if (!$Baseline -and $name -eq 'main') { Test-PairedLater }
        if ($name -eq 'null') { Assert-Case ($null -eq $choice) 'Silence produced a note' }
        else {
            $scope = if ($Baseline) { '再读这两回原话时的想法' } else { '再读这两次提交记录时的想法' }
            Assert-Case ((Get-BridgeProperty $choice Scope) -ceq $scope) 'Wrong scope'
            Assert-Case (((Get-BridgeProperty $choice Sources) -join '|') -ceq ($rows.source_ref -join '|')) 'Wrong retained source references'
        }
        if ($name -in 'revoke','correction_after','unreadable_after','changed_source') {
            if (!$Baseline) {
                $captured = Invoke-BridgeMethod $memory CapturePaperSourcesForB1 @($step)
                $proof = Invoke-BridgeMethod $memory ToPersistedPaperSourceProof @($captured)
                $cue = Get-BridgeProperty $proof B1Refs
                Assert-Case ((Get-BridgeProperty $cue Kind) -ceq 'paired_reading_cue') 'Lost permission-only anchor'
                $ok = Invoke-BridgeMethod $memory CheckReflectionIdea @($proof)
                Assert-Case ((Get-BridgeProperty $ok Validity) -eq 'Valid') 'Initial permission missing'
            }
            switch ($name) {
                'revoke' { Set-ReadingBoundary '限制提及：今天下雨' }
                'correction_after' { Set-ReadingBoundary '更正原话：“我想你了，今天下雨”→“今天没有下雨。”' 'source_corrected' }
                'unreadable_after' { Set-ReadingArchive $old[0] 'unreadable' }
                # Both direct and unrecorded have a null legacy InputSource.
                'changed_source' { Set-ReadingArchive $old[0] '' }
            }
            if (!$Baseline) {
                $policy = Invoke-BridgeMethod $memory BeginMentionRequest @('',$false)
                try {
                    $now = Invoke-BridgeMethod $memory CheckReflectionIdea @($proof)
                    Assert-Case ((Get-BridgeProperty $now Validity) -ne 'Valid') "$name still supplied the private line"
                } finally { $policy.Dispose() }
            }
            Assert-Case (!(Invoke-BridgeMethod $memory B1ReflectionSourceCurrent @($step))) "$name did not stop use"
            Assert-Case ($null -eq (Invoke-BridgeMethod $memory RecaptureB1Reflection @($config,$prep,$work))) "$name allowed recapture"
            Assert-Case (Invoke-BridgeMethod $step Accept @($choice,'accepted',$false,[guid]::NewGuid().ToString('N'),1)) 'Response staging failed'
            $saved = Invoke-BridgeMethod $memory CommitB1Reconsideration @($step)
            Assert-Case (!(Get-BridgeProperty $saved Saved) -and (Get-BridgeProperty $saved Outcome) -ceq 'source_permission_or_version_changed') "$name failed to block a stale save"
            if (!$Baseline -and $name -eq 'revoke') {
                # A standing limit survives a fresh store and a neutral turn.
                # Removing the actual submission is a distinct, permanent loss.
                $memory = New-ReadingStore
                $policy = Invoke-BridgeMethod $memory BeginMentionRequest @('我坐会儿。',$true)
                try {
                    $later = Invoke-BridgeMethod $memory CheckReflectionIdea @($proof)
                    Assert-Case ((Get-BridgeProperty $later Validity) -ne 'Valid') 'Standing limit lost on return'
                } finally { $policy.Dispose() }
                Set-ReadingBoundary ('删除记忆：' + $early)
                $gone = Invoke-BridgeMethod $memory CheckReflectionIdea @($proof)
                Assert-Case ((Get-BridgeProperty $gone Validity) -eq 'PermanentlyInvalidated') 'Deleted source could still return'
            }
            $result.outcome = Get-BridgeProperty $saved Outcome
            return $result
        }
        # Parsed synthetic output stands in for the transport receipt.
        $op = Get-BridgeProperty $work OperationId
        if (!$Baseline -and $name -eq 'null') {
            $raw = '{"b1":null,"for_later":{"when":"next_exchange","text":"真的起雾了吗？"}}'
        }
        $mock = New-BridgeObject B1ReflectionAccepted @($op,[guid]::NewGuid().ToString('N'),1,'accepted',$raw,$choice,$true,(Get-BridgeProperty $work ControlGeneration),'',$false,$null)
        if (!$Baseline -and $name -eq 'null') {
            Set-BridgeProperty $mock ForLater '真的起雾了吗？'
            Set-BridgeProperty $mock OnOccasion 'next_exchange'
        }
        Assert-Case (Invoke-BridgeMethod $memory SaveB1ReflectionAccepted @($op,$mock)) 'Receipt save failed'
        $work = Get-BridgeProperty (Invoke-BridgeMethod $memory ReadB1ReflectionJournal) Work
        if (!$Baseline -and $name -eq 'null') {
            $receipt = Get-BridgeProperty $work Accepted
            Assert-Case ((Get-BridgeProperty $receipt ForLater) -ceq '真的起雾了吗？' -and
                (Get-BridgeProperty $receipt OnOccasion) -ceq 'next_exchange') 'Receipt lost the private choice'
        }
        $fresh = Invoke-BridgeMethod $memory RecaptureB1Reflection @($config,$prep,$work)
        Assert-Case ($null -ne $fresh) 'Recovery failed'
        try {
            Assert-Case ((Invoke-BridgeMethod MemoryStore B1ReflectionMaterial @($fresh)) -ceq $material) 'Material changed during recovery'
            $saved = Invoke-BridgeMethod $memory ApplyB1ReflectionAccepted @($fresh,$work,$prep)
            $result.outcome = Get-BridgeProperty $saved Outcome
            $expected = if ($name -eq 'null') { 'no_retention' } else { 'retained' }
            Assert-Case ((Get-BridgeProperty $saved Saved) -and $result.outcome -ceq $expected) "Commit failed $name"
            Assert-Case (Invoke-BridgeMethod $memory EndB1ReflectionWork @($op,$result.outcome)) 'Work did not close'
        } finally { $fresh.Dispose() }
        if ($name -notin 'null','close_limit','within_limit') {
            $memory = New-ReadingStore
            Test-ReadingTrail
        }
        return $result
    } finally {
        if ($step) { $step.Dispose() }
        if ($prep) { $prep.Dispose() }
    }
}
$base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path))
$run = Join-Path $base ('reading-source-' + [guid]::NewGuid().ToString('N'))
$oldRoot = $env:LILITH_BRIDGE_DATA_DIR
$null = New-Item -ItemType Directory -Path $run
try {
    $env:LILITH_BRIDGE_DATA_DIR = $run
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $labels = @{
        None='玩家直接提交（未点选）'; Clicked='玩家点选了莉莉丝给出的选项'
        TableFlipped='玩家收起选项后另行输入'; Unknown='玩家（输入方式未记录）'
        Attachment='玩家只递来附件，文字标记由程序代记'
        Page='玩家只指了你递来的稿页，文字标记由程序代记'
        File='玩家只指了你交出的文件，文字标记由程序代记'
    }
    $prompt = $assembly.GetType('LilithBridge.MemoryStore').GetField('AnotherReadingPrompt',$members).GetRawConstantValue()
    $intro = if ($Baseline) { '对方是这样跟你说的' } else { '这里有两次提交的记录。中间发生过的事未必在这里。' }
    Assert-Case ($prompt.Contains($intro) -and $prompt.Contains('{"b1":null}')) 'Prompt mismatch'
    $cases = @(
        Invoke-ReadingCase main
        Invoke-ReadingCase direct None None
        Invoke-ReadingCase flipped None TableFlipped
        Invoke-ReadingCase unknown None Unknown
        Invoke-ReadingCase old_clicked Clicked None
        Invoke-ReadingCase same None Clicked '我想你了' '我想你了'
        Invoke-ReadingCase attachment None Attachment '我想你了，发了张图' '[递过来一张图：我想你了.png]'
        Invoke-ReadingCase page None Page '指了指稿页的哪一页？' '[指了指稿页]'
        Invoke-ReadingCase file None File '指了指工作台里收到的文件？' '[指了指工作台里收到的文件]'
        Invoke-ReadingCase old_unknown Unknown Clicked
        Invoke-ReadingCase old_flipped TableFlipped Unknown
        Invoke-ReadingCase typed_marker None None '指了指稿页的哪一页？' '[指了指稿页]'
        Invoke-ReadingCase old_gesture Page None '[指了指稿页]' '指了指稿页的哪一页？'
        Invoke-ReadingCase unrelated None Clicked '我想你了，今天下雨' '山坡那边开了一朵花。'
        Invoke-ReadingCase null
        Invoke-ReadingCase deny_old
        Invoke-ReadingCase deny_recent None Clicked '我想你了，今天下雨' '我想你了，那座灯塔'
        Invoke-ReadingCase missing_old
        Invoke-ReadingCase correction Clicked None '我想你了，今天下雨' '更正原话：“我想你了，今天下雨”→“今天没有下雨。”'
        Invoke-ReadingCase revoke
        Invoke-ReadingCase correction_after
        Invoke-ReadingCase unreadable_after
        Invoke-ReadingCase changed_source
        $first = '我想你了，今天下雨。'
        $second = '我想你了，今天下雨，后来天晴。'
        Invoke-ReadingCase within_limit None None $first ($second + ('。' * 7550))
        Invoke-ReadingCase close_limit None None $first ($second + ('。' * 7630))
        Invoke-ReadingCase over_limit None None $first ($second + ('。' * 7730))
    )
    Assert-Case ($cases.Count -eq 26 -and @($cases.name | Sort-Object -Unique).Count -eq 26) 'Missing or duplicate results'
    $report = [ordered]@{
        sha256=(Get-FileHash -LiteralPath $AssemblyPath).Hash
        baseline=$Baseline.IsPresent
        prompt=$prompt
        count=$cases.Count
        results=$cases
    }
    if ($ReportPath) { $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
    Write-Output "PASS $($cases.Count) reading-source cases"
} finally {
    $env:LILITH_BRIDGE_DATA_DIR = $oldRoot
    if ([IO.Path]::GetDirectoryName($run) -eq $base -and
        [IO.Path]::GetFileName($run) -match '^reading-source-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
