# Reach the production internal methods directly, without linking Unity or recompiling the plugin.
$members = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
function New-BridgeObject([string] $Name, [object[]] $Parameters = @()) {
    $type = $assembly.GetType("LilithBridge.$Name", $true)
    for ($i=0; $i -lt $Parameters.Length; $i++) {
        if ($null -ne $Parameters[$i]) { $Parameters[$i] = $Parameters[$i].PSObject.BaseObject }
    }
    [Activator]::CreateInstance($type, $members, $null, $Parameters, $null)
}
function Invoke-BridgeMethod($Target, [string] $Method, [object[]] $Parameters = @()) {
    if ($Target -is [string]) {
        $type = $assembly.GetType("LilithBridge.$Target", $true)
        $Target = $null
    } else { $type = $Target.GetType() }
    for ($i=0; $i -lt $Parameters.Length; $i++) {
        if ($null -ne $Parameters[$i]) { $Parameters[$i] = $Parameters[$i].PSObject.BaseObject }
    }
    $type.GetMethod($Method, $members).Invoke($Target, $Parameters)
}
function Set-BridgeProperty($Target, $Name, $Value) {
    if ($null -ne $Value) { $Value = $Value.PSObject.BaseObject }
    $Target.GetType().GetProperty($Name, $members).SetValue($Target, $Value)
}
function Get-BridgeProperty($Target, $Name) {
    $Target.GetType().GetProperty($Name, $members).GetValue($Target)
}
function Assert-Case([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}
