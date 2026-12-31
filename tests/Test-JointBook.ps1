#requires -Version 5.1
# Run with Windows PowerShell / .NET Framework. Load the built host's
# own GameCardBook without creating a window, game process or HTTP client.
param([Parameter(Mandatory)][string]$HostExe,[Parameter(Mandatory)][string]$ScratchParent)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$flags=[Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
[void][Reflection.Assembly]::Load('System.Web.Extensions, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35')
$asm=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $HostExe).Path)
function New-SheetObject([string]$type,[object[]]$arguments=@()){
    [Activator]::CreateInstance($asm.GetType('LilithBridge.'+$type,$true),$flags,$null,$arguments,$null)
}
function Invoke-SheetMethod($book,$method,[object[]]$arguments){
    $book.GetType().GetMethod($method,$flags).Invoke($book,$arguments)
}
function Confirm-Result($ok,$why){if(!$ok){throw $why}}
$root=(New-Item -ItemType Directory -Path (Join-Path $ScratchParent ('album-'+[guid]::NewGuid().ToString('N').Substring(0,9)))).FullName
$book=New-SheetObject GameCardBook @($root)
$card=New-SheetObject SharedGameCard
$card.id=[guid]::NewGuid().ToString('N')
$card.edition=$card.game='a'*64
$card.work='creations/synthetic.html'
$card.text='Saved grid'
$card.move=''
$card.line='B12 1,1'
$card.moment=New-SheetObject CardMoment
$card.moment.rules='synthetic'
$card.moment.state='2'
$card.moment.write='place a cell'
$card.at=[DateTimeOffset]::UtcNow.AddDays(-1).ToString('o')
foreach($wrong in @('120,75,B0,0',('120,75,B0,'+('x'*9001)),'1,1,media,A','9,9,E1,~','0,0,0,')){
    $card.sheet=$wrong
    Confirm-Result (!(Invoke-SheetMethod $book Store @($card))) 'invalid grid'
}
$card.sheet='120,75,B10,'+('0'*8999)+'q'
Confirm-Result (Invoke-SheetMethod $book Store @($card)) 'store'
$next=New-SheetObject GameCardBook @($root)
Confirm-Result ((Invoke-SheetMethod $next RestoreSheet @($card.game,$card.id)) -ceq $card.sheet) 'reopen'
Confirm-Result ($null -eq (Invoke-SheetMethod $next RestoreSheet @(('b'*64),$card.id))) 'wrong edition'
Confirm-Result (!(Invoke-SheetMethod $next Discard @(('b'*64),$card.id))) 'wrong owner'
Confirm-Result (Invoke-SheetMethod $next Discard @($card.game,$card.id)) 'discard'
Confirm-Result ($null -eq (Invoke-SheetMethod $book RestoreSheet @($card.game,$card.id))) 'removed card'
$card.id=[guid]::NewGuid().ToString('N')
$card.game='train'
Confirm-Result (!(Invoke-SheetMethod $book Store @($card))) 'unexpected payload on known game'
$card.GetType().GetProperty('sheet').SetValue($card,$null)
Confirm-Result (Invoke-SheetMethod $book Store @($card)) 'traditional card'
$card.id=[guid]::NewGuid().ToString('N')
$card.game=$card.edition
$card.sheet='120,75,B10,'+('0'*8999)+'q'
Confirm-Result (Invoke-SheetMethod $book Store @($card)) 'fixture for plugin read'
Write-Output ('PASS store, reopen, reject other edition, discard, legacy card; fixture '+$root)
Write-Output ($root+'|'+$card.id)
