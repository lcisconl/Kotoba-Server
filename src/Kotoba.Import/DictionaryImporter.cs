using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using ZstdSharp;

namespace Kotoba.Import;

public sealed record ImportStep(string Name, int Rows, TimeSpan Duration);

public sealed record ImportReport(IReadOnlyList<ImportStep> Steps, string? LevelModelSummary);

/// <summary>
/// Loads every provisioned dataset into the dictionary tables (owner connection, binary COPY,
/// truncate-and-reload inside one transaction per table, so re-runs are idempotent).
/// </summary>
public sealed partial class DictionaryImporter(DataPaths paths, ILogger<DictionaryImporter> log)
{
    public static readonly string[] Datasets = ["wordfreq", "kanji", "jmdict", "wiktionary", "pitch", "tatoeba", "grammar"];

    private readonly List<ImportStep> _steps = [];
    private Dictionary<string, double>? _zipf;
    private Dictionary<string, (int? Grade, int? Freq)>? _kanjiInfo;

    public async Task<ImportReport> ImportAsync(string ownerConnectionString, ITextAnalyzer? analyzer, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        bool Want(string d) => only is null || only.Count == 0 || only.Contains("all") || only.Contains(d);
        await using var conn = new NpgsqlConnection(ownerConnectionString);
        await conn.OpenAsync(ct);
        string? summary = null;

        if (Want("wordfreq")) await ImportWordfreqAsync(conn, ct);
        if (Want("kanji")) await ImportKanjiAsync(conn, ct);
        if (Want("jmdict")) summary = await ImportJmdictAsync(conn, ct);
        if (Want("wiktionary")) await ImportWiktionaryAsync(conn, ct);
        if (Want("pitch")) await ImportPitchAsync(conn, ct);
        if (Want("tatoeba"))
        {
            if (analyzer is null) log.LogWarning("Skipping Tatoeba: no tokenizer available");
            else await ImportTatoebaAsync(conn, analyzer, ct);
        }
        await SetMetaAsync(conn, "dictionary_imported_at", JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow, steps = _steps.Select(s => new { s.Name, s.Rows }) }), ct);
        return new ImportReport(_steps, summary);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private async Task<int> ReplaceTableAsync(NpgsqlConnection conn, string table, string columns, Func<NpgsqlBinaryImporter, int> write, CancellationToken ct, bool cascade = false)
    {
        var sw = Stopwatch.StartNew();
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand($"truncate {table}{(cascade ? " cascade" : "")}", conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
        int rows;
        await using (var importer = await conn.BeginBinaryImportAsync($"copy {table} ({columns}) from stdin (format binary)", ct))
        {
            rows = write(importer);
            await importer.CompleteAsync(ct);
        }
        await tx.CommitAsync(ct);
        _steps.Add(new ImportStep(table, rows, sw.Elapsed));
        log.LogInformation("{Table}: {Rows} rows in {Seconds:F1} s", table, rows, sw.Elapsed.TotalSeconds);
        return rows;
    }

    private static async Task SetMetaAsync(NpgsqlConnection conn, string key, string json, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            insert into app_meta (key, value, updated_at) values (@k, @v, now())
            on conflict (key) do update set value = excluded.value, updated_at = now()
            """, conn);
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Jsonb) { Value = json });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void WriteNullable<T>(NpgsqlBinaryImporter imp, T? value, NpgsqlDbType type) where T : struct
    {
        if (value is { } v) imp.Write(v, type);
        else imp.WriteNull();
    }

    private static void WriteNullable(NpgsqlBinaryImporter imp, string? value, NpgsqlDbType type)
    {
        if (value is null) imp.WriteNull();
        else imp.Write(value, type);
    }

    private static Stream OpenBz2(string path) => BZip2Stream.Create(File.OpenRead(path), CompressionMode.Decompress, decompressConcatenated: true);

    // ---- wordfreq -------------------------------------------------------------------------

    private Dictionary<string, double> Zipf()
    {
        if (_zipf is not null) return _zipf;
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (w, z) in WordfreqReader.Read(paths.Wordfreq)) map.TryAdd(w, z);
        return _zipf = map;
    }

    private async Task ImportWordfreqAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var map = Zipf();
        await ReplaceTableAsync(conn, "word_freq", "word, zipf", imp =>
        {
            foreach (var (w, z) in map)
            {
                imp.StartRow();
                imp.Write(w, NpgsqlDbType.Text);
                imp.Write(z, NpgsqlDbType.Double);
            }
            return map.Count;
        }, ct);
    }

    private double? ZipfOf(string word)
    {
        var map = Zipf();
        if (map.TryGetValue(word, out var z)) return z;
        var nfkc = word.Normalize(NormalizationForm.FormKC);
        return map.TryGetValue(nfkc, out z) ? z : null;
    }

    // ---- Tomoshi --------------------------------------------------------------------------

    private string EnsureTomoshiDb()
    {
        if (File.Exists(paths.TomoshiDb) && new FileInfo(paths.TomoshiDb).Length > 100_000_000) return paths.TomoshiDb;
        Directory.CreateDirectory(Path.GetDirectoryName(paths.TomoshiDb)!);
        log.LogInformation("Decompressing Tomoshi to {Path}", paths.TomoshiDb);
        var tmp = paths.TomoshiDb + ".tmp";
        using (var input = File.OpenRead(paths.TomoshiZst))
        using (var z = new DecompressionStream(input))
        using (var output = File.Create(tmp))
        {
            z.CopyTo(output);
        }
        File.Move(tmp, paths.TomoshiDb, overwrite: true);
        return paths.TomoshiDb;
    }

    private SqliteConnection OpenTomoshi()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = EnsureTomoshiDb(), Mode = SqliteOpenMode.ReadOnly }.ToString());
        c.Open();
        return c;
    }

    // ---- kanji ----------------------------------------------------------------------------

    private Dictionary<string, (int? Grade, int? Freq)> KanjiInfo()
    {
        if (_kanjiInfo is not null) return _kanjiInfo;
        var map = new Dictionary<string, (int?, int?)>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(paths.Kanjidic));
        foreach (var c in doc.RootElement.GetProperty("characters").EnumerateArray())
        {
            var misc = c.GetProperty("misc");
            map[c.GetProperty("literal").GetString()!] = (IntOrNull(misc, "grade"), IntOrNull(misc, "frequency"));
        }
        return _kanjiInfo = map;
    }

    private static int? IntOrNull(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private async Task ImportKanjiAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var radicals = new Dictionary<string, string[]>(StringComparer.Ordinal);
        using (var krad = JsonDocument.Parse(File.ReadAllBytes(paths.Kradfile)))
        {
            foreach (var p in krad.RootElement.GetProperty("kanji").EnumerateObject())
                radicals[p.Name] = p.Value.EnumerateArray().Select(x => x.GetString()!).ToArray();
        }
        var zhGloss = new Dictionary<string, string[]>(StringComparer.Ordinal);
        using (var tomoshi = OpenTomoshi())
        using (var cmd = tomoshi.CreateCommand())
        {
            cmd.CommandText = "select literal, zho from kanji_gloss";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try { zhGloss[r.GetString(0)] = JsonSerializer.Deserialize<string[]>(r.GetString(1)) ?? []; }
                catch (JsonException) { }
            }
        }

        using var doc = JsonDocument.Parse(File.ReadAllBytes(paths.Kanjidic));
        var chars = doc.RootElement.GetProperty("characters").EnumerateArray().ToList();
        await ReplaceTableAsync(conn, "kanji", "literal, on_yomi, kun_yomi, meanings, grade, strokes, freq, jlpt_old, radicals", imp =>
        {
            foreach (var c in chars)
            {
                var literal = c.GetProperty("literal").GetString()!;
                var on = new List<string>();
                var kun = new List<string>();
                var meanings = new List<string>();
                if (c.TryGetProperty("readingMeaning", out var rm) && rm.ValueKind == JsonValueKind.Object)
                {
                    foreach (var g in rm.GetProperty("groups").EnumerateArray())
                    {
                        foreach (var rd in g.GetProperty("readings").EnumerateArray())
                        {
                            var type = rd.GetProperty("type").GetString();
                            var value = rd.GetProperty("value").GetString()!;
                            if (type == "ja_on") on.Add(value);
                            else if (type == "ja_kun") kun.Add(value);
                        }
                        foreach (var m in g.GetProperty("meanings").EnumerateArray())
                            if (m.GetProperty("lang").GetString() == "en") meanings.Add(m.GetProperty("value").GetString()!);
                    }
                }
                // Chinese glosses from Tomoshi first (users are Chinese speakers), English as fallback.
                if (zhGloss.TryGetValue(literal, out var zh) && zh.Length > 0) meanings = [.. zh];
                var misc = c.GetProperty("misc");
                int? strokes = misc.TryGetProperty("strokeCounts", out var sc) && sc.GetArrayLength() > 0 ? sc[0].GetInt32() : null;
                imp.StartRow();
                imp.Write(literal, NpgsqlDbType.Text);
                imp.Write(on.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
                imp.Write(kun.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
                imp.Write(meanings.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
                WriteNullable(imp, IntOrNull(misc, "grade"), NpgsqlDbType.Integer);
                WriteNullable(imp, strokes, NpgsqlDbType.Integer);
                WriteNullable(imp, IntOrNull(misc, "frequency"), NpgsqlDbType.Integer);
                WriteNullable(imp, IntOrNull(misc, "jlptLevel"), NpgsqlDbType.Integer);
                imp.Write(radicals.GetValueOrDefault(literal) ?? [], NpgsqlDbType.Array | NpgsqlDbType.Text);
            }
            return chars.Count;
        }, ct);
    }

    // ---- JLPT -----------------------------------------------------------------------------

    private sealed record JlptRow(int JmdictId, JlptLevel Level, string Kana, string? Kanji);

    private List<JlptRow> ReadJlpt()
    {
        var rows = new List<JlptRow>();
        for (var n = 5; n >= 1; n--)
        {
            var level = (JlptLevel)(5 - n);
            foreach (var line in File.ReadLines(paths.Jlpt(n)).Skip(1))
            {
                var cols = ParseCsvLine(line);
                if (cols.Count < 3 || !int.TryParse(cols[0], out var id)) continue;
                rows.Add(new JlptRow(id, level, cols[1], string.IsNullOrWhiteSpace(cols[2]) ? null : cols[2]));
            }
        }
        return rows;
    }

    internal static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { result.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        result.Add(sb.ToString());
        return result;
    }

    // ---- JMdict + Tomoshi + JLPT + level model ---------------------------------------------

    private sealed class Entry
    {
        public int Id;
        public string[] Kanji = [];
        public string[] Kana = [];
        public bool Common;
        public List<(string[] Pos, string[] En)> Senses = [];
        public List<string[]> Zh = [];
        public JlptLevel? Listed;
        public LevelFeatures Features = null!;
        public double? Zipf;
        public int? FreqRank;
    }

    private LevelFeatures FeaturesOf(Entry e)
    {
        double? zipf = null;
        foreach (var form in e.Kanji.Concat(e.Kana))
        {
            var z = ZipfOf(form);
            if (z is { } v && (zipf is null || v > zipf)) zipf = v;
        }
        e.Zipf = zipf;
        var head = e.Kanji.FirstOrDefault();
        var kanjiInfo = KanjiInfo();
        var kanjiCount = 0;
        double maxGrade = 0, maxFreq = 0;
        var nonJoyo = false;
        if (head is not null)
        {
            foreach (var ch in EnumerateKanji(head))
            {
                kanjiCount++;
                var (grade, freq) = kanjiInfo.TryGetValue(ch, out var info) ? info : (null, null);
                double g = grade switch { null => 10, <= 6 => grade.Value, 8 => 7, _ => 9 };
                if (grade is null or >= 9) nonJoyo = true;
                maxGrade = Math.Max(maxGrade, g);
                maxFreq = Math.Max(maxFreq, (freq ?? 3000) / 1000.0);
            }
        }
        return new LevelFeatures(zipf ?? 0, zipf is not null, e.Common, kanjiCount, maxGrade, nonJoyo, maxFreq,
            e.Kana.FirstOrDefault()?.Length ?? 0, kanjiCount == 0, e.FreqRank);
    }

    public static IEnumerable<string> EnumerateKanji(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length)
            {
                yield return s.Substring(i, 2);
                i++;
            }
            else if (KanaUtil.IsKanjiLike(s[i]) && s[i] != '々') yield return s[i].ToString();
        }
    }

    private async Task<string> ImportJmdictAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var entries = new List<Entry>(220_000);
        using (var doc = JsonDocument.Parse(File.OpenRead(paths.Jmdict)))
        {
            foreach (var w in doc.RootElement.GetProperty("words").EnumerateArray())
            {
                var e = new Entry { Id = int.Parse(w.GetProperty("id").GetString()!, CultureInfo.InvariantCulture) };
                e.Kanji = w.GetProperty("kanji").EnumerateArray().Select(k => k.GetProperty("text").GetString()!).ToArray();
                e.Kana = w.GetProperty("kana").EnumerateArray().Select(k => k.GetProperty("text").GetString()!).ToArray();
                e.Common = w.GetProperty("kanji").EnumerateArray().Any(k => k.GetProperty("common").GetBoolean())
                    || w.GetProperty("kana").EnumerateArray().Any(k => k.GetProperty("common").GetBoolean());
                foreach (var s in w.GetProperty("sense").EnumerateArray())
                {
                    var pos = s.GetProperty("partOfSpeech").EnumerateArray().Select(p => p.GetString()!).ToArray();
                    var en = s.GetProperty("gloss").EnumerateArray().Select(g => g.GetProperty("text").GetString()!).ToArray();
                    e.Senses.Add((pos, en));
                }
                entries.Add(e);
            }
        }
        log.LogInformation("JMdict: {Count} entries parsed in {Seconds:F1} s", entries.Count, sw.Elapsed.TotalSeconds);
        var byId = entries.ToDictionary(e => e.Id);

        // Tomoshi Chinese glosses per sense, and the frequency rank derived from JMdict priorities.
        using (var tomoshi = OpenTomoshi())
        {
            using (var cmd = tomoshi.CreateCommand())
            {
                cmd.CommandText = "select entry_id, data from zh_defs";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!int.TryParse(r.GetString(0), out var id) || !byId.TryGetValue(id, out var e)) continue;
                    e.Zh = ParseTomoshiSenses(r.GetString(1), e.Senses.Count);
                }
            }
            using (var cmd = tomoshi.CreateCommand())
            {
                cmd.CommandText = "select entry_id, rank from freq_rank";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    if (int.TryParse(r.GetString(0), out var id) && byId.TryGetValue(id, out var e)) e.FreqRank = r.GetInt32(1);
            }
        }

        var jlpt = ReadJlpt();
        foreach (var row in jlpt)
        {
            if (!byId.TryGetValue(row.JmdictId, out var e)) continue;
            if (e.Listed is null || row.Level < e.Listed) e.Listed = row.Level;
        }

        foreach (var e in entries) e.Features = FeaturesOf(e);

        // Level model: train on 80 % of the listed words, report on the held-out 20 %, then refit on all.
        var listed = entries.Where(e => e.Listed is not null).ToList();
        // JMdict ids mostly end in 0, so hash the id for a deterministic 80/20 split.
        static bool HeldOut(int id) => (uint)(id * 2654435761u) % 5 == 0;
        var train = listed.Where(e => !HeldOut(e.Id)).Select(e => (e.Features, (int)e.Listed!.Value)).ToList();
        var test = listed.Where(e => HeldOut(e.Id)).ToList();
        var evalModel = LevelModel.Fit(train);
        var confusion = new int[5, 6];
        int exact = 0, withinOne = 0;
        foreach (var e in test)
        {
            var predicted = evalModel.LevelOf(evalModel.Score(e.Features));
            confusion[(int)e.Listed!.Value, (int)predicted]++;
            var diff = Math.Abs((int)predicted - (int)e.Listed.Value);
            if (diff == 0) exact++;
            if (diff <= 1) withinOne++;
        }
        var model = LevelModel.Fit(listed.Select(e => (e.Features, (int)e.Listed!.Value)).ToList());
        var summary = new StringBuilder();
        summary.AppendLine(CultureInfo.InvariantCulture, $"level model: {listed.Count} listed words; held-out {test.Count}: exact {100.0 * exact / Math.Max(1, test.Count):F1}%, within one level {100.0 * withinOne / Math.Max(1, test.Count):F1}%");
        summary.AppendLine("confusion (rows = JLPT N5..N1, cols = predicted N5..N1,beyond):");
        for (var i = 0; i < 5; i++)
            summary.AppendLine(string.Join(" ", Enumerable.Range(0, 6).Select(j => confusion[i, j].ToString(CultureInfo.InvariantCulture).PadLeft(5))));
        summary.AppendLine(CultureInfo.InvariantCulture, $"cuts: {string.Join(", ", model.Cuts.Select(c => c.ToString("F3", CultureInfo.InvariantCulture)))}");
        var predictedUnlisted = entries.Where(e => e.Listed is null).GroupBy(e => model.LevelOf(model.Score(e.Features))).OrderBy(g => g.Key).Select(g => $"{Wire.Name(g.Key)}={g.Count()}");
        summary.AppendLine("unlisted entries by estimated level: " + string.Join(", ", predictedUnlisted));
        summary.Append("coefficients: ").Append(string.Join(", ", model.FeatureNames.Zip(model.Coefficients, (n, c) => $"{n}={c:F3}")));
        log.LogInformation("{Summary}", summary.ToString());
        await SetMetaAsync(conn, "level_model", JsonSerializer.Serialize(model), ct);

        var rankByZipf = entries.Where(e => e.FreqRank is null && e.Zipf is not null)
            .OrderByDescending(e => e.Zipf).Select((e, i) => (e, i)).ToDictionary(x => x.e.Id, x => 30_000 + x.i);

        await ReplaceTableAsync(conn, "dict_entries",
            "jmdict_id, kanji, kana, common, senses, level, level_estimated, difficulty_score, freq_zipf, freq_rank", imp =>
            {
                foreach (var e in entries)
                {
                    var score = model.Score(e.Features);
                    var level = e.Listed ?? model.LevelOf(score);
                    var senses = e.Senses.Select((s, i) => new DictSense(s.Pos, s.En, i < e.Zh.Count ? e.Zh[i] : [])).ToList();
                    imp.StartRow();
                    imp.Write(e.Id, NpgsqlDbType.Integer);
                    imp.Write(e.Kanji, NpgsqlDbType.Array | NpgsqlDbType.Text);
                    imp.Write(e.Kana, NpgsqlDbType.Array | NpgsqlDbType.Text);
                    imp.Write(e.Common, NpgsqlDbType.Boolean);
                    imp.Write(JsonSerializer.Serialize(senses, KotobaJson.Options), NpgsqlDbType.Jsonb);
                    imp.Write(Wire.Name(level), NpgsqlDbType.Text);
                    imp.Write(e.Listed is null, NpgsqlDbType.Boolean);
                    imp.Write(model.DifficultyScore(score, e.Listed), NpgsqlDbType.Double);
                    WriteNullable(imp, e.Zipf, NpgsqlDbType.Double);
                    WriteNullable(imp, e.FreqRank ?? (rankByZipf.TryGetValue(e.Id, out var rk) ? rk : null), NpgsqlDbType.Integer);
                }
                return entries.Count;
            }, ct, cascade: true);

        await ReplaceTableAsync(conn, "dict_headwords", "headword, jmdict_id, is_kana", imp =>
        {
            var n = 0;
            foreach (var e in entries)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var k in e.Kanji)
                {
                    if (!seen.Add(k)) continue;
                    imp.StartRow(); imp.Write(k, NpgsqlDbType.Text); imp.Write(e.Id, NpgsqlDbType.Integer); imp.Write(false, NpgsqlDbType.Boolean); n++;
                }
                foreach (var k in e.Kana)
                {
                    var h = KanaUtil.ToHiragana(k);
                    foreach (var form in new[] { k, h })
                    {
                        if (!seen.Add(form)) continue;
                        imp.StartRow(); imp.Write(form, NpgsqlDbType.Text); imp.Write(e.Id, NpgsqlDbType.Integer); imp.Write(true, NpgsqlDbType.Boolean); n++;
                    }
                }
            }
            return n;
        }, ct);

        await ReplaceTableAsync(conn, "jlpt_words", "jmdict_id, level, kanji, kana", imp =>
        {
            var n = 0;
            foreach (var g in jlpt.Where(r => byId.ContainsKey(r.JmdictId)).GroupBy(r => r.JmdictId))
            {
                var best = g.OrderBy(r => r.Level).First();
                imp.StartRow();
                imp.Write(best.JmdictId, NpgsqlDbType.Integer);
                imp.Write(Wire.Name(best.Level), NpgsqlDbType.Text);
                WriteNullable(imp, best.Kanji, NpgsqlDbType.Text);
                imp.Write(best.Kana, NpgsqlDbType.Text);
                n++;
            }
            return n;
        }, ct);
        return summary.ToString();
    }

    internal static List<string[]> ParseTomoshiSenses(string json, int senseCount)
    {
        var result = new List<string[]>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("senses", out var senses) || senses.ValueKind != JsonValueKind.Object) return result;
        for (var i = 0; i < senseCount; i++)
        {
            if (!senses.TryGetProperty(i.ToString(CultureInfo.InvariantCulture), out var s) || !s.TryGetProperty("glosses", out var glosses))
            {
                result.Add([]);
                continue;
            }
            var list = new List<string>();
            foreach (var g in glosses.EnumerateArray())
            {
                var text = g.TryGetProperty("text", out var t) ? t.GetString() : null;
                if (string.IsNullOrWhiteSpace(text)) continue;
                foreach (var part in text.Split(['；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (!list.Contains(part)) list.Add(part);
            }
            result.Add([.. list]);
        }
        return result;
    }

    // ---- Wiktionary (Chinese edition, Japanese entries) ------------------------------------

    [GeneratedRegex(@"^(?<word>[^\n【]*)【(?<reading>[^】]+)】\s*\n?")]
    private static partial Regex WiktReadingPrefix();

    private static readonly Dictionary<string, string> WiktPos = new(StringComparer.Ordinal)
    {
        ["noun"] = "名词", ["verb"] = "动词", ["adj"] = "形容词", ["adj_noun"] = "形容动词", ["adv"] = "副词",
        ["name"] = "专有名词", ["pron"] = "代词", ["particle"] = "助词", ["suffix"] = "后缀", ["prefix"] = "前缀",
        ["intj"] = "感叹词", ["conj"] = "连词", ["phrase"] = "短语", ["proverb"] = "谚语", ["classifier"] = "量词",
        ["adnominal"] = "连体词",
    };

    private async Task ImportWiktionaryAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var rows = new List<(string Word, string[] Readings, string Pos, string[] Glosses)>();
        foreach (var line in File.ReadLines(paths.Wiktionary))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            if (o.TryGetProperty("lang_code", out var lc) && lc.GetString() != "ja") continue;
            var word = o.GetProperty("word").GetString();
            if (string.IsNullOrWhiteSpace(word)) continue;
            var pos = o.TryGetProperty("pos", out var p) ? p.GetString() ?? "" : "";
            if (pos is "romanization" or "soft-redirect" or "character" or "syllable" or "symbol" or "punct") continue;
            var readings = new List<string>();
            if (o.TryGetProperty("forms", out var forms))
            {
                foreach (var f in forms.EnumerateArray())
                {
                    if (f.TryGetProperty("ruby", out var ruby) && f.TryGetProperty("tags", out var tags) && tags.EnumerateArray().Any(t => t.GetString() == "canonical"))
                    {
                        var r = string.Concat(ruby.EnumerateArray().Select(x => x[1].GetString()));
                        var form = f.GetProperty("form").GetString() ?? "";
                        // Ruby covers only the kanji; append the kana tail of the canonical form.
                        var tail = new string(form.Reverse().TakeWhile(c => KanaUtil.IsKana(c)).Reverse().ToArray());
                        if (r.Length > 0) readings.Add(KanaUtil.ToHiragana(r + tail).Replace("する", "", StringComparison.Ordinal));
                    }
                }
            }
            var glosses = new List<string>();
            foreach (var s in o.GetProperty("senses").EnumerateArray())
            {
                if (s.TryGetProperty("tags", out var stags) && stags.EnumerateArray().Any(t => t.GetString() is "form-of" or "alt-of")) continue;
                if (!s.TryGetProperty("glosses", out var gl) || gl.GetArrayLength() == 0) continue;
                var g = gl[gl.GetArrayLength() - 1].GetString() ?? "";
                var m = WiktReadingPrefix().Match(g);
                if (m.Success)
                {
                    readings.Add(KanaUtil.ToHiragana(m.Groups["reading"].Value));
                    g = g[m.Length..];
                }
                g = g.Trim().TrimEnd('。').Trim();
                if (g.Length == 0 || g.Length > 120 || g == word) continue;
                if (!glosses.Contains(g)) glosses.Add(g);
            }
            if (glosses.Count == 0) continue;
            rows.Add((word, readings.Where(r => r.Length > 0).Distinct().ToArray(), WiktPos.GetValueOrDefault(pos, ""), glosses.Take(8).ToArray()));
        }
        await ReplaceTableAsync(conn, "wikt_entries", "word, readings, pos, glosses", imp =>
        {
            foreach (var (word, readings, pos, glosses) in rows)
            {
                imp.StartRow();
                imp.Write(word, NpgsqlDbType.Text);
                imp.Write(readings, NpgsqlDbType.Array | NpgsqlDbType.Text);
                imp.Write(pos, NpgsqlDbType.Text);
                imp.Write(glosses, NpgsqlDbType.Array | NpgsqlDbType.Text);
            }
            return rows.Count;
        }, ct);
    }

    // ---- Kanjium pitch accents ------------------------------------------------------------

    private async Task ImportPitchAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<(string, string), int[]>();
        foreach (var line in File.ReadLines(paths.Accents))
        {
            var cols = line.Split('\t');
            if (cols.Length < 3) continue;
            var accents = cols[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(a => int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1)
                .Where(v => v >= 0).ToArray();
            if (accents.Length == 0) continue;
            var reading = KanaUtil.ToHiragana(cols[1].Trim());
            foreach (var word in new[] { cols[0].Trim(), cols[0].Trim().Normalize(NormalizationForm.FormKC) }.Distinct())
                map.TryAdd((word, reading), accents);
        }
        await ReplaceTableAsync(conn, "pitch_accents", "word, reading, accents", imp =>
        {
            foreach (var ((word, reading), accents) in map)
            {
                imp.StartRow();
                imp.Write(word, NpgsqlDbType.Text);
                imp.Write(reading, NpgsqlDbType.Text);
                imp.Write(accents, NpgsqlDbType.Array | NpgsqlDbType.Integer);
            }
            return map.Count;
        }, ct);
    }

    // ---- Tatoeba --------------------------------------------------------------------------

    private static Dictionary<int, string> ReadSentences(Stream s)
    {
        var map = new Dictionary<int, string>();
        using var reader = new StreamReader(s, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            var cols = line.Split('\t', 3);
            if (cols.Length == 3 && int.TryParse(cols[0], out var id)) map[id] = cols[2];
        }
        return map;
    }

    private async Task ImportTatoebaAsync(NpgsqlConnection conn, ITextAnalyzer analyzer, CancellationToken ct)
    {
        Dictionary<int, string> jpn, cmn;
        using (var s = OpenBz2(paths.TatoebaJpn)) jpn = ReadSentences(s);
        using (var s = OpenBz2(paths.TatoebaCmn)) cmn = ReadSentences(s);
        var pairs = new Dictionary<int, (string Ja, string Zh)>();
        using (var s = OpenBz2(paths.TatoebaLinks))
        using (var reader = new StreamReader(s, Encoding.UTF8))
        {
            while (reader.ReadLine() is { } line)
            {
                var cols = line.Split('\t');
                if (cols.Length < 2 || !int.TryParse(cols[0], out var ja) || !int.TryParse(cols[1], out var zh)) continue;
                if (pairs.ContainsKey(ja) || !jpn.TryGetValue(ja, out var jaText) || !cmn.TryGetValue(zh, out var zhText)) continue;
                pairs[ja] = (jaText, zhText);
            }
        }
        await ReplaceTableAsync(conn, "tatoeba_pairs", "ja_id, ja, zh", imp =>
        {
            foreach (var (id, (ja, zh)) in pairs)
            {
                imp.StartRow();
                imp.Write(id, NpgsqlDbType.Integer);
                imp.Write(ja, NpgsqlDbType.Text);
                imp.Write(zh, NpgsqlDbType.Text);
            }
            return pairs.Count;
        }, ct);

        var index = new HashSet<(string, string, int)>();
        foreach (var (id, (ja, _)) in pairs)
        {
            foreach (var sentence in analyzer.Analyze(ja).Sentences)
            foreach (var chunk in sentence.Chunks)
            {
                if (!chunk.Clickable || chunk.Lemma is null) continue;
                index.Add((chunk.Lemma, chunk.Reading ?? "", id));
                if (chunk.Parts is { } parts)
                    foreach (var part in parts.Where(x => x.Clickable && x.Lemma is not null))
                        index.Add((part.Lemma!, part.Reading ?? "", id));
            }
        }
        await ReplaceTableAsync(conn, "tatoeba_index", "lemma, reading, ja_id", imp =>
        {
            foreach (var (lemma, reading, id) in index)
            {
                imp.StartRow();
                imp.Write(lemma, NpgsqlDbType.Text);
                imp.Write(reading, NpgsqlDbType.Text);
                imp.Write(id, NpgsqlDbType.Integer);
            }
            return index.Count;
        }, ct);
    }
}
