using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LilithBridge;

// On-demand comparisons, with no entry in the conversation index. Every
// candidate must already be readable by the caller. Recheck before use.
internal static class PhraseSearch
{
    internal static string Clip(string text)
    {
        string s=text.Trim();
        return s.Length <= 128 ? s : s.Substring(0, char.IsHighSurrogate(s[127]) ? 127 : 128);
    }

    internal static async Task<Dictionary<string,double>> Score(SemanticRecallWorker worker,
        string query, IEnumerable<string> phrases, CancellationToken token, bool passages=false)
    {
        var result = new Dictionary<string,double>(StringComparer.Ordinal);
        string[] options = phrases.Select(Clip).Where(t=>t.Length>0).Distinct(StringComparer.Ordinal).ToArray();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(620);
        try
        {
            int size = passages ? 36 : 15;
            for (int i=0; i<options.Length; i+=size)
            {
                var batch = options.Skip(i).Take(size).ToArray();
                var scores = await worker.ComparePhrasesAsync(Clip(query),batch,budget.Token,passages).ConfigureAwait(false);
                if (scores.Length!=batch.Length) break;
                for(int j=0;j<scores.Length;j++) result[batch[j]]=scores[j];
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return result;
    }
}
