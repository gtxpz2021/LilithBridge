#requires -Version 7.2
# Local, synthetic archive and manuscript ledger. No provider or game.
param([Parameter(Mandatory)][string] $AssemblyPath, [string] $ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
function New-Reader($row = $null, [switch] $Quiet) {
    $id = if ($row) { $row.EventId } else { '' }
    $text = if ($row) { $row.Text } else { '' }
    $reader = New-BridgeObject DialogueRequest @($config,$id,$null,$text,$null,'dialogue',$false)
    Set-BridgeProperty $reader ReviewStore $memory
    Set-BridgeProperty $reader ReviewDataRoot $root
    Set-BridgeProperty $reader ReviewConfigRoot $root
    Set-BridgeProperty $reader ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
    Set-BridgeProperty $reader EncounterWorkspace $workspace
    if ($Quiet) {
        Set-BridgeProperty $reader IsAutonomousImpulse $true
        Set-BridgeProperty $reader PersonalTime $true
        Set-BridgeProperty $reader IsOrdinaryParticipation $true
    }
    return $reader
}
function Invoke-PageTool($reader, $choice) {
    $parsed = Invoke-BridgeMethod EncounterTextTool TryParse @(($choice | ConvertTo-Json -Compress),$null)
    Assert-Case ($null -ne $parsed) 'Invalid fixture operation'
    $raw = Invoke-BridgeMethod EncounterTextTool Execute @($workspace,$parsed,$reader)
    $raw | ConvertFrom-Json
}
function Read-Linked($reader,$link) {
    $payload = $link.arguments | ConvertTo-Json -Compress
    [object[]]$values = @($payload.PSObject.BaseObject,$reader.PSObject.BaseObject,$null,$null)
    Assert-Case ($parse.Invoke($null,$values)) 'Tool could not parse the offered locator'
    Invoke-BridgeMethod DeepSeekClient ExecuteContinuityRead @($config,$reader,$values[2],$memory,
        $derived,$null,[Threading.CancellationToken]::None)
}
function Add-Shown($row, $request, $message) {
    $null = Invoke-BridgeMethod $memory AddHistory @('assistant',$message,($request + ':0'),'chat',
        $row.EventId,$false,[DateTimeOffset]::UtcNow,$true)
}
$root = Join-Path ([IO.Path]::GetFullPath($ScratchRoot,$PWD.Path)) ('ed-' + [guid]::NewGuid().ToString('N').Substring(0,10))
$null = New-Item -ItemType Directory -Path $root
$prior = $env:LILITH_BRIDGE_DATA_DIR
try {
    $env:LILITH_BRIDGE_DATA_DIR = $root
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'Not isolated'
    $config = New-BridgeObject BridgeConfig
    $config.DataDirectory = $root
    $config.SemanticRecallEnabled = $false
    $config.EmbodiedRoomEnabled = $false
    $config.EmbodiedCodeEnabled = $false
    $config.ReviewContextSlimSchema = $true
    $config.PreviousSessionOnDemandEnabled = $true
    $config.ProactiveScopedReadEnabled = $true
    $config.ReviewMaxRecords = 8
    $null = Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
    $null = Invoke-BridgeMethod ConfigStore Publish @($config)
    $parse = $assembly.GetType('LilithBridge.DeepSeekClient').GetMethods($members) |
        Where-Object { $_.Name -eq 'ParseReviewArguments' -and $_.GetParameters().Count -eq 4 }
    $derived = [Array]::CreateInstance($assembly.GetType('LilithBridge.MethodSource'),0)
    $memory = New-ReadingStore
    $workspace = New-BridgeObject SealedEncounterWorkspace @($root)
    $title = '灯塔'
    $start = New-ReadingInput '我画帆，你写两句。' None
    $writer = New-Reader $start
    $first = Invoke-PageTool $writer @{action='write_draft';target=$title;content='船要靠岸。'}
    Assert-Case ($first.status -ceq 'saved') 'First edition failed'
    $sent = Invoke-PageTool $writer @{action='share_draft';target=$title;revision=1}
    Assert-Case ($sent.status -ceq 'shared') 'Share failed'
    Add-Shown $start $writer.Id '先放第一句。'
    Add-Shown $start ([guid]::NewGuid().ToString('N')) '别的请求，不应并入。'
    $null = New-ReadingExchange '买两个桃子。' None '我想吃水蜜桃。'
    $view = New-BridgeObject SharedManuscriptView @($workspace,$memory)
    $null = Invoke-BridgeMethod $view BuildPage
    Assert-Case (Invoke-BridgeMethod $view Displayed) 'No opening receipt'
    $ref = Get-BridgeProperty (Invoke-BridgeMethod $view PointAt @(0,0)) PageReference
    $comment = Invoke-BridgeMethod $memory AddPageSubmission @('加上一盏灯。',$ref,$false)
    $reviser = New-Reader $comment
    $second = Invoke-PageTool $reviser @{action='write_draft';target=$title;content='船要靠岸，灯还亮着。'}
    Assert-Case ($second.revision -eq 2) 'Second edition failed'
    Add-Shown $comment $reviser.Id '加在末尾了。'
    $gesture = Invoke-BridgeMethod $memory AddPageSubmission @('[指了指稿页]',$ref,$true)
    $null = New-ReadingExchange '晚饭吃什么？' None '一碗米饭。'
    $memory = New-ReadingStore
    $workspace = New-BridgeObject SealedEncounterWorkspace @($root)
    $reader = New-Reader -Quiet
    Assert-Case (Get-BridgeProperty $reader CanReviewEdition) 'Scoped quiet reader unavailable'
    $page = Invoke-PageTool $reader @{action='read_draft';target=$title;revision=1}
    $info = $page | ConvertTo-Json -Depth 8
    Assert-Case (!$info.Contains($start.Text) -and !$info.Contains($comment.Text) -and $info.Contains('#edition-')) 'Automatic disclosure or missing locator'
    $outcome = Read-Linked $reader $page.conversation
    $answer = $outcome.Json | ConvertFrom-Json
    Assert-Case ($answer.status -ceq 'ok') 'First read failed'
    $actual = $answer.messages.text -join '|'
    Assert-Case ($actual -ceq '我画帆，你写两句。|先放第一句。|加上一盏灯。|加在末尾了。|[指了指稿页]') "Unexpected linked exchanges $actual"
    Assert-Case ($answer.messages[-1].relation_to_edition.Contains('没有另说话')) 'Gesture treated as spoken words'
    Assert-Case (!$outcome.Json.Contains($start.EventId) -and !$outcome.Json.Contains($writer.Id)) 'Raw locator escaped'
    Assert-Case (Invoke-BridgeMethod $outcome.SourceSnapshot IsPermitted) 'Fresh permission failed'
    $stranger = New-Reader -Quiet
    Assert-Case (((Read-Linked $stranger $page.conversation).Json | ConvertFrom-Json).status -cne 'ok') 'Stale request could use locator'
    $chosen = New-BridgeObject PrivateLineDependency @('encounter_draft',$ref.Edition,$ref.Digest)
    $deps = [Array]::CreateInstance($chosen.GetType(),1)
    $deps.SetValue($chosen.PSObject.BaseObject,0)
    $line = New-BridgeObject 'SessionState+PrivateLine' @('翻一翻。',[DateTimeOffset]::UtcNow,'quiet','')
    Set-BridgeProperty $line Dependencies $deps
    Set-BridgeProperty $line ChosenDraft $chosen
    $slot = New-BridgeObject 'SessionState+LineSlot' @($line)
    Set-BridgeProperty $stranger LineAtStart $slot
    Set-BridgeProperty $stranger PrivateLinePermission ([Func[bool]]{ $true })
    $kept = Invoke-PageTool $stranger @{action='read_kept'}
    Assert-Case ($kept.action -ceq 'read_kept' -and $kept.revision -eq 1) 'Lost kept edition'
    $config.ReviewMaxRecords = 2
    $limited = (Read-Linked $stranger $kept.conversation).Json | ConvertFrom-Json
    Assert-Case ($limited.omitted_by_limit -and $limited.messages.Count -eq 2) 'Record limit ignored'
    $more = (Read-Linked $stranger $limited.next).Json | ConvertFrom-Json
    Assert-Case ($more.messages.text -contains $gesture.Text -and $more.messages.text -contains $comment.Text) 'Could not reach linked later input'
    $config.ReviewMaxRecords = 8
    $config.ReviewContextSlimSchema = $false
    $next = New-Reader (New-ReadingInput '接着看吧。' None)
    $private = Invoke-PageTool $next @{action='read_draft';target=$title;revision=2}
    Assert-Case ($private.conversation.arguments.mode -ceq 'read' -and !$private.shared_at) 'Unexpected sharing or wrong schema'
    $secondRead = Read-Linked $next $private.conversation
    $texts = ($secondRead.Json | ConvertFrom-Json).messages.text -join '|'
    Assert-Case ($texts -ceq '加上一盏灯。|加在末尾了。') 'Mixed editions'
    $config.ProactiveScopedReadEnabled = $false
    Assert-Case (!(Invoke-BridgeMethod $outcome.SourceSnapshot IsPermitted)) 'Revoked quiet access remained available'
    $config.ProactiveScopedReadEnabled = $true
    Assert-Case (Invoke-BridgeMethod $outcome.SourceSnapshot IsPermitted) 'Quiet access did not return'
    $null = Invoke-BridgeMethod $workspace WriteDraft @('无来处','孤页。',$null,'dialogue',$null)
    $unbound = Invoke-PageTool $next @{action='read_draft';target='无来处';revision=1}
    Assert-Case (!(($unbound | ConvertTo-Json -Depth 8).Contains('#edition-'))) 'Guessed origin for an older page'
    $null = Invoke-PageTool $next @{action='share_draft';target='无来处';revision=1}
    $legacyView = New-BridgeObject SharedManuscriptView @($workspace,$memory)
    $null = Invoke-BridgeMethod $legacyView BuildPage
    Assert-Case (Invoke-BridgeMethod $legacyView Displayed) 'Legacy opening failed'
    $legacyRef = Get-BridgeProperty (Invoke-BridgeMethod $legacyView PointAt @(0,0)) PageReference
    $legacy = Invoke-PageTool $next @{action='read_draft';target='无来处';revision=1}
    Assert-Case (((Read-Linked $next $legacy.conversation).Json | ConvertFrom-Json).status -cne 'ok') 'An opening alone invented a dialogue'
    $legacyInput = Invoke-BridgeMethod $memory AddPageSubmission @('我记得这张纸。',$legacyRef,$false)
    Assert-Case (((Read-Linked $next $legacy.conversation).Json | ConvertFrom-Json).status -cne 'ok') 'Late arrival entered old read'
    $legacy = Invoke-PageTool $next @{action='read_draft';target='无来处';revision=1}
    $oldRead = Read-Linked $next $legacy.conversation
    $rows = ($oldRead.Json | ConvertFrom-Json).messages
    Assert-Case ($rows.Count -eq 1 -and $rows[0].text -ceq $legacyInput.Text) 'Legacy page found unrelated input'
    Set-ReadingArchive $legacyInput 'unreadable'
    Assert-Case (!(Invoke-BridgeMethod $oldRead.SourceSnapshot IsPermitted)) 'Removed exchange passed recheck'
    $restrict = New-ReadingInput "限制提及：$title" None
    Assert-Case ((Invoke-BridgeMethod $memory TryApplyUserMemoryCommand @($restrict)).Succeeded) 'Boundary not installed'
    Assert-Case (!(Invoke-BridgeMethod $outcome.SourceSnapshot IsPermitted)) 'Withheld page passed recheck'
    Assert-Case (!(Invoke-BridgeMethod $secondRead.SourceSnapshot IsPermitted)) 'Withheld private page passed recheck'
    $old = '桥上的灯，一盏盏亮了。'
    $framed = Invoke-BridgeMethod EditionChanges Compare @(1,$old,3,("河湾明信片`n桥："+$old+"`n天：还有一点蓝。"))
    Assert-Case ($framed.Contains('原文完整保留') -and $framed.Contains('桥：') -and $framed.Contains('天：') -and !$framed.Contains('删去')) 'Intact passage was described as removed'
    $edited = Invoke-BridgeMethod EditionChanges Compare @(1,$old,3,"河湾明信片`n桥：桥上的灯灭了。`n天：还有一点蓝。")
    Assert-Case (!$edited.Contains('原文完整保留') -and $edited.Contains('桥上的灯灭了')) 'Altered text was described as intact'
    Write-Output "PASS edition conversation $root"
} finally { $env:LILITH_BRIDGE_DATA_DIR = $prior }
