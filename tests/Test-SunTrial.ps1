#requires -Version 7.2
# Fresh pwsh only. No Unity, provider or actual room. The host runs real JS.
param(
 [Parameter(Mandatory)][string]$AssemblyPath,
 [Parameter(Mandatory)][string]$ReferenceRoot,
 [Parameter(Mandatory)][string]$ShimPath,
 [Parameter(Mandatory)][string]$StagePath,
 [string]$ScratchParent=[IO.Path]::GetTempPath()
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/BridgeTestSupport.ps1"
. "$PSScriptRoot/ReadingTestSupport.ps1"
$area=(New-Item -ItemType Directory -Path (Join-Path $ScratchParent ('light-'+[guid]::NewGuid().ToString('N').Substring(0,8)))).FullName
$env:LILITH_BRIDGE_DATA_DIR=$root=(New-Item -ItemType Directory "$area/empty").FullName
$env:TEMP=$env:TMP=(New-Item -ItemType Directory "$area/temp").FullName
Copy-Item -LiteralPath $AssemblyPath -Destination "$area/LilithBridge.dll"
$null=New-Item -ItemType Directory "$area/stage-runtime"
foreach($name in 'LilithStageHost.exe','LilithStageHost.exe.config','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll'){
    Copy-Item -LiteralPath "$StagePath/$name" -Destination "$area/stage-runtime"
}
foreach($name in 'UnityEngine.CoreModule.dll','Assembly-CSharp.dll'){
    $null=[Reflection.Assembly]::LoadFrom((Resolve-Path "$ReferenceRoot/$name").Path)
}
Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
public sealed class OpticalTest : AssemblyLoadContext {
    readonly string shim;
    public OpticalTest(string path) : base("optical-test") {shim=path;}
    protected override Assembly Load(AssemblyName name) =>
        name.Name == "mscorlib" ? LoadFromAssemblyPath(shim) : null;
    public static Func<bool> Yes(bool yes=true) => ()=>yes;
    public static Func<string,bool> Synthetic()=>s=>true;
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    public static void Attach(object owner,object session) {
        void Bind(string slot,string name) {
            var p=owner.GetType().GetProperty(slot,Flags);
            p.SetValue(owner,session.GetType().GetMethod(name,Flags).CreateDelegate(p.PropertyType,session));
        }
        Bind("CellHandler","CallAsync");
        Bind("ComposePage","Place");
        var room=owner.GetType().GetProperty("UnifiedRoomHandler",Flags);
        var type=room.PropertyType;var args=type.GetGenericArguments();
        var image=args[2].GetGenericArguments()[0].GetGenericArguments()[1];
        room.SetValue(owner,typeof(OpticalTest).GetMethod("Route").MakeGenericMethod(args[0],image).CreateDelegate(type,session));
    }
    // Only replace the Unity router. Go through the real Place and sandbox.
    public static Task<(string,T)> Route<A,T>(object session,A args,CancellationToken token) {
        string Read(string key)=>(string)typeof(A).GetProperty(key,Flags).GetValue(args);
        if(Read("Action")!="compose")throw new InvalidOperationException();
        var r=((string,bool))session.GetType().GetMethod("Place",Flags).Invoke(session,new object[]{Read("ResultRef"),Read("Title"),token});
        return Task.FromResult((r.Item1,default(T)));
    }
}
'@
$loader=[OpticalTest]::new((Resolve-Path -LiteralPath $ShimPath).Path)
$assembly=$loader.LoadFromAssemblyPath("$area/LilithBridge.dll")
Assert-Case ((Invoke-BridgeMethod DataPaths Root) -ceq $root) 'outside scratch'
$config=New-BridgeObject BridgeConfig
$config.DataDirectory=$root
$config.TraceEnabled=$config.SemanticRecallEnabled=$config.VisionEnabled=$false
$config.ModelProvider='deepseek'
$config.Model=$config.AuxModel='deepseek-flash'
$config.BaseUrl='https://api.deepseek.com'
$config.ApiKey='mock'
$config.DialogueThinkingMode='high'
$config.DialogueNativeToolsEnabled=$config.InterventionInquiryEnabled=$true
$config.ReviewContextMode='on_demand'
$config.EmbodiedVerbsEnabled=$config.EmbodiedCodeEnabled=$config.EmbodiedRoomEnabled=$true
$config.EmbodiedRoomTrialEnabled=$true
$config.LongTermMemoryEnabled=$config.MemoryDerivedWriteEnabled=$true
@{provider=@{api_key=$config.ApiKey;base_url=$config.BaseUrl;model=$config.Model};memory=@{};dialogue=@{intervention_inquiry_enabled=$true}} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath "$root/config.json" -Encoding utf8
$null=Invoke-BridgeMethod RequestSendPermissions CaptureProviderIdentity @($config)
$null=Invoke-BridgeMethod ConfigStore Publish @($config)
$memory=New-ReadingStore
$query='看看纸。'
$current=New-ReadingInput $query None
$owner=New-BridgeObject DialogueRequest @($config,$current.EventId,$null,$query,$null,'dialogue',$false)
Set-BridgeProperty $owner ReviewDataRoot $root
Set-BridgeProperty $owner ReviewConfigRoot $root
Set-BridgeProperty $owner ReviewSessionIdentity (Get-BridgeProperty $memory ReviewSessionIdentity)
Set-BridgeProperty $owner ReviewStore $memory
Set-BridgeProperty $owner ReviewCurrentText $query
$room=New-BridgeObject LilithRoomSandbox @($root)
$stage=New-BridgeObject LilithStageClient @($root,"$root/LilithRoom")
$files=New-BridgeObject CellFiles @($root,[OpticalTest]::Synthetic())
$clock=New-BridgeObject WindowLight
$token=[Threading.CancellationToken]::None
function ConvertTo-LightCall($map) {
    $json=ConvertTo-Json -InputObject $map -Depth 8 -Compress
    Invoke-BridgeMethod LilithCode Parse @($json,'')
}
function Invoke-LightCall($map) {
    $call=ConvertTo-LightCall $map
    Assert-Case ($null -ne $call) ('parse '+($map|ConvertTo-Json -Compress))
    $task=Invoke-BridgeMethod $session CallAsync @($call,$token)
    $result=$task.GetAwaiter().GetResult()
    $response=$result.Item1 | ConvertFrom-Json
    Write-Verbose $result.Item1
    return $response
}
function Get-FilmData($name) {
    $film=$session.GetType().GetField('_films',$members).GetValue($session)[$name]
    (Get-BridgeProperty (Get-BridgeProperty $film Data) Text)|ConvertFrom-Json
}
function Get-LightSchema {
    $def=$assembly.GetType('LilithBridge.LilithCode').GetMethod('Definition',$members).Invoke($null,@($owner))
    Invoke-BridgeMethod ReviewContext Serialize @(,$def)
}
try {
    $session=New-BridgeObject CellSession @($owner,$room,$stage,$root,[OpticalTest]::Yes())
    Set-BridgeProperty $session Sun $clock
    Set-BridgeProperty $session Bright ([OpticalTest]::Yes())
    [OpticalTest]::Attach($owner,$session)
    Assert-Case (Get-BridgeProperty $owner CanSavePage) 'no page'
    Assert-Case (Get-BridgeProperty $owner CanExpose) 'no light'
    # Reproduce a real provider's empty optional argument while the game
    # is offering a writing turn. A nonempty line must not be thrown away.
    $game=New-BridgeObject StagePollResult @($null,$true,$true,'creations/sample.html')
    Set-BridgeProperty $game PlayTurn $true
    Set-BridgeProperty $owner SharedTurn $game
    Set-BridgeProperty $owner GameWriting $true
    Set-BridgeProperty $owner SharedFrame 1
    $choices=[Collections.Generic.Dictionary[string,string]]::new()
    $choices.Add('write','')
    Set-BridgeProperty $owner GameChoices $choices
    $parser=$assembly.GetType('LilithBridge.LilithRoomTool').GetMethod('TryParseForTurn',$members)
    foreach($name in 'inspect','shared','pass'){
        $payload=@($owner,('{"action":"'+$name+'","line":""}'),$null,'')
        Assert-Case ($parser.Invoke($null,$payload)) ('empty optional line on '+$name)
        $payload[1]='{"action":"'+$name+'","line":"实际内容"}'
        Assert-Case (!$parser.Invoke($null,$payload)) 'ignored actual content'
    }
    Assert-Case (!$parser.Invoke($null,@($owner,'{"action":"write","line":""}',$null,''))) 'empty pen'
    Set-BridgeProperty $owner SharedTurn $null
    Set-BridgeProperty $owner GameWriting $false
    Set-BridgeProperty $owner SharedFrame 0
    Set-BridgeProperty $owner GameChoices $null
    Assert-Case ((Get-LightSchema) -notmatch '"proof"') 'offer without a sheet'
    foreach($bad in @(@{seconds=0},@{minutes=3},@{frame=-1},@{frame=13},@{box=@(0,0,121,1)},@{box=@(119,74,2,1)},@{box=@(0,-1,1,1)},@{seconds=1;extra=1})){
        Assert-Case ($null -eq (ConvertTo-LightCall @{action='proof';args=$bad})) 'invalid settings'
    }
    Assert-Case ((Invoke-LightCall @{action='proof'}).status -eq 'not_executed') 'missing paper'
    $null=Invoke-BridgeMethod $clock Sample @([single]0,$true)
    $sun=Invoke-BridgeMethod Sunprint Change @($clock,$null,'0',('0'*108000),900)
    # Five synthetic cells completely shaded for 30 s. Use a valid object
    # label but do not let any object, label or stencil survive in the page.
    $mask=('0'*9000).Remove(4470,5).Insert(4470,'99999')
    $item=New-BridgeObject PaperObject @('key',30,37,$mask)
    for($i=1;$i -le 40;$i++){
        $null=Invoke-BridgeMethod $clock Sample @([single]$i,$true)
        if($i -eq 10){$sun=Invoke-BridgeMethod $sun Move @($clock,$item)}
        if($i -eq 40){$sun=Invoke-BridgeMethod $sun Move @($clock,$null)}
    }
    Assert-Case (Invoke-BridgeMethod $files WriteWindow @($null,$sun)) 'mount'
    Assert-Case ((Get-LightSchema) -match '"proof"') 'missing tool'
    $path=(Get-ChildItem -LiteralPath $root -Recurse -File -Filter '晒印.json').FullName
    $original=(Get-FileHash -LiteralPath $path).Hash
    $photo=Invoke-LightCall @{action='sun'}
    Assert-Case ($photo.status -eq 'looking') ('no photo '+($photo|ConvertTo-Json))
    # Synthetic attempt counter only. No HTTP transport is created.
    Set-BridgeProperty $owner HttpAttempts 3
    for($i=41;$i -le 100;$i++){$null=Invoke-BridgeMethod $clock Sample @([single]$i,$true)}
    $first=Invoke-LightCall @{action='proof';command=$photo.result_ref;args=@{seconds=120;box=@(30,37,8,3)}}
    Assert-Case ($first.status -eq 'simulated') ('no film '+($first|ConvertTo-Json))
    Assert-Case ((Get-BridgeProperty $owner ExecutionCredits) -eq 0) 'preview generated execution credit'
    Assert-Case ($first.起点累计秒 -eq 40 -and $first.B色阶数[2] -eq 2 -and $first.不同格数[2] -eq 19) 'clock or crop'
    $series=Get-FilmData $first.film_ref
    $read=Invoke-LightCall @{action='read';command=$first.film_ref}
    Assert-Case ($read.试晒秒.Count -eq 13 -and ($read|ConvertTo-Json).Length -lt 1500) 'large read'
    Assert-Case ($series.frames.Count -eq 13) 'length'
    foreach($f in $series.frames) {
        Assert-Case ($f.a -ceq ('0'*9000) -and $f.b -ceq (Invoke-BridgeMethod $sun Pixels @([long](1000*(40+$f.s))))) 'exposure mismatch'
    }
    Assert-Case ($series.frames[2].b.Replace('1','').Length -eq 5 -and $series.frames[6].b -ceq ('1'*9000)) 'latent dose'
    $script=Invoke-LightCall @{action='run';inputs=@($first.film_ref);code="return JSON.parse(files[0].text).frames[2].b.split('0').length-1;"}
    Assert-Case ($script.value -eq '5') ('JS read '+($script|ConvertTo-Json))
    $cut=Invoke-LightCall @{action='proof';command=$first.film_ref;code='b>0';args=@{frame=2;minutes=2;seconds=120}}
    Assert-Case ($cut.status -eq 'simulated' -and $cut.起点累计秒 -eq 60) 'branch'
    $branch=Get-FilmData $cut.film_ref
    Assert-Case ($branch.frames[0].a -ceq $series.frames[2].b -and $branch.frames[12].b.Substring(4470,5) -ceq '99999' -and $branch.frames[12].b[0] -eq '1') 'cut'
    Assert-Case ((Get-BridgeProperty $owner ExecutionCredits) -eq 2) 'credit only JS analysis and JS cut'
    $kept=Invoke-LightCall @{action='keep';result_ref=$first.result_ref;set_aside='试晒小样.png'}
    Assert-Case ($kept.set_aside -like '*试晒小样.png') 'contact sheet not saved'
    $copy=Invoke-BridgeMethod $session Place @($first.film_ref,'找找五格白',$token)
    Assert-Case $copy.Item2 'standalone film'
    $lost=New-BridgeObject CellSession @($owner,$room,$stage,$root,[OpticalTest]::Yes())
    Set-BridgeProperty $lost Sun $clock
    Set-BridgeProperty $lost Bright ([OpticalTest]::Yes())
    Assert-Case ($null -eq (Invoke-BridgeMethod $lost Resolve @($first.film_ref))) 'film persisted across sessions'
    Assert-Case ((Invoke-LightCall @{action='proof';command=$script.result_ref}).status -eq 'not_executed') 'unrelated result'
    Assert-Case ((Invoke-LightCall @{action='proof';command='#sun';args=@{frame=0}}).status -eq 'not_executed') 'no parent'
    Assert-Case ((Invoke-LightCall @{action='proof';code='x ++ ?'}).status -eq 'not_executed') 'invalid JS'
    Assert-Case ((Get-FileHash $path).Hash -eq $original -and (Get-BridgeProperty $clock Now) -eq 100000) 'touched paper or clock'
    Set-BridgeProperty $session Bright ([OpticalTest]::Yes($false))
    Assert-Case ((Invoke-LightCall @{action='proof';command=$first.film_ref}).status -ne 'simulated') 'light off'
    Assert-Case (!(Invoke-BridgeMethod $session Place @($first.film_ref,'closed',$token)).Item2) 'permission lost'
    Set-BridgeProperty $session Bright ([OpticalTest]::Yes())
    Assert-Case ((Invoke-LightCall @{action='develop'}).status -eq 'developed') 'fix'
    Assert-Case ((Invoke-LightCall @{action='proof'}).status -eq 'not_executed') 'fixed'
    $land=@'
(()=>{const {abs,sin,hypot}=Math;
const sun=hypot((x-.69)*1.6,y-.30)<.138, ridge=.57-.13*sin(6*x+.8)-.09*sin(14*x)-.028*sin(39*x);
if(y<ridge)return sun?1:.37-.35*y;
if(y<.67)return .88-.22*sin(26*x+y*8);
return abs(x-.69+.024*sin(114*y))<.044+(y-.67)*.3&&sin(y*170)>.1?.95:.14+.08*sin(98*y+6*x);})()
'@
    $sea=@'
(()=>{const {sin,cos,abs,hypot,atan2}=Math;
const u=(x-.44)*1.6,v=y-.48,r=hypot(u,v),a=atan2(v,u);
const d=r+.033*sin(6*a+9*t+8*r)+.012*sin(13*a-20*t);
if(r<.09)return 1;
return .54+.44*cos(44*d-7*t+2*a)+.15*sin(a*11-16*r+5*t);})()
'@
    $fresh=Invoke-LightCall @{action='sun';code=$land;args=@{minutes=1}}
    Assert-Case ($fresh.status -eq 'exposing') 'new sheet'
    Assert-Case ((Invoke-LightCall @{action='proof';command=$first.film_ref}).status -eq 'not_executed') 'stale sample'
    $draft=Invoke-LightCall @{action='proof';command=$fresh.result_ref;code=$sea;args=@{minutes=1;seconds=60};as_page='把日落缝进潮水里'}
    Assert-Case ($draft.status -eq 'simulated' -and $draft.placement.status -eq 'stored') ('no page '+($draft|ConvertTo-Json))
    Assert-Case (!$draft.placement.window_shown -and !$draft.placement.input_dispatched -and !$draft.delivered) 'delivery'
    $file=Get-Item -LiteralPath "$root/LilithRoom/$($draft.placement.path)"
    $text=Get-Content -LiteralPath $file.FullName -Raw -Encoding utf8
    Assert-Case ($file.Length -lt 262144 -and $text.Contains((Get-FilmData $draft.film_ref).frames[12].b)) 'page'
    Assert-Case ($text -notmatch 'hypot|%%SUN_FRAMES%%|file:|https?://|晒印.json') 'page leakage'
    $opened=Invoke-BridgeMethod $room ReadFile @($draft.placement.path,$false)
    $brief=Invoke-BridgeMethod $room ReadPart @($draft.placement.path,$false,'turn_script')
    $whole=Invoke-BridgeMethod $room ReadPart @($draft.placement.path,$false,'script')
    Assert-Case ($brief.TextContent.Length -lt 3600 -and $brief.TextContent.Contains('function parse(text)') -and $brief.TextContent.Contains('refresh=jointSheet') -and $whole.TextContent.Length -eq 24000 -and $brief.Sha256 -ceq $whole.Sha256) 'script read'
    Assert-Case ((Get-BridgeProperty $opened CallsPlay) -and !$draft.placement.origin_linked) 'play interface or provenance'
    $null=Invoke-BridgeMethod $owner HoldOpenedWork @($opened)
    $book=Invoke-LightCall @{action='read';command=$draft.placement.path}
    Assert-Case ($book.guide.Contains('坐标')) 'inspection'
    $extract=@'
const film=JSON.parse(files[0].text.split('<script id="sun-film" type="application/json">')[1].split('</script>')[0]);return film.frames[12].b.slice(0,100);
'@
    $again=Invoke-LightCall @{action='run';inputs=@($draft.placement.path);code=$extract}
    Assert-Case ($again.value -ceq (Get-FilmData $draft.film_ref).frames[12].b.Substring(0,100)) 'reopen'
    function Invoke-BrushClick($frame,$control){
        $xy=$control.img_center
        $op=[guid]::NewGuid().ToString('N')
        $task=Invoke-BridgeMethod $stage ActTrialAsync @($frame.TrialId,'click',$frame.FrameSeq,$op,[int]$xy[0],[int]$xy[1],0,0,200,$token)
        $next=$task.GetAwaiter().GetResult()
        Assert-Case ($next.Ok -and $next.InputDispatched -and !$next.JsErrors.Length) ('click '+$next.Status+' '+$next.Reason)
        $next
    }
    # The real host and JS bridge in private rehearsal, both hands scripted.
    $start=(Invoke-BridgeMethod $stage StartTrialAsync @($draft.placement.path,880,756,260,$token)).GetAwaiter().GetResult()
    Assert-Case ($start.Ok -and !$start.JsErrors.Length -and $start.StorageIsolated) ('trial '+$start.Status+' '+$start.Reason+' '+($start.JsErrors -join ','))
    $ui=$start.A11ySnapshotJson | ConvertFrom-Json
    $pad=$ui.controls|Where-Object label -like '涂过*'|Select-Object -First 1
    Assert-Case ($null -ne $pad) 'paper missing'
    $stroke=Invoke-BrushClick $start $pad
    $painted=$stroke.A11ySnapshotJson | ConvertFrom-Json
    $pass=$painted.controls|Where-Object label -like '把纸面小图*'|Select-Object -First 1
    Assert-Case ($null -ne $pass -and !$pass.disabled) ('pass missing '+($painted.controls.label -join '|'))
    $offer=Invoke-BrushClick $stroke $pass
    $card=($offer.A11ySnapshotJson | ConvertFrom-Json).rehearsal
    Assert-Case (!$card.state.Contains('*') -and $card.state.Length -le 560 -and $card.moves.Count -eq 0) 'no handoff'
    function Send-TestPen($offer,$line){
        $card=($offer.A11ySnapshotJson | ConvertFrom-Json).rehearsal
        $reply=New-BridgeObject LilithRoomToolArgs @('trial','',$line,'','',0,0)
        Set-BridgeProperty $reply TrialFrameSeq $offer.FrameSeq
        Set-BridgeProperty $reply PrivateQuestion ([int]$card.question)
        $end=(Invoke-BridgeMethod $stage ReplyInTrialAsync @($offer.TrialId,[guid]::NewGuid().ToString('N'),$reply,$token)).GetAwaiter().GetResult()
        Assert-Case ($end.Ok -and !$end.JsErrors.Length -and $end.FrameChanged) ('reply '+$end.Status+' '+$end.Reason)
        return $end
    }
    $end=Send-TestPen $offer 'B0 9,7 16,7|试笔回音'
    Assert-Case ($end.A11ySnapshotJson.Contains('试笔回音')) 'no feedback'
    $more=Invoke-BrushClick $end $pad
    $second=Invoke-BrushClick $more $pass
    $back=($second.A11ySnapshotJson | ConvertFrom-Json).rehearsal
    Assert-Case ($back.state -match '上回接笔改200格' -and $back.state -match '又有[1-9]\d*格不同' -and $back.state -ne $card.state) ('no evidence '+$back.state)
    Assert-Case ($back.state -match '当时135格蓝度变化。其中现在仍同色\d+格' -and $back.state.Length -le 560) 'missing feedback on visible result'
    $leave=Send-TestPen $second '留'
    $third=Invoke-BrushClick $leave $pass
    $still=($third.A11ySnapshotJson | ConvertFrom-Json).rehearsal
    $unmarked=$back.state.Split("上回接笔")[0].Replace('!','+')
    for($j=0;$j -lt 10;$j++){$unmarked=$unmarked.Replace([char](97+$j),[char](48+$j))}
    Assert-Case ($still.state -match '改0格' -and $still.state.Split("上回接笔")[0] -ceq $unmarked) 'pass changed sheet'
    $bad=Send-TestPen $third 'B3 2,1;A0 500,7'
    Assert-Case ($bad.A11ySnapshotJson.Contains('没落下')) 'invalid partial line'
    Write-Output $back.state
    $null=(Invoke-BridgeMethod $stage CloseTrialAsync @($start.TrialId,$token)).GetAwaiter().GetResult()
    $duet=Invoke-LightCall @{action='run';inputs=@('#score');code='return files[0].text';as_page='两小节'}
    Assert-Case ($duet.placement.status -eq 'stored') 'duet page'
    $mockKey='c'*32
    $bridge=Invoke-BridgeMethod StageAirlockPolicy BuildInteractiveBridgeScript @($mockKey)
    [IO.File]::WriteAllText("$area/binding.js",$bridge)
    $score=(Invoke-BridgeMethod $stage StartTrialAsync @($duet.placement.path,820,680,180,$token)).GetAwaiter().GetResult()
    $controls=($score.A11ySnapshotJson | ConvertFrom-Json).controls
    $invite=$controls|Where-Object label -eq '递给莉莉丝'|Select-Object -First 1
    $key=$controls|Where-Object label -eq 'C5 第 0 列'|Select-Object -First 1
    $music=Invoke-BrushClick $score $invite
    $firstChord=Send-TestPen $music 'F 0,0 0,2;P 2,4 4,5'
    $rest=Invoke-BrushClick $firstChord $key
    $later=Invoke-BrushClick $rest $invite
    $notes=($later.A11ySnapshotJson|ConvertFrom-Json).rehearsal.state
    Assert-Case ($notes.Contains('上回接笔改4格，仍同值3格') -and $notes.Contains('又有1格不同')) ('music '+$notes)
    Write-Output $notes
    $null=(Invoke-BridgeMethod $stage CloseTrialAsync @($score.TrialId,$token)).GetAwaiter().GetResult()
    $excerpt=Invoke-BridgeMethod $room ReadPart @($duet.placement.path,$false,'turn_script')
    Assert-Case ($excerpt.TextContent.Length -lt 3600 -and $excerpt.TextContent.Contains('cells:notes') -and $excerpt.TextContent.Contains('function parse(text)')) 'score script'
    # A moving stencil keeps its phase across an actual visitor move. Check
    # both tracks against native settlement (including sub-second samples).
    $moving=Invoke-LightCall @{action='sun';code='x<t';args=@{minutes=1}}
    Assert-Case ($moving.status -eq 'exposing') 'moving shadow'
    for($i=101;$i -le 117;$i++){$null=Invoke-BridgeMethod $clock Sample @([single]$i,$true)}
    $before=Invoke-BridgeMethod $files ReadWindow
    $under=Invoke-BridgeMethod $before Move @($clock,$item)
    Assert-Case (Invoke-BridgeMethod $files WriteWindow @($before,$under)) 'place object'
    for($i=118;$i -le 123;$i++){$null=Invoke-BridgeMethod $clock Sample @([single]$i,$true)}
    $control=Invoke-BridgeMethod Sunprint Change @($clock,$under,'0',('0'*108000),60)
    $moved=Invoke-LightCall @{action='proof';code='0';args=@{seconds=100.333;minutes=1}}
    $pair=Get-FilmData $moved.film_ref
    foreach($frame in $pair.frames) {
        $delta=[long]($frame.s*1000)
        Assert-Case ($frame.a -ceq (Invoke-BridgeMethod $under Pixels @([long](23000+$delta)))) 'moving control'
        Assert-Case ($frame.b -ceq (Invoke-BridgeMethod $control Pixels @($delta))) 'object was lost'
    }
    $guide=Invoke-LightCall @{action='read';command='#world'}
    Assert-Case ($guide.status -eq 'read' -and $guide.feedback.Contains('later')) ('missing world manual '+($guide|ConvertTo-Json -Compress))
    $cases=[IO.File]::ReadAllText("$PSScriptRoot/InteractionCases.js")
    $world=Invoke-LightCall @{action='run';imports=@('#world');code=($cases+"`nreturn exercise(await use[0]());")}
    Assert-Case ($world.status -eq 'returned' -and $world.value.Contains('unseen / later / reversed')) ('world '+($world|ConvertTo-Json -Depth 4))
    Write-Output ('PASS #world in worker: '+$world.value)
    # Fresh album (Framework host), then plugin readback and removal.
    $written=& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$PSScriptRoot/Test-JointBook.ps1" -HostExe "$StagePath/LilithStageHost.exe" -ScratchParent $ScratchParent
    Assert-Case ($LASTEXITCODE -eq 0) 'host book'
    $dir,$id=$written[-1].Split('|')
    $source=Join-Path $dir "合玩信笺/$id.json"
    $shelf=New-Item -ItemType Directory -Force -Path "$root/合玩信笺"
    $fixture=Join-Path $shelf.FullName "$id.json"
    Copy-Item -LiteralPath $source -Destination $fixture
    $cards=Invoke-BridgeMethod $memory LookAtGameCards @($owner,'Saved grid')
    Assert-Case ($cards.Contains('#card1') -and $cards.Contains('留下的版面') -and !$cards.Contains('0000000000000000000000')) 'no compact card'
    $measure=Invoke-LightCall @{action='run';inputs=@('#card1');code="return JSON.parse(files[0].text).收下时的格子.split(',')[3].length;"}
    Assert-Case ($measure.value -eq '9000') 'no grid in program'
    Remove-Item -LiteralPath $fixture
    $withdrawn=Invoke-LightCall @{action='run';inputs=@('#card1');code="return files[0].text.length;"}
    Assert-Case ($withdrawn.status -ne 'returned') 'stale card'
    Write-Output "PASS old and new cards, reopen, withdraw, 13 frames, branching, visitor, native JS, inspect, WebView2 on music and paper"
    Write-Output "Demo $($file.FullName)"
    Write-Output "Bridge $area"
}finally{$stage.Dispose();$owner.Dispose()}
