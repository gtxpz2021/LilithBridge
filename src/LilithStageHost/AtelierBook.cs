using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace LilithStageHost;

// Sibling of LilithRoom, outside the asset server. Only the native picker
// resolves a page id, and only the export button creates a public picture.
internal sealed class AtelierBook
{
    private readonly string _root, _dir;
    private const int MaxPage = 216 * 1024;
    private static readonly UTF8Encoding Text = new(false, true);
    internal string Page { get; private set; }
    internal string? LoadedPage => Read(Page);
    internal int SavedVersion = -1;
    internal static string Next() => Guid.NewGuid().ToString("N");
    internal AtelierBook(string room)
    {
        _root = Directory.GetParent(Path.GetFullPath(room).TrimEnd(Path.DirectorySeparatorChar))!.FullName;
        _dir = EnsureFolder(_root, "双人画册");
        var pointer = new FileInfo(Path.Combine(_dir, "current.txt"));
        var key = Safe(pointer, 64) ? File.ReadAllText(pointer.FullName, Text).Trim() : "";
        Page = Guid.TryParseExact(key, "N", out _) ? key : Next();
    }

    private static string EnsureFolder(string root, string part)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, part));
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
        return folder.FullName;
    }
    private static bool Safe(FileInfo f, int limit) => f.Exists && f.Length > 0 && f.Length <= limit
        && (f.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
    private void Write(string file, byte[] bytes)
    {
        EnsureFolder(_root, "双人画册");
        var path = Path.Combine(_dir, file);
        var swap = Path.Combine(_dir, "." + Next() + ".tmp");
        try
        {
            using (var stream = new FileStream(swap, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(bytes, 0, bytes.Length);
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                File.Replace(swap, path, null);
            }
            else File.Move(swap, path);
        }
        finally { if (File.Exists(swap)) File.Delete(swap); }
    }
    internal string? Read(string page)
    {
        if (!Guid.TryParseExact(page, "N", out _)) return null;
        var file = new FileInfo(Path.Combine(_dir, page + ".json"));
        return Safe(file, MaxPage) ? File.ReadAllText(file.FullName, Text) : null;
    }
    internal void Select(string page)
    {
        if (!Guid.TryParseExact(page, "N", out _)) throw new ArgumentException();
        Page = page;
        SavedVersion = -1;
        Write("current.txt", Text.GetBytes(page));
    }
    internal void Save(string page, string data, string thumbnail, int version)
    {
        var bytes = Text.GetBytes(data);
        if (page != Page || version <= SavedVersion || bytes.Length > MaxPage || !data.StartsWith("{", StringComparison.Ordinal)) return;
        Write(page + ".json", bytes);
        if (SavedVersion < 0) Write("current.txt", Text.GetBytes(page));
        SavedVersion = version;
        try
        {
            var image = Convert.FromBase64String(thumbnail);
            if (image.Length < 384 * 1024 && HostAssetAirlock.TryReadPngDimensions(image, out int w, out int h) && w == 300 && h == 200)
                Write(page + ".png", image);
        }
        catch { } // An illustration isn't needed to reopen the original.
    }
    internal List<FileInfo> Pages() => new DirectoryInfo(EnsureFolder(_root, "双人画册")).GetFiles("*.json")
        .Where(f => Safe(f, MaxPage) && Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out _))
        .OrderByDescending(f => f.LastWriteTimeUtc).ToList();

    internal Bitmap? Thumbnail(string id)
    {
        try
        {
            if (!Guid.TryParseExact(id, "N", out _)) return null;
            var file = new FileInfo(Path.Combine(_dir, id + ".png"));
            if (!Safe(file, 384 * 1024)) return null;
            var bytes = File.ReadAllBytes(file.FullName);
            if (!HostAssetAirlock.TryReadPngDimensions(bytes, out int w, out int h) || w != 300 || h != 200) return null;
            using var stream = new MemoryStream(bytes);
            using var thumb = Image.FromStream(stream);
            return new Bitmap(thumb, 144, 96);
        }
        catch { return null; }
    }

    internal string Export(byte[] png)
    {
        if (png.Length > 12 * 1024 * 1024 || !HostAssetAirlock.TryReadPngDimensions(png, out int w, out int h)
            || w != 1800 || h != 1200) throw new InvalidDataException();
        string dir = EnsureFolder(EnsureFolder(_root, "工作台"), "结果");
        string stem = "两支笔-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int i = 1; i <= 100; i++)
        {
            string name = stem + (i == 1 ? "" : "-" + i) + ".png";
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) continue;
            using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            f.Write(png, 0, png.Length);
            return name;
        }
        throw new IOException();
    }
}
