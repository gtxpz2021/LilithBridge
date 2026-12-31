#requires -Version 7.2
# Pure comparison on a proposed text result. No live store, model or game.
param([Parameter(Mandatory)][string]$AssemblyPath)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$method=$assembly.GetType('LilithBridge.CellRowOrder',$true).GetMethod('Compare',[Reflection.BindingFlags]'NonPublic,Static')
function Test-ProposedRows([string]$Case,[string]$Words,[string]$Rows,[string]$Expected=''){
    $note=$method.Invoke($null,@($Words,$Rows))
    if($Expected){
        if(!$note -or !$note.Contains($Expected)){throw "Missing comparison for $Case"}
    } elseif ($null -ne $note) {throw "Unexpected comparison for $Case"}
    "PASS $Case"
}
$names='东馆、南厅、西楼'
Test-ProposedRows 'column and prose' "地点，${names}这三处。" "表`n09 东馆 一`n10 西楼 二`n11 南厅 三" $names
Test-ProposedRows 'tab and CRLF' $names "南厅`tA`r`n东馆`tB`r`n西楼`tC" $names
Test-ProposedRows 'pipe' 'Aster, Birch, Pine' "|Birch|8|`n|Aster|4|`n|Pine|6|" 'Aster、Birch、Pine'
Test-ProposedRows 'uniform suffix' $names "西楼站 甲`n东馆站 乙`n南厅站 丙" $names
Test-ProposedRows 'different suffix' $names "西楼站 甲`n东馆站 乙`n南厅口 丙"
Test-ProposedRows 'ambiguous suffix' $names "西楼站 甲`n东馆站 乙`n南厅站 丙`n东馆口 丁"
Test-ProposedRows 'same order' $names "东馆`n南厅`n西楼"
Test-ProposedRows 'missing' $names "东馆`n西楼"
Test-ProposedRows 'incomplete name' '红茶、咖啡、牛奶' "咖啡`n茶`n牛"
Test-ProposedRows 'duplicate' $names "南厅`n东馆`n西楼`n东馆"
Test-ProposedRows 'two lists' "地点，$names。甲、乙、丙。" "南厅`n东馆`n西楼"
Test-ProposedRows 'spread across paragraphs' $names "西楼`n东馆`n`n南厅"
Test-ProposedRows 'ambiguous columns' $names "南厅 东馆`n东馆 西楼`n西楼 南厅"
Test-ProposedRows 'single line' $names '南厅 东馆 西楼'
Test-ProposedRows 'numbers' '100,200,300' "300`n200`n100"
Test-ProposedRows 'clipped' $names ("南厅`n东馆`n西楼`n"+('x'*6000))
Test-ProposedRows 'long source' (('x'*4096)+"。$names") "南厅`n东馆`n西楼"
