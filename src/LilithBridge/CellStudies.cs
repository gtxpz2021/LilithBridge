using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LilithBridge;

// Standard skill documents, bundled as data. No model prompt or executable
// registration is generated from the user's documents.
internal static class CellStudies
{
    internal const string Art = "#appearance";
    internal const string VisualSkill = "skill/lilith-visual-studies";
    private static string Load(string item)
    {
        using var stream = typeof(CellStudies).Assembly.GetManifestResourceStream("Skills.lilith-visual-studies." + item)
            ?? throw new InvalidDataException("Missing visual study");
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return reader.ReadToEnd().TrimEnd();
    }

    internal static CellInput Visual() => new(Art, Load("references.palette.json"));
    internal static CellInput Instructions() => new(VisualSkill, Load("SKILL.md"));
}

internal sealed partial class CellFiles
{
    // A deliberately narrow document reader. A SKILL.md is discoverable by
    // folder name. References are opt-in, not expanded into a system message.
    // No scripts/, includes, environment lookup, or arbitrary path resolution.
    private string[] SkillNames()
    {
        var names = new List<string> { CellStudies.VisualSkill };
        var root = Folder(Reference, false);
        if (!Directory.Exists(root)) return names.ToArray();
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories().Take(128))
        {
            if (!IsLabel(dir.Name) || !_allowed(dir.Name) || ("skill/" + dir.Name).Equals(CellStudies.VisualSkill, StringComparison.OrdinalIgnoreCase)
                || (dir.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
            var file = new FileInfo(Path.Combine(dir.FullName, "SKILL.md"));
            if (file.Exists && Ordinary(file) && file.Length <= MaxInputBytes) names.Add("skill/" + dir.Name);
            if (names.Count >= 32) break;
        }
        return names.ToArray();
    }

    private CellInput? SkillMaterial(string key)
    {
        if (key == CellStudies.VisualSkill || key == CellStudies.VisualSkill + "/SKILL.md") return CellStudies.Instructions();
        if (key == CellStudies.VisualSkill + "/references/palette.json") return CellStudies.Visual();
        var parts = key.Split('/');
        if (parts.Length is < 2 or > 4 || parts[0] != "skill"
            || ("skill/" + parts[1]).Equals(CellStudies.VisualSkill, StringComparison.OrdinalIgnoreCase)
            || parts.Any(s => !IsLabel(s) || !_allowed(s))) return null;
        string dir = Path.Combine(Reference, parts[1]);
        string? skill = Read(dir, "SKILL.md");
        if (skill == null) return null;
        if (parts.Length == 2 || parts.Length == 3 && parts[2] == "SKILL.md") return new(key, skill);
        if (parts.Length != 4 || parts[2] is not ("references" or "assets")) return null;
        var material = Material(Path.Combine(dir, parts[2]), parts[3]);
        return material == null ? null : material with { Name = key };
    }
}
