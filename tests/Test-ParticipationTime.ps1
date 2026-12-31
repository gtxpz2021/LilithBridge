#requires -Version 7.2
# The same two authorised records, with the clock crossing midnight.
param([Parameter(Mandatory)][string]$AssemblyPath,[string]$ReportPath='')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot/BridgeTestSupport.ps1"
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$obs=[DateTimeOffset]::Parse('2026-12-24T00:07:18+08:00')
function Get-TimeEvidence([string]$branch) {
    $u=New-BridgeObject MemoryTurn
    $a=New-BridgeObject MemoryTurn
    $u.Text='我去浇花了。'
    $a.Text='有空看看照片。'
    $u.Origin='user'
    $a.Origin='model'
    $u.Role='user'
    $a.Role='assistant'
    $u.EventId='input'
    $a.EventId='reply'
    $a.SourceEventId=$u.EventId
    $u.Kind=$a.Kind='chat'
    $u.SessionId=$a.SessionId='same'
    $u.DeliveryState='received'
    $a.DeliveryState='delivered'
    $u.Timestamp=$u.CreatedAt=$obs.AddMinutes(-51).ToUniversalTime()
    $a.Timestamp=$a.CreatedAt=$obs.AddSeconds(-2939).ToUniversalTime()
    $flag=$true
    $inputs=@($u,$a)
    switch ($branch) {
        truncated { $inputs=@($a) }
        noReply { $inputs=@($u) }
        clockBack { $a.Timestamp=$obs.AddMinutes(2) }
        different { $u.SessionId='past' }
        unconfirmed { $flag=$null }
        unknown { $a.Timestamp=[DateTimeOffset]::MinValue }
        revoked { $a.DeliveryState='withdrawn' }
        duplicate { $inputs=@($u,$u,$a) }
        newer { $flag=$false }
        wrong { $u.EventId='other' }
    }
    $snap=New-BridgeObject ParticipationSnapshot @($obs,'input','reply',$flag)
    $arr=[Array]::CreateInstance($assembly.GetType('LilithBridge.ProjectedHistoryTurn'),$inputs.Count)
    for ($i=0;$i -lt $inputs.Count;$i++) {
        $entry=New-BridgeObject ProjectedHistoryTurn
        $entry.Role=$inputs[$i].Role
        $entry.Text=$inputs[$i].Text
        $records=[Array]::CreateInstance($assembly.GetType('LilithBridge.MemoryTurn'),1)
        $records.SetValue($inputs[$i],0)
        $entry.Records=$records
        $arr.SetValue($entry,$i)
    }
    $raw=Invoke-BridgeMethod DialogueMaterialEnvelope BuildParticipation @('',$arr,$snap,$null,$false)
    $doc=$raw|ConvertFrom-Json -AsHashtable
    if($branch -eq 'visible'){
        Assert-Case ($doc.last_exchange.full_minutes_since_reply -eq 48 -and $doc.no_new_chat_since_last_delivered_reply) 'Elapsed wall time is not the interval on the wire'
        Assert-Case ($raw.Contains($a.Timestamp.ToLocalTime().ToString('O')) -and $raw.Contains($obs.ToLocalTime().ToString('O'))) 'Missing local event times'
    }else{Assert-Case ($null -eq $doc.last_exchange) "Unexpected estimate in $branch"}
    if($branch -in 'truncated','noReply','wrong','revoked','unconfirmed','newer'){
        Assert-Case ($null -eq $doc.delivery_context) "Derived an unsupported delivery in $branch"
    }
    return $branch
}
$cases=@(foreach($name in 'visible','truncated','noReply','clockBack','different','unconfirmed','unknown','revoked','duplicate','newer','wrong'){Get-TimeEvidence $name})
if($ReportPath){$cases|ConvertTo-Json |Set-Content -LiteralPath $ReportPath -Encoding utf8}
"PASS $($cases.Count) visibility and interval cases"
