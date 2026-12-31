using System;
using System.Threading;

namespace LilithBridge;

// An optional local observer. Never pass a message, query, model field or exception.
internal static class VisitDiagnostics
{
    private static Action<string,string,string?,int,int,int>? _event;
    private static Action<string,string?,string,string,int,bool,int,int,long,string,int,string>? _http;

    internal static void Bind(Action<string,string,string?,int,int,int>? events,
        Action<string,string?,string,string,int,bool,int,int,long,string,int,string>? http)
    {
        Volatile.Write(ref _event, events);
        Volatile.Write(ref _http, http);
    }

    internal static void Emit(string stage, string code, string? request=null,
        int count=-1, int ms=-1, int offered=-1)
    {
        try { Volatile.Read(ref _event)?.Invoke(stage,code,request,count,ms,offered); }
        catch { }
    }

    internal static void Attempt(string step, ApiResult result, ApiResponseDiagnostic d, string kind, long ms)
    {
        try
        {
            Volatile.Read(ref _http)?.Invoke(step,result.DialogueRequest?.Id,d.AttemptId,
                kind,d.HttpStatus,d.BodyComplete,d.BodyUtf8Bytes ?? -1,d.TimeoutSeconds,
                ms,d.Outcome,d.ContentChars,result.RequestId);
        }
        catch { }
    }
}
