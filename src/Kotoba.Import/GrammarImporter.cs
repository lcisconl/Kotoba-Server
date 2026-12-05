using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kotoba.Core;
using Kotoba.Text.Grammar;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Kotoba.Import;

/// <summary>
/// `import grammar`: compiles the hanabira.org grammar points (<see cref="GrammarCatalog"/>) and
/// upserts them into grammar_points by slug, so ids — referenced by users' grammar libraries —
/// survive re-imports. Points missing from the data are retired, not deleted. Points whose English
/// changed (or that are new) get a low-priority job translating them into Chinese with the local LLM.
/// </summary>
public sealed class GrammarImporter(DataPaths paths, ILogger<GrammarImporter> log)
{
    public const string JobType = "grammar_zh";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<string> ImportAsync(string ownerConnectionString, ITextAnalyzer analyzer, string? overridesPath, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var points = GrammarCatalog.Load(paths);
        var overrides = GrammarCatalog.LoadOverrides(overridesPath ?? GrammarCatalog.DefaultOverridesPath);
        log.LogInformation("Compiling {Count} grammar points ({Overrides} manual rules); measuring on Tatoeba…", points.Count, overrides.Count);
        var compiled = GrammarCatalog.Compile(points, analyzer, overrides, GrammarCatalog.TatoebaJapanese(paths), int.MaxValue, out var report);
        log.LogInformation("{Report}", report);

        await using var conn = new NpgsqlConnection(ownerConnectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existing = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("select slug, en_hash from grammar_points", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) existing[r.GetString(0)] = (byte[])r[1];

        var now = DateTimeOffset.UtcNow;
        var order = 0;
        int inserted = 0, updated = 0, retranslate = 0;
        foreach (var c in compiled)
        {
            var p = c.Source;
            var (pattern, romaji) = SplitTitle(p.Title);
            var enHash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', p.Title, p.ShortExplanation, p.LongExplanation, p.Formation)));
            var examples = JsonSerializer.Serialize(p.Examples.Select(e => new { ja = e.Ja, en = e.En, spans = Spans(c.Rules, analyzer, e.Ja) }), Json);
            var isNew = !existing.TryGetValue(p.Slug, out var oldHash);
            var englishChanged = isNew || !oldHash!.AsSpan().SequenceEqual(enHash);
            if (englishChanged) retranslate++;
            if (isNew) inserted++; else updated++;

            await using var cmd = new NpgsqlCommand("""
                insert into grammar_points (slug, level, pattern, romaji, formation, short_en, long_en, en_hash, zh, zh_status,
                                            examples, rules, rule_status, display, per_thousand, sort_order, retired, updated_at)
                values (@slug, @level, @pattern, @romaji, @formation, @short, @long, @hash, null, 'pending',
                        @examples, @rules, @rule_status, @display, @per_k, @sort, false, @now)
                on conflict (slug) do update set
                    level = excluded.level, pattern = excluded.pattern, romaji = excluded.romaji, formation = excluded.formation,
                    short_en = excluded.short_en, long_en = excluded.long_en, en_hash = excluded.en_hash,
                    zh = case when @changed then null else grammar_points.zh end,
                    zh_status = case when @changed or grammar_points.zh_status = 'failed' then 'pending' else grammar_points.zh_status end,
                    examples = excluded.examples, rules = excluded.rules, rule_status = excluded.rule_status,
                    display = excluded.display, per_thousand = excluded.per_thousand, sort_order = excluded.sort_order,
                    retired = false, updated_at = excluded.updated_at
                """, conn, tx);
            cmd.Parameters.AddWithValue("slug", p.Slug);
            cmd.Parameters.AddWithValue("level", $"N{p.Level}");
            cmd.Parameters.AddWithValue("pattern", pattern);
            cmd.Parameters.AddWithValue("romaji", (object?)romaji ?? DBNull.Value);
            cmd.Parameters.AddWithValue("formation", (object?)p.Formation ?? DBNull.Value);
            cmd.Parameters.AddWithValue("short", (object?)p.ShortExplanation ?? DBNull.Value);
            cmd.Parameters.AddWithValue("long", (object?)p.LongExplanation ?? DBNull.Value);
            cmd.Parameters.AddWithValue("hash", enHash);
            cmd.Parameters.Add(new NpgsqlParameter("examples", NpgsqlDbType.Jsonb) { Value = examples });
            cmd.Parameters.Add(new NpgsqlParameter("rules", NpgsqlDbType.Jsonb) { Value = GrammarCatalog.SerializeRules(c.Rules) });
            cmd.Parameters.AddWithValue("rule_status", c.Status);
            cmd.Parameters.AddWithValue("display", c.Display.ToString().ToLowerInvariant());
            cmd.Parameters.AddWithValue("per_k", c.PerThousand);
            cmd.Parameters.AddWithValue("sort", order++);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("changed", englishChanged);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var slugs = compiled.Select(c => c.Source.Slug).ToArray();
        int retired;
        await using (var cmd = new NpgsqlCommand("update grammar_points set retired = true, updated_at = @now where not retired and slug <> all(@slugs)", conn, tx))
        {
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("slugs", slugs);
            retired = await cmd.ExecuteNonQueryAsync(ct);
        }

        // One translation job per pending point that has none queued (lowest priority; ~10–30 s each).
        int queued;
        await using (var cmd = new NpgsqlCommand($"""
            insert into jobs (queue, type, priority, payload, max_attempts)
            select 'llm', '{JobType}', -10, jsonb_build_object('grammarId', g.id), 3
            from grammar_points g
            where not g.retired and g.zh_status = 'pending'
              and not exists (select 1 from jobs j where j.type = '{JobType}' and j.status in ('queued', 'running')
                              and (j.payload ->> 'grammarId')::int = g.id)
            """, conn, tx))
            queued = await cmd.ExecuteNonQueryAsync(ct);

        await using (var cmd = new NpgsqlCommand("""
            insert into app_meta (key, value, updated_at) values ('grammar_imported_at', @v, now())
            on conflict (key) do update set value = excluded.value, updated_at = now()
            """, conn, tx))
        {
            cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(new { at = now, points = compiled.Count, inserted, updated, retired }) });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);

        var summary = $"{report}\ngrammar_points: {inserted} new, {updated} updated, {retired} retired; {retranslate} need Chinese, {queued} translation jobs queued ({sw.Elapsed.TotalSeconds:F0} s)";
        log.LogInformation("grammar_points: {Inserted} new, {Updated} updated, {Retired} retired; {Queued} translation jobs queued", inserted, updated, retired, queued);
        return summary;
    }

    /// <summary>「Verb ておく (〜te oku)」 → ("Verb ておく", "〜te oku").</summary>
    public static (string Pattern, string? Romaji) SplitTitle(string title)
    {
        var t = title.Trim();
        var close = t.Length > 0 && t[^1] is ')' or '）' ? t.Length - 1 : -1;
        if (close < 0) return (t, null);
        var open = t.LastIndexOfAny(['(', '（'], close);
        if (open <= 0) return (t, null);
        var inner = t[(open + 1)..close].Trim();
        if (!inner.Any(char.IsAsciiLetter)) return (t, null);
        return (t[..open].Trim(), inner);
    }

    /// <summary>Spans of the point's pattern in one of its example sentences (relative to the example).</summary>
    private static int[][] Spans(IReadOnlyList<GrammarRule> rules, ITextAnalyzer analyzer, string text)
    {
        if (rules.Count == 0) return [];
        var matcher = new GrammarMatcher(rules.Select(r => new GrammarPattern(1, 5, r, GrammarDisplay.Highlight)));
        foreach (var s in analyzer.Analyze(text).Sentences)
        {
            var m = matcher.Match(s.Morphemes ?? []).FirstOrDefault();
            if (m is not null) return m.Spans.Select(x => new[] { x.Start, x.End }).ToArray();
        }
        return [];
    }
}
