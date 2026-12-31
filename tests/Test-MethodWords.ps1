#requires -Version 7.2
# Search saved methods without opening arguments or executing the saved code.
param([Parameter(Mandatory)][string]$AssemblyPath, [string]$ScratchRoot=[IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$base=[IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $ScratchRoot).Path)
$root=Join-Path $base ('catalogue-'+[guid]::NewGuid().ToString('N').Substring(0,12))
$null=New-Item -ItemType Directory -Path $root
function Save-TestMethod([string]$name,[string]$note,[string]$code,[string]$digest) {
    $sources=[array]::CreateInstance($assembly.GetType('LilithBridge.CellSource'),0)
    $recipe=New-BridgeObject CellOrigin @($code,$note,$sources,$digest,('a'*64),'text',[DateTimeOffset]::UtcNow,$false)
    $null=Invoke-BridgeMethod $desk Save @($name,$recipe)
}
function Read-TestCatalog([string]$query,[int]$offset=0) {
    Invoke-BridgeMethod $desk Catalogue @($query,$offset,[Threading.CancellationToken]::None,$null)
}
try {
    $blocked=''
    $allowed=[Func[string,bool]]{param($words) !$blocked -or !$words.Contains($blocked)}
    $desk=New-BridgeObject CellFiles @($root,$allowed)
    Save-TestMethod '小事存根票号' '' 'return args.text; // hidden-source' ('c'*64)
    Save-TestMethod '小事存根老版' '给票根排版' 'return "旧版";' ''
    Save-TestMethod '墙上的星星' '剪纸' 'return "星星";' ''
    $page=Read-TestCatalog '存根 票根 txt'
    $found=Get-BridgeProperty $page by_words
    Assert-Case ($page.commands.Count -eq 0 -and $page.methods.Count -eq 0) 'Word hits mislabeled as literal'
    Assert-Case ($found.Count -eq 2 -and $found[0].command -ceq '小事存根老版' -and
        $found[1].command -ceq '小事存根票号' -and $found[1].had_args -and
        ($found[0].matched -join '/') -ceq '存根/票根') 'Missing title or usage clue'
    $json=Invoke-BridgeMethod ReviewContext Serialize @($page)
    Assert-Case (!$json.Contains('hidden-source') -and !$json.Contains('c'*64)) 'Program or arguments exposed'
    $literal=Read-TestCatalog '小事存根'
    Assert-Case ($literal.commands.Count -eq 2 -and !(Get-BridgeProperty $literal by_words)) 'Single-term behavior changed'
    Assert-Case (!(Get-BridgeProperty (Read-TestCatalog '存根 票根 txt' 3) by_words)) 'Reached outside current window'
    $blocked='hidden-source'
    $fresh=@(Get-BridgeProperty (Read-TestCatalog '存根 票根 txt') by_words)
    Assert-Case ($fresh.Count -eq 1 -and $fresh[0].command -ceq '小事存根老版') 'Restricted source surfaced'
    $parse=$assembly.GetType('LilithBridge.LilithCode').GetMethod('Parse',$members)
    foreach ($bad in '{"action":"read","query":"小事存根票号","source":true}',
                     '{"action":"read","query":"out/存根.txt"}',
                     '{"action":"read","command":"存根","query":"内容","source":true}',
                     '{"action":"run","command":"keep","result_ref":"#r1","output":"存根.txt"}',
                     '{"action":"run","imports":["存根"]}') {
        [object[]]$arguments=@($bad,$null)
        Assert-Case ($null -eq $parse.Invoke($null,$arguments)) 'Invalid call executed'
        $receipt=Invoke-BridgeMethod LilithCode Refusal @($arguments[1]) | ConvertFrom-Json
        Assert-Case ($receipt.status -eq 'not_executed' -and $receipt.hint.Contains('command') -and
            $receipt.reason -in 'bad_arguments','provide_code_or_command') 'Missing read or run guidance'
    }
    foreach ($ok in '{"action":"read","command":"小事存根票号","source":true}',
                    '{"action":"read","command":"out/存根.txt","query":"事由"}',
                    '{"action":"keep","result_ref":"#r1","output":"存根.txt"}',
                    '{"action":"run","command":"存根","args":{"text":"车铃"}}') {
        Assert-Case ($null -ne $parse.Invoke($null,@($ok,$null))) 'Valid usage blocked'
    }
    Write-Output 'PASS saved methods: name, note, scope, restrictions, failed and corrected calls'
} finally {
    $full=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($full) -ceq $base -and [IO.Path]::GetFileName($full) -cmatch '^catalogue-[a-f0-9]{12}$') {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}
