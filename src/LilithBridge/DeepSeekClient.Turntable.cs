using System;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // Host opt-in, lifetime of this request. Disabled in unmodified game hosts.
    internal Func<string,CancellationToken,Task<string>>? Turntable { get; set; }
    internal Func<string,CancellationToken,Task<string>>? AvailableTurntable =>
        !IsCancelled && SharedTurn == null && AtOldTurn == null && RequestConfig.EmbodiedVerbsEnabled
        && (IsAutonomousImpulse ? PersonalTime && QuietExpressionTime : UserEventId.Length > 0)
        ? Turntable : null;
}

internal sealed partial class DeepSeekClient
{
    private const string TurntableName = "turntable";
    private static object TurntableMenu() => new
    {
        type="function", function=new {
            name=TurntableName,
            description="桌上有台共用唱机。read 读当前选段或另一版的实测声轨，也可临时调音。echo 找另一处起伏相像的片段。keep 把选段或改版留给双方，可再改。只有数据，没有听觉，不会出声。",
            parameters=new {
                type="object",properties=new {
                    action=new { type="string", @enum=new[]{"read","echo","keep"} },
                    id=new {type="integer",description="从哪一版接，默认当前"},
                    start=new {type="number",description="起止按原曲秒数"},end=new {type="number"},
                    gains=new {type="array",items=new {type="number"},description="各轨音量0到1，按原顺序"},
                    shifts=new {type="array",items=new {type="number"},description="各轨推迟秒数，-2到2"},
                    speed=new {type="number",description="转速0.5到1.5，连音高一起变"},
                    song=new {type="integer",description="借用上面这版的听法到另一曲，按轨序、相对位置。echo 时为搜索目标曲号"},
                    note=new {type="string",description="keep可题字，双方可见，80字内"}
                }, required=new[]{"action"},additionalProperties=false
            }
        }
    };
}
