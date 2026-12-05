using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kotoba.Core;
using Kotoba.Text.Grammar;

namespace Kotoba.Import;

/// <summary>One hanabira.org example sentence.</summary>
public sealed record GrammarExampleSource(string Ja, string? En);

/// <summary>A grammar point from the hanabira.org files. <see cref="Slug"/> ("N4:Verb ておく") is the stable key.</summary>
public sealed record GrammarPointSource(
    string Slug,
    int Level,
    string Title,
    string? ShortExplanation,
    string? LongExplanation,
    string? Formation,
    IReadOnlyList<GrammarExampleSource> Examples);

/// <summary>A manual rule (grammar-rules.overrides.json) replacing the generated one.</summary>
public sealed record GrammarOverride
{
    public required string Slug { get; init; }
    /// <summary>Alternative rules (any may match); empty or null disables detection.</summary>
    public IReadOnlyList<GrammarRule>? Rules { get; init; }
    public GrammarDisplay? Display { get; init; }
    public string? Note { get; init; }
}

/// <summary>rule_status in grammar_points.</summary>
public static class GrammarRuleStatus
{
    public const string Auto = "auto";         // generated and passes its examples
    public const string Manual = "manual";     // from the overrides file
    public const string Failed = "failed";     // no reliable rule; not detected
    public const string Duplicate = "duplicate"; // same rules as an easier point, which is shown instead
}

public sealed record CompiledGrammar(
    GrammarPointSource Source,
    IReadOnlyList<GrammarRule> Rules,
    string Status,
    GrammarDisplay Display,
    int Passed,
    int Total,
    double PerThousand,
    string? Problem);

/// <summary>
/// Loads the hanabira.org grammar points and compiles detection rules: generated from titles and
/// examples (<see cref="GrammarRuleBuilder"/>), replaced by manual overrides, then measured on a
/// corpus (Tatoeba) — rules that fire too often are shown in the sentence panel only.
/// </summary>
public static class GrammarCatalog
{
    /// <summary>Hits per thousand corpus sentences above which a point is not underlined (sentence panel only).</summary>
    public const double PanelOnlyPerThousand = 40;

    /// <summary>Above this a point is basic and everywhere (は, を, の …): library only, not detected.</summary>
    public const double LibraryOnlyPerThousand = 100;

    private static readonly JsonSerializerOptions RuleJson = CreateRuleJson();

    private static JsonSerializerOptions CreateRuleJson()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = false };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    public static string SerializeRules(IReadOnlyList<GrammarRule> rules) => JsonSerializer.Serialize(rules, RuleJson);
    public static IReadOnlyList<GrammarRule> DeserializeRules(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<GrammarRule>>(json, RuleJson) ?? [];

    private sealed record HanabiraExample(string? Jp, string? En);
    private sealed record HanabiraPoint(
        string? Title,
        [property: JsonPropertyName("short_explanation")] string? ShortExplanation,
        [property: JsonPropertyName("long_explanation")] string? LongExplanation,
        string? Formation,
        List<HanabiraExample>? Examples);

    public static List<GrammarPointSource> Load(DataPaths paths)
    {
        var result = new List<GrammarPointSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var n = 5; n >= 1; n--)
        {
            var file = paths.Grammar(n);
            if (!File.Exists(file)) throw new FileNotFoundException($"Grammar data missing: {file} (run provision)");
            var points = JsonSerializer.Deserialize<List<HanabiraPoint>>(File.ReadAllBytes(file), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
            foreach (var p in points)
            {
                var title = p.Title?.Trim();
                if (string.IsNullOrEmpty(title)) continue;
                var slug = $"N{n}:{title}";
                if (!seen.Add(slug)) continue;
                var examples = (p.Examples ?? []).Where(e => !string.IsNullOrWhiteSpace(e.Jp))
                    .Select(e => new GrammarExampleSource(e.Jp!.Trim(), e.En?.Trim())).ToList();
                result.Add(new GrammarPointSource(slug, n, title, p.ShortExplanation?.Trim(), p.LongExplanation?.Trim(), p.Formation?.Trim(), examples));
            }
        }
        return result;
    }

    public static IReadOnlyList<GrammarOverride> LoadOverrides(string path)
    {
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<List<GrammarOverride>>(File.ReadAllBytes(path), RuleJson) ?? [];
    }

    /// <summary>Japanese Tatoeba sentences (jpn_sentences.tsv.bz2: id, lang, text) as the false-positive corpus.</summary>
    public static IEnumerable<string> TatoebaJapanese(DataPaths paths)
    {
        using var stream = SharpCompress.Compressors.BZip2.BZip2Stream.Create(File.OpenRead(paths.TatoebaJpn), SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('\t');
            if (parts.Length >= 3 && parts[2].Length > 0) yield return parts[2];
        }
    }

    /// <summary>Shipped next to the binaries (src/Kotoba.Import/grammar-rules.overrides.json).</summary>
    public static string DefaultOverridesPath => Path.Combine(AppContext.BaseDirectory, "grammar-rules.overrides.json");

    public static List<CompiledGrammar> Compile(
        IReadOnlyList<GrammarPointSource> points,
        ITextAnalyzer analyzer,
        IReadOnlyList<GrammarOverride> overrides,
        IEnumerable<string> corpus,
        int corpusLimit,
        out string report)
    {
        var sw = Stopwatch.StartNew();
        var builder = new GrammarRuleBuilder(analyzer);
        var bySlug = overrides.ToDictionary(o => o.Slug, StringComparer.Ordinal);
        var compiled = new List<CompiledGrammar>(points.Count);
        foreach (var p in points)
        {
            var exampleSentences = p.Examples.Select(e => analyzer.Analyze(e.Ja).Sentences
                .Select(s => (s.Morphemes ?? []).Where(m => m.Pos1 != "空白").ToList()).ToList()).ToList();
            if (bySlug.TryGetValue(p.Slug, out var o))
            {
                var rules = (o.Rules ?? []).SelectMany(GrammarRuleBuilder.Expand).ToList();
                var passed = rules.Count == 0 ? 0 : GrammarRuleBuilder.SelfTest(rules, exampleSentences);
                var display = rules.Count == 0 ? GrammarDisplay.Off : o.Display ?? GrammarDisplay.Highlight;
                compiled.Add(new CompiledGrammar(p, rules, GrammarRuleStatus.Manual, display, passed, exampleSentences.Count, 0,
                    rules.Count > 0 && passed < GrammarRuleBuilder.Required(exampleSentences.Count) ? $"override matches {passed}/{exampleSentences.Count} examples" : o.Note));
                continue;
            }
            var r = builder.Build(new GrammarSource(p.Level, p.Title, p.Formation, p.Examples.Select(e => e.Ja).ToList()));
            compiled.Add(r.Validated
                ? new CompiledGrammar(p, r.Rules, GrammarRuleStatus.Auto, GrammarDisplay.Highlight, r.Passed, r.Total, 0, null)
                : new CompiledGrammar(p, r.Rules, GrammarRuleStatus.Failed, GrammarDisplay.Off, r.Passed, r.Total, 0, r.Problem));
        }
        var buildTime = sw.Elapsed;

        // Identical rules at several levels (「〜ている」 is N5, N4 and N3 in the source): the easiest
        // point is detected; the others stay browsable and reviewable but are not reported twice.
        foreach (var g in compiled.Select((c, i) => (c, i)).Where(x => x.c.Display != GrammarDisplay.Off)
                     .GroupBy(x => SerializeRules(x.c.Rules)).Where(g => g.Count() > 1))
        {
            var primary = g.OrderByDescending(x => x.c.Source.Level).ThenBy(x => x.i).First();
            foreach (var (c, i) in g)
                if (i != primary.i)
                    compiled[i] = c with { Status = GrammarRuleStatus.Duplicate, Display = GrammarDisplay.Off, Problem = $"same rule as {primary.c.Source.Slug}" };
        }

        // Corpus frequency (false-positive pressure): hits per thousand sentences.
        sw.Restart();
        var patterns = compiled.Select((c, i) => (c, i)).Where(x => x.c.Display != GrammarDisplay.Off)
            .SelectMany(x => x.c.Rules.Select(r => new GrammarPattern(x.i, x.c.Source.Level, r, GrammarDisplay.Highlight))).ToList();
        var matcher = new GrammarMatcher(patterns);
        var hits = new int[compiled.Count];
        var sentences = 0;
        foreach (var text in corpus.Take(corpusLimit))
        {
            foreach (var s in analyzer.Analyze(text).Sentences)
            {
                sentences++;
                foreach (var id in matcher.Match(s.Morphemes ?? []).Select(m => m.GrammarId).Distinct()) hits[id]++;
            }
        }
        for (var i = 0; i < compiled.Count; i++)
        {
            var c = compiled[i];
            var perK = sentences == 0 ? 0 : Math.Round(hits[i] * 1000.0 / sentences, 2);
            var display = c.Display;
            var overridden = c.Status == GrammarRuleStatus.Manual && bySlug[c.Source.Slug].Display is not null;
            if (!overridden && display == GrammarDisplay.Highlight && perK > LibraryOnlyPerThousand) display = GrammarDisplay.Hidden;
            else if (!overridden && display == GrammarDisplay.Highlight && perK > PanelOnlyPerThousand) display = GrammarDisplay.Panel;
            compiled[i] = c with { PerThousand = perK, Display = display };
        }

        var sb = new StringBuilder();
        sb.AppendLine($"grammar: {compiled.Count} points; rules built in {buildTime.TotalSeconds:F1} s; corpus {sentences} sentences in {sw.Elapsed.TotalSeconds:F1} s");
        sb.AppendLine("level  total  auto  manual  failed  dup  highlight  panel  off");
        foreach (var g in compiled.GroupBy(c => c.Source.Level).OrderByDescending(g => g.Key))
        {
            sb.AppendLine($"N{g.Key}     {g.Count(),5}  {g.Count(c => c.Status == GrammarRuleStatus.Auto),4}  {g.Count(c => c.Status == GrammarRuleStatus.Manual),6}  {g.Count(c => c.Status == GrammarRuleStatus.Failed),6}  {g.Count(c => c.Status == GrammarRuleStatus.Duplicate),3}  {g.Count(c => c.Display == GrammarDisplay.Highlight),9}  {g.Count(c => c.Display == GrammarDisplay.Panel),5}  {g.Count(c => c.Display is GrammarDisplay.Off or GrammarDisplay.Hidden),3}");
        }
        var detected = compiled.Count(c => c.Display is GrammarDisplay.Highlight or GrammarDisplay.Panel);
        sb.Append($"detected in text: {detected}/{compiled.Count} ({100.0 * detected / Math.Max(1, compiled.Count):F1} %), underlined: {compiled.Count(c => c.Display == GrammarDisplay.Highlight)}");
        report = sb.ToString();
        return compiled;
    }
}
