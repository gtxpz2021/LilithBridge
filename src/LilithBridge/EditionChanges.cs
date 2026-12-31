using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace LilithBridge;

internal sealed partial class DialogueRequest
{
    // Last edition of each title seen in THIS request. This is not a folder
    // search: saving a new draft doesn't open any other edition on its own.
    private readonly Dictionary<string, EncounterDraftVersionMeta> _lastEdition =
        new(StringComparer.OrdinalIgnoreCase);

    internal string? CompareInHand(EncounterDraftVersionMeta page, string body)
    {
        _lastEdition.TryGetValue(page.Name, out var prior);
        _lastEdition[page.Name] = page;
        if (prior == null || prior.Revision == page.Revision || !CanUseEncounterText
            || EncounterWorkspace == null || ReviewStore == null
            || !DraftsInHand.TryGetValue(prior.SourceKey,out var digest) || digest != prior.Sha256)
            return null;
        var source = new PrivateLineDependency("encounter_draft", prior.SourceKey, prior.Sha256);
        (EncounterDraftVersionMeta Meta, string Text)? copy;
        try { copy = new CraftManuscript(EncounterWorkspace,ReviewStore,source).Read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return null; }
        if (copy == null) return null;
        if (!PrivateLineToolDependencies.Contains(source)) PrivateLineToolDependencies.Add(source);
        return prior.Revision < page.Revision
            ? EditionChanges.Compare(prior.Revision,copy.Value.Text,page.Revision,body)
            : EditionChanges.Compare(page.Revision,body,prior.Revision,copy.Value.Text);
    }
}

internal static class EditionChanges
{
    internal static string Compare(int older,string left,int newer,string right)
    {
        string title = $"第{older}版到第{newer}版";
        if (left == right) return title+"，正文一样。";
        static string[] Lines(string s) => s.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
        string[] a=Lines(left), b=Lines(right);
        if (a.SequenceEqual(b)) return title+"，只有换行符不同。";
        // A heading, attribution or opening line can move the entire
        // original into the middle of a new passage without removing it.
        if (left.Length > 0 && right.Length > left.Length)
        {
            int start = right.IndexOf(left, StringComparison.Ordinal);
            if (start > 0 && start + left.Length < right.Length)
                return title + $"，原文完整保留，前面多了「{Quote(right[..start])}」，后面多了「{Quote(right[(start+left.Length)..])}」。";
        }
        int m=a.Length, n=b.Length;
        if ((long)(m+1)*(n+1)>100000)
            return title+"，这是首尾相同部分之间的差异节选。"+Span(left,right);
        // Line alignment catches a change inside an otherwise retained rule,
        // as well as insertions elsewhere. Then trim common text within each
        // hunk, so a tiny edit doesn't repeat two pages of prose.
        var count = new int[m+1,n+1];
        for (int i=m-1;i>=0;--i)
            for (int j=n-1;j>=0;--j)
                count[i,j]=a[i]==b[j] ? count[i+1,j+1]+1 : Math.Max(count[i+1,j],count[i,j+1]);
        int p=0,q=0;
        var snippets=new List<string>();
        while (p<m || q<n)
        {
            if (p<m && q<n && a[p]==b[q]) { ++p; ++q; continue; }
            if (snippets.Count==4) { snippets.Add("后面还有改动。"); break; }
            int before=p,after=q;
            while ((p<m || q<n) && (p==m || q==n || a[p]!=b[q]))
            {
                if(q==n || p<m && count[p+1,q]>=count[p,q+1]) ++p;
                else ++q;
            }
            if (p-before == q-after && p-before <= 4-snippets.Count)
            {
                // A changed heading next to a changed sentence deserves two
                // comparisons. Otherwise the unchanged half of that sentence
                // appears to have been replaced along with the heading.
                for (int j=0; j<p-before; j++)
                    snippets.Add($"新第{after+j+1}行"+Span(a[before+j],b[after+j]));
            }
            else
            {
                string from = string.Join("\n",a,before,p-before);
                string to = string.Join("\n",b,after,q-after);
                string loc = q==after ? $"原第{before+1}行" : $"新第{after+1}行";
                snippets.Add(loc + Span(from,to));
            }
        }
        return title+"，"+string.Join("",snippets);
    }

    private static string Span(string x,string y)
    {
        int p=0,a=x.Length,b=y.Length;
        while (p<a && p<b && x[p]==y[p]) ++p;
        if (p>0 && char.IsHighSurrogate(x[p-1])) --p;
        while (p<a && p<b && x[a-1]==y[b-1]) { --a; --b; }
        if(a<x.Length && char.IsLowSurrogate(x[a])) { ++a; ++b; }
        string before=Quote(x.Substring(p,a-p)), after=Quote(y.Substring(p,b-p));
        if (a==p && b==p) return "有空行变动。";
        if (a==p) return $"多了「{after}」。";
        if (b==p) return $"少了「{before}」。";
        return $"这处原为「{before}」，现为「{after}」。";
    }

    private static string Quote(string s)
    {
        if(s.Length<=84) return s;
        return s.Substring(0, char.IsHighSurrogate(s[82]) ? 82 : 83)+"…";
    }
}
