using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

internal static class LocalProtocol
{
    // The only possible destinations of this line are the visible squares
    // of the current picture (or putting down the pin). No dialogue or tool
    // transcript is ever scanned for commands.
    internal const string MapSlip = "root ::= [A-L] [1-8] \" \" [^\\r\\n<>{}]{1,78} | \"过\"";
    internal const string PinNote = "图在眼前，写张纸条递给对方。先写你挑的格号，空一格，接一句你自己的话。对方只会读到这句话。想歇手就只写一个过字。";

    // llama.cpp renders tools using the model's own Jinja template. Keep
    // source-bearing messages and images intact. Don't send provider options,
    // cloud response IDs or chat credentials to the local process.
    internal static string Build(BridgeConfig config,string json,string kind,ApiResponseDiagnostic diagnostic,DialogueRequest? owner)
    {
        var payload=JsonNode.Parse(json)!.AsObject();
        if(payload["messages"] is not JsonArray transcript || transcript.Count==0)
            throw new InvalidOperationException("Missing local transcript");
        // Only earlier spoken rows may carry a link from the verified
        // history. No live calls, tool content or user text is interpreted.
        if (owner != null && kind == "main")
        {
            int lastUser = transcript.Count-1;
            while (lastUser >= 0 && transcript[lastUser]?["role"]?.ToString() != "user") lastUser--;
            for (int i=lastUser-1; i>=0; i--)
            {
                if (transcript[i] is not JsonObject row || row["role"]?.ToString() != "assistant"
                    || row["handovers"] is not JsonArray works || row["tool_calls"] != null) continue;
                row.Remove("handovers");
                int at = i;
                foreach (var key in works)
                    foreach (var prior in owner.LocalHandovers(key?.ToString() ?? ""))
                        transcript.Insert(at++,JsonNode.Parse(ReviewContext.Serialize(prior)));
            }
        }
        // In this template a later system message (e.g. a format correction)
        // is illegal. It remains a system note, never another player turn.
        for(int i=1;i<transcript.Count;i++)
        {
            if(transcript[i]?["role"]?.GetValue<string>()!="system") continue;
            if(transcript[0]?["role"]?.GetValue<string>()!="system")
                transcript.Insert(0,new JsonObject { ["role"]="system",["content"]="" });
            var current=transcript[i];
            if(current?["role"]?.GetValue<string>()!="system")continue;
            var head=transcript[0]!;
            head["content"]=(head["content"]?.GetValue<string>()??"")+"\n"+current!["content"]!.GetValue<string>();
            transcript.RemoveAt(i--);
        }
        bool slip=payload["grammar"]?.ToString()==MapSlip;
        bool think=!slip && kind=="main" && config.LocalThinking && payload["thinking"]?["type"]?.ToString()!="disabled";
        int asked=payload["max_tokens"]?.GetValue<int>() ?? config.LocalTokens;
        int limit=Math.Min(kind=="main"?config.LocalTokens:8192,Math.Max(1,asked));
        if(slip)limit=Math.Min(limit,256);
        payload["model"]=LocalInference.Model;
        payload["stream"]=false;
        payload["cache_prompt"]=true;
        payload["max_tokens"]=limit;
        payload["top_p"]=0.9;
        payload["top_k"]=20;
        payload["temperature"]=kind=="main"?0.74:0.4;
        payload["chat_template_kwargs"]=new JsonObject{["enable_thinking"]=think};
        foreach(string key in new[]{"reasoning_effort","reasoning","thinking","response_format","prompt_cache_key",
            "frequency_penalty","presence_penalty","previous_response_id"}) payload.Remove(key);
        if(slip)payload["presence_penalty"]=1.15;
        diagnostic.Provider="local";
        diagnostic.RequestedModel=LocalInference.Model;
        diagnostic.AuthenticationMode="owned_process";
        diagnostic.ReasoningEffort=think?"low":"off";
        diagnostic.MaxOutputTokens=limit;
        return payload.ToJsonString(ReviewContext.Json);
    }
}
