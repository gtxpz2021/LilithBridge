using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LilithBridge;

// Only compare literal lists with a column of distinct labels. No interpretation
// of the requested order, no new read and no alteration of the proposed file.
internal static class CellRowOrder
{
    private static readonly Regex Lists = new(
        @"(?<![\p{L}\p{Nd}])[\p{L}\p{Nd}]+(?:[ \t]*[、,][ \t]*[\p{L}\p{Nd}]+){2,}");
    private static readonly char[] Columns = { ' ', '\t', '　', '|', '｜', ',', '，', ';', '；' };

    internal static bool HasList(string words) => words.Length <= 4096 && Lists.IsMatch(words);

    internal static string? Compare(string words, string text)
    {
        if (words.Length > 4096 || text.Length > 6000 || !text.Contains('\n')) return null;
        var lists = Lists.Matches(words);
        if (lists.Count != 1) return null;
        var labels = lists[0].Value.Split('、', ',').Select(x => x.Trim()).ToArray();
        if (labels.Length > 16 || labels.Take(labels.Length - 1).Any(x => x.Length > 24)) return null;

        // Only allow trailing prose after the last item. Report a literal
        // overlap, not an assertion that the two lists mean the same thing.
        var rows = text.Split('\n').Select(line => line.Trim().Split(Columns, StringSplitOptions.RemoveEmptyEntries)).ToArray();
        string? difference = null;
        for (int column = 0; column < 3; column++)
        {
            var fields = rows.Select(row => row.Length > column ? row[column] : "").ToArray();
            // A table may append the same short unit to every label.
            // Infer it once from the complete first item. Never trim rows
            // independently or choose between several possible expansions.
            var endings = fields.Where(x => x.StartsWith(labels[0], StringComparison.Ordinal)
                && x.Length - labels[0].Length <= 3)
                .Select(x => x.Substring(labels[0].Length)).Distinct().Take(2).ToArray();
            if (endings.Length != 1 || !endings[0].All(char.IsLetter)) continue;
            string ending = endings[0];
            if (ending.Length > 0)
                fields = fields.Select(x => x.EndsWith(ending, StringComparison.Ordinal)
                    ? x.Substring(0, x.Length - ending.Length) : "").ToArray();
            var positions = new List<int>();
            for (int i = 0; i < labels.Length; i++)
            {
                int found = -1;
                for (int j = 0; j < fields.Length; j++)
                {
                    string field = fields[j];
                    if (field.Length is 0 or > 24 || !field.Any(char.IsLetter)) continue;
                    if (!(i == labels.Length - 1 && field[0] >= 0x4e00 && field[0] <= 0x9fff
                        ? labels[i].StartsWith(field, StringComparison.Ordinal)
                        : labels[i] == field)) continue;
                    if (found >= 0) { found = -1; break; }
                    found = j;
                }
                if (found < 0 || positions.Contains(found)) break;
                positions.Add(found);
            }
            if (positions.Count != labels.Length || positions.Max() - positions.Min() + 1 != labels.Length) continue;
            if (difference != null || positions.SequenceEqual(positions.OrderBy(x => x))) return null;
            int start = positions.Min();
            difference = $"第{start + 1}至{positions.Max() + 1}行有几项和玩家原话的排列不同。"
                + "依原话出现的次序是「" + string.Join("、", positions.Select(p => fields[p]))
                + "」。若他要按原顺序，交出前请核对每项对应的内容。";
        }
        return difference;
    }
}
