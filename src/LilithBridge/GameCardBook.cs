// A memento belongs to an edition of a game. It is not chat, an utterance,
// a score for a person, or an input to automatic semantic recall.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
#if NETFRAMEWORK && !MONO
using System.Web.Script.Serialization;
#else
using System.Text.Json;
#endif

namespace LilithBridge;

// The situation was visible at the instant the hand was offered. It does
// not contain either answer or the hidden side of a game.
internal sealed class CardMoment
{
    public string rules { get; set; } = "";
    public string state { get; set; } = "";
    public string[] moves { get; set; } = Array.Empty<string>();
    public string write { get; set; } = "";
    public CardMoment() { }

    internal bool Fits(string move, string line) =>
        rules is {Length:>0 and <=300} && state is {Length:>0 and <=560}
        && moves is {Length:<=12} && moves.All(m=>m is {Length:>0 and <=40} && m.Trim()==m)
        && moves.Distinct().Count()==moves.Length
        && write is {Length:<=160} && write.Trim()==write
        && (moves.Length==0 ? move.Length==0 : moves.Contains(move))
        && (write.Length>0)==(line.Length>0);
}

// The public page receives only sampled force requests, never source code.
// The samples make even a non-deterministic original exactly reproducible.
// The author can read her own expression if a player keeps the score.
internal sealed class RopePull
{
    internal const string Invent = "自己写一招";
    internal const int Count = 21 * 5 * 3 * 3 * 3;
    public string rule { get; set; } = "";
    public string samples { get; set; } = "";
    public RopePull() { }
    internal bool Valid() => rule is { Length: >0 and <=600 } && !string.IsNullOrWhiteSpace(rule)
        && samples is { Length: Count } && samples.All(c=>c is >= '0' and <= '9');
}

internal sealed class SharedGameCard
{
    public string id { get; set; } = "";
    public string at { get; set; } = "";
    public string game { get; set; } = "";
    public string work { get; set; } = "";
    public string edition { get; set; } = "";
    public string text { get; set; } = "";
    public string move { get; set; } = "";
    public string line { get; set; } = "";
#if !NETFRAMEWORK || MONO
    // Omission preserves the canonical fingerprint of pre-existing cards.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
    public CardMoment? moment { get; set; }
#if !NETFRAMEWORK || MONO
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
    public string? track { get; set; }
#if !NETFRAMEWORK || MONO
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
    public RopePull? pull { get; set; }
#if !NETFRAMEWORK || MONO
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
    public string? picture { get; set; }
#if !NETFRAMEWORK || MONO
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
    public string? picture_hash { get; set; }
#if !NETFRAMEWORK || MONO
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
    // A page-supplied snapshot at keep time. Not the model's utterance,
    // a program, a photo or proof that somebody made a particular edit.
    public string? sheet { get; set; }
    internal static bool SheetFits(string value)
    {
        if(value.Length is <7 or >9024)return false;
        var v=value.Split(',');
        return v.Length==4 && int.TryParse(v[0],NumberStyles.None,CultureInfo.InvariantCulture,out int w)
            && int.TryParse(v[1],NumberStyles.None,CultureInfo.InvariantCulture,out int h)
            && w is >0 and <=256 && h is >0 and <=256 && w*h<=9000 && v[3].Length==w*h
            && v[2].Length is >0 and <=8 && v[2].All(c=>c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            && v[3].All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9');
    }
    public SharedGameCard() { }
    internal bool Valid() => GameCardBook.IsId(id) && at is { Length: >0 and <=40 }
        && DateTimeOffset.TryParse(at,CultureInfo.InvariantCulture,DateTimeStyles.None,out _)
        && GameCardBook.IsEdition(edition) && (game == "harbor" || game == "train" || game == "sports" || game == "wind" || game == "ferry" || game == "tug" || game == "hunt" || game == edition)
        && (game=="hunt" ? picture is { Length: >0 and <=80 } && picture.EndsWith(".png",StringComparison.OrdinalIgnoreCase)
            && picture.IndexOfAny(new[]{'/','\\',':'})<0 && picture_hash != null && GameCardBook.IsEdition(picture_hash)
            : picture==null && picture_hash==null)
        && work is { Length: >0 and <=260 } && text is { Length: >0 and <=1024 }
        && move is { Length: <=40 } && line is { Length: <=180 }
        && (move.Length > 0 || line.Length > 0)
        && (moment==null || moment.Fits(move,line))
        && (sheet==null || game==edition && moment!=null && SheetFits(sheet))
        && (game=="tug" && move==RopePull.Invent ? moment!=null && pull?.Valid()==true : pull==null)
        && (track==null || (game=="sports" && moment==null && track.Length<=2 && track.Trim('1','2').Length==0));
}

// The public HTML server only sees the room. Both the reader and the host
// resolve card ids under a sibling directory. No game-supplied paths.
internal sealed class GameCardBook
{
    private readonly string _dir;
    private static readonly UTF8Encoding Text = new(false, true);
    internal GameCardBook(string root) => _dir = Path.Combine(Path.GetFullPath(root), "合玩信笺");
    internal static bool IsId(string id) => id != null && Guid.TryParseExact(id, "N", out _);
    internal static bool IsEdition(string edition) => edition is { Length:64 } && edition.All(Uri.IsHexDigit);
    private string CardFile(string id) => IsId(id) ? Path.Combine(_dir, id + ".json") : throw new ArgumentException();
    private bool Ready => Directory.Exists(_dir) && (File.GetAttributes(_dir) & FileAttributes.ReparsePoint) == 0;
    internal bool OnShelf
    {
        get
        {
            try {return Ready && Directory.EnumerateFiles(_dir,"*.json").Any();}
            catch {return false;}
        }
    }

    internal SharedGameCard? Read(string id)
    {
        try
        {
            if (!IsId(id) || !Ready) return null;
            var info = new FileInfo(CardFile(id));
            if (!info.Exists || info.Length is <= 0 or > 24576 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            string raw = File.ReadAllText(info.FullName, Text);
#if NETFRAMEWORK && !MONO
            var card = new JavaScriptSerializer { MaxJsonLength = 24576, RecursionLimit = 6 }.Deserialize<SharedGameCard>(raw);
#else
            var card = JsonSerializer.Deserialize<SharedGameCard>(raw);
#endif
            return card != null && card.id == id && card.Valid() ? card : null;
        }
        catch { return null; }
    }

    internal IEnumerable<SharedGameCard> Recent(string? game = null)
    {
        if (!Ready) yield break;
        foreach (var f in new DirectoryInfo(_dir).EnumerateFiles("*.json").OrderByDescending(f=>f.LastWriteTimeUtc))
            if (Read(Path.GetFileNameWithoutExtension(f.Name)) is { } card && (game == null || card.game == game))
                yield return card;
    }

    internal string? RestoreSheet(string edition,string id)
    {
        var card=Read(id);
        return card!=null && card.game==edition && card.edition==edition ? card.sheet : null;
    }

#if NETFRAMEWORK && !MONO
    internal bool Store(SharedGameCard card)
    {
        if (!card.Valid()) return false;
        Directory.CreateDirectory(_dir);
        if (!Ready) return false;
        string file = CardFile(card.id);
        string tmp = file + ".writing";
        byte[] data = Text.GetBytes(new JavaScriptSerializer().Serialize(card));
        if (data.Length > 24576) return false;
        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(data, 0, data.Length);
        File.Move(tmp, file);
        return true;
    }
    internal bool Discard(string game, string id)
    {
        if (Read(id)?.game != game) return false;
        File.Delete(CardFile(id));
        return true;
    }
#endif
}
