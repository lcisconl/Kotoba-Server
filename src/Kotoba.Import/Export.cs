using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kotoba.Import;

/// <summary>One word as exported (CSV / Anki).</summary>
public sealed record ExportWord(
    long WordId,
    string Lemma,
    string Reading,
    string Pos,
    string? Level,
    string Meaning,
    string? Example,
    string? Translation,
    IReadOnlyList<string> Tags);

public static class CsvExporter
{
    /// <summary>UTF-8 with BOM (Excel opens it as UTF-8): lemma, reading, pos, level, meaning, example, translation, tags.</summary>
    public static byte[] Write(IEnumerable<ExportWord> words)
    {
        var sb = new StringBuilder();
        sb.Append("lemma,reading,pos,level,meaning,example,translation,tags\r\n");
        foreach (var w in words)
        {
            sb.Append(Field(w.Lemma)).Append(',').Append(Field(w.Reading)).Append(',').Append(Field(w.Pos)).Append(',')
              .Append(Field(w.Level)).Append(',').Append(Field(w.Meaning)).Append(',').Append(Field(w.Example)).Append(',')
              .Append(Field(w.Translation)).Append(',').Append(Field(string.Join(' ', w.Tags))).Append("\r\n");
        }
        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        return [.. bom, .. body];
    }

    private static string Field(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        // Neutralize spreadsheet formula injection.
        if (v[0] is '=' or '+' or '-' or '@') v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }
}

/// <summary>
/// Writes an Anki .apkg (legacy collection.anki2, schema 11) the way genanki does: one "Kotoba"
/// note type with a recognition (日→中) and a recall (中→日) card template, a stable deck id, and
/// note GUIDs = genanki guid_for(wordId) so re-imports update existing notes.
/// </summary>
public static class AnkiPackageWriter
{
    public const long ModelId = 1733120000101;
    public const long DeckId = 1733120000202;
    private const string DeckName = "Kotoba 生词本";

    private static readonly char[] Base91 =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&()*+,-./:;<=>?@[]^_`{|}~".ToCharArray();

    /// <summary>genanki.guid_for(*values).</summary>
    public static string GuidFor(params object[] values)
    {
        var s = string.Join("__", values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(s));
        ulong n = 0;
        for (var i = 0; i < 8; i++) n = (n << 8) | hash[i];
        var sb = new StringBuilder();
        while (n > 0)
        {
            sb.Insert(0, Base91[n % (ulong)Base91.Length]);
            n /= (ulong)Base91.Length;
        }
        return sb.ToString();
    }

    private const string Css = """
        .card { font-family: "Hiragino Sans", "Noto Sans CJK JP", "Yu Gothic", sans-serif; font-size: 22px; text-align: center; color: #1f1d1a; background: #fbfaf7; }
        .word { font-size: 40px; margin: 12px 0; }
        .reading { color: #6b655c; font-size: 20px; }
        .meaning { font-size: 22px; margin: 10px 0; }
        .example { font-size: 18px; color: #3a3631; margin-top: 14px; }
        .translation { font-size: 16px; color: #8f897f; }
        """;

    public static byte[] Write(IReadOnlyList<ExportWord> words, DateTimeOffset now)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kotoba-apkg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "collection.anki2");
        try
        {
            var ts = now.ToUnixTimeSeconds();
            var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            using (var db = new SqliteConnection(cs))
            {
                db.Open();
                Exec(db, Schema);
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "insert into col values (null, @crt, @mod, @scm, 11, 0, 0, 0, @conf, @models, @decks, @dconf, '{}')";
                    cmd.Parameters.AddWithValue("@crt", 1411124400);
                    cmd.Parameters.AddWithValue("@mod", now.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("@scm", now.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("@conf", ConfJson);
                    cmd.Parameters.AddWithValue("@models", ModelsJson(ts));
                    cmd.Parameters.AddWithValue("@decks", DecksJson());
                    cmd.Parameters.AddWithValue("@dconf", DconfJson);
                    cmd.ExecuteNonQuery();
                }
                using var tx = db.BeginTransaction();
                var baseId = now.ToUnixTimeMilliseconds();
                var noteIdx = 0;
                foreach (var w in words)
                {
                    var noteId = baseId + noteIdx * 3;
                    var fields = new[] { w.Lemma, w.Reading, w.Meaning, w.Example ?? "", w.Translation ?? "" }.Select(Html);
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "insert into notes values (@id, @guid, @mid, @mod, -1, @tags, @flds, @sfld, 0, 0, '')";
                        cmd.Parameters.AddWithValue("@id", noteId);
                        cmd.Parameters.AddWithValue("@guid", GuidFor(w.WordId));
                        cmd.Parameters.AddWithValue("@mid", ModelId);
                        cmd.Parameters.AddWithValue("@mod", ts);
                        cmd.Parameters.AddWithValue("@tags", w.Tags.Count == 0 ? "" : " " + string.Join(' ', w.Tags.Select(t => t.Replace(' ', '_'))) + " ");
                        cmd.Parameters.AddWithValue("@flds", string.Join('\u001f', fields));
                        cmd.Parameters.AddWithValue("@sfld", w.Lemma);
                        cmd.ExecuteNonQuery();
                    }
                    for (var ord = 0; ord < 2; ord++)
                    {
                        using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "insert into cards values (@id, @nid, @did, @ord, @mod, -1, 0, 0, @due, 0, 0, 0, 0, 0, 0, 0, 0, '')";
                        cmd.Parameters.AddWithValue("@id", noteId + 1 + ord);
                        cmd.Parameters.AddWithValue("@nid", noteId);
                        cmd.Parameters.AddWithValue("@did", DeckId);
                        cmd.Parameters.AddWithValue("@ord", ord);
                        cmd.Parameters.AddWithValue("@mod", ts);
                        cmd.Parameters.AddWithValue("@due", noteIdx + 1);
                        cmd.ExecuteNonQuery();
                    }
                    noteIdx++;
                }
                tx.Commit();
            }
            SqliteConnection.ClearAllPools();

            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntryFromFile(dbPath, "collection.anki2", CompressionLevel.Optimal);
                var media = zip.CreateEntry("media");
                using var s = media.Open();
                s.Write("{}"u8);
            }
            return ms.ToArray();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string Html(string s) => System.Net.WebUtility.HtmlEncode(s).Replace("\n", "<br>", StringComparison.Ordinal);

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string ModelsJson(long ts)
    {
        object Field(string name, int ord) => new { name, ord, font = "Liberation Sans", media = Array.Empty<string>(), rtl = false, size = 20, sticky = false };
        object Tmpl(string name, int ord, string q, string a) => new { name, ord, qfmt = q, afmt = a, bafmt = "", bqfmt = "", bfont = "", bsize = 0, did = (long?)null };
        var model = new Dictionary<string, object?>
        {
            ["css"] = Css,
            ["did"] = DeckId,
            ["flds"] = new[] { Field("Word", 0), Field("Reading", 1), Field("Meaning", 2), Field("Example", 3), Field("Translation", 4) },
            ["id"] = ModelId.ToString(CultureInfo.InvariantCulture),
            ["latexPost"] = "\\end{document}",
            ["latexPre"] = "\\documentclass[12pt]{article}\n\\special{papersize=3in,5in}\n\\usepackage[utf8]{inputenc}\n\\usepackage{amssymb,amsmath}\n\\pagestyle{empty}\n\\setlength{\\parindent}{0in}\n\\begin{document}\n",
            ["latexsvg"] = false,
            ["mod"] = ts,
            ["name"] = "Kotoba",
            ["req"] = new object[] { new object[] { 0, "all", new[] { 0 } }, new object[] { 1, "all", new[] { 2 } } },
            ["sortf"] = 0,
            ["tags"] = Array.Empty<string>(),
            ["tmpls"] = new[]
            {
                Tmpl("认读（日→中）", 0,
                    "<div class=\"word\">{{Word}}</div>",
                    "{{FrontSide}}<hr id=\"answer\"><div class=\"reading\">{{Reading}}</div><div class=\"meaning\">{{Meaning}}</div><div class=\"example\">{{Example}}</div><div class=\"translation\">{{Translation}}</div>"),
                Tmpl("回忆（中→日）", 1,
                    "<div class=\"meaning\">{{Meaning}}</div>",
                    "{{FrontSide}}<hr id=\"answer\"><div class=\"word\">{{Word}}</div><div class=\"reading\">{{Reading}}</div><div class=\"example\">{{Example}}</div><div class=\"translation\">{{Translation}}</div>"),
            },
            ["type"] = 0,
            ["usn"] = -1,
            ["vers"] = Array.Empty<string>(),
        };
        return JsonSerializer.Serialize(new Dictionary<string, object> { [ModelId.ToString(CultureInfo.InvariantCulture)] = model });
    }

    private static string DecksJson()
    {
        object Deck(long id, string name) => new
        {
            collapsed = false, conf = 1, desc = "", dyn = 0, extendNew = 0, extendRev = 50, id,
            lrnToday = new[] { 163, 2 }, mod = 1425278051, name, newToday = new[] { 163, 2 },
            revToday = new[] { 163, 0 }, timeToday = new[] { 163, 23598 }, usn = -1,
        };
        return JsonSerializer.Serialize(new Dictionary<string, object> { ["1"] = Deck(1, "Default"), [DeckId.ToString(CultureInfo.InvariantCulture)] = Deck(DeckId, DeckName) });
    }

    private const string ConfJson = """{"activeDecks":[1],"addToCur":true,"collapseTime":1200,"curDeck":1,"curModel":"1425279151691","dueCounts":true,"estTimes":true,"newBury":true,"newSpread":0,"nextPos":1,"sortBackwards":false,"sortType":"noteFld","timeLim":0}""";

    private const string DconfJson = """{"1":{"autoplay":true,"id":1,"lapse":{"delays":[10],"leechAction":0,"leechFails":8,"minInt":1,"mult":0},"maxTaken":60,"mod":0,"name":"Default","new":{"bury":true,"delays":[1,10],"initialFactor":2500,"ints":[1,4,7],"order":1,"perDay":20,"separate":true},"replayq":true,"rev":{"bury":true,"ease4":1.3,"fuzz":0.05,"ivlFct":1,"maxIvl":36500,"minSpace":1,"perDay":100},"timer":0,"usn":0}}""";

    private const string Schema = """
        CREATE TABLE col (id integer primary key, crt integer not null, mod integer not null, scm integer not null, ver integer not null, dty integer not null, usn integer not null, ls integer not null, conf text not null, models text not null, decks text not null, dconf text not null, tags text not null);
        CREATE TABLE notes (id integer primary key, guid text not null, mid integer not null, mod integer not null, usn integer not null, tags text not null, flds text not null, sfld integer not null, csum integer not null, flags integer not null, data text not null);
        CREATE TABLE cards (id integer primary key, nid integer not null, did integer not null, ord integer not null, mod integer not null, usn integer not null, type integer not null, queue integer not null, due integer not null, ivl integer not null, factor integer not null, reps integer not null, lapses integer not null, left integer not null, odue integer not null, odid integer not null, flags integer not null, data text not null);
        CREATE TABLE revlog (id integer primary key, cid integer not null, usn integer not null, ease integer not null, ivl integer not null, lastIvl integer not null, factor integer not null, time integer not null, type integer not null);
        CREATE TABLE graves (usn integer not null, oid integer not null, type integer not null);
        CREATE INDEX ix_notes_usn on notes (usn);
        CREATE INDEX ix_cards_usn on cards (usn);
        CREATE INDEX ix_revlog_usn on revlog (usn);
        CREATE INDEX ix_cards_nid on cards (nid);
        CREATE INDEX ix_cards_sched on cards (did, queue, due);
        CREATE INDEX ix_revlog_cid on revlog (cid);
        CREATE INDEX ix_notes_csum on notes (csum);
        """;
}
