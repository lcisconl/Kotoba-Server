// Usage: grammar-lab <dataRoot> <outFile> [corpusLimit]
using System.Text;
using Kotoba.Import;
using Kotoba.Text;
using Kotoba.Text.Grammar;

var paths = new DataPaths(args.Length > 0 ? args[0] : @"G:\Kotoba\data");
var outFile = args.Length > 1 ? args[1] : "grammar-report.tsv";
var limit = args.Length > 2 ? int.Parse(args[2]) : int.MaxValue;
var overridesPath = args.Length > 3 ? args[3] : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Kotoba.Import", "grammar-rules.overrides.json");

using var analyzer = new UniDicAnalyzer(paths.UniDic);
var points = GrammarCatalog.Load(paths);
var overrides = GrammarCatalog.LoadOverrides(overridesPath);
var compiled = GrammarCatalog.Compile(points, analyzer, overrides, GrammarCatalog.TatoebaJapanese(paths), limit, out var report);
Console.WriteLine(report);
Console.WriteLine($"overrides: {overrides.Count} from {Path.GetFullPath(overridesPath)}");

var sb = new StringBuilder("slug\tstatus\tdisplay\tpassed\ttotal\tperK\tproblem\trule\n");
foreach (var c in compiled)
    sb.Append($"{c.Source.Slug}\t{c.Status}\t{c.Display}\t{c.Passed}\t{c.Total}\t{c.PerThousand}\t{c.Problem}\t{GrammarCatalog.SerializeRules(c.Rules)}\n");
File.WriteAllText(outFile, sb.ToString());

// Detail for one point: grammar-lab ... with KOTOBA_GRAMMAR_DEBUG="N5:title"
if (Environment.GetEnvironmentVariable("KOTOBA_GRAMMAR_DEBUG") is { Length: > 0 } dbg)
{
    foreach (var p in points.Where(p => p.Slug.Contains(dbg, StringComparison.Ordinal)))
    {
        Console.WriteLine($"== {p.Slug}  formation: {p.Formation}");
        foreach (var t in GrammarRuleBuilder.ParseTitle(p.Title))
            Console.WriteLine($"   segments: [{string.Join("] [", t.Segments)}] leading={t.LeadingPlaceholder} dict={t.DictionaryForm} start={t.AtStart}");
        var c = compiled.First(x => x.Source.Slug == p.Slug);
        Console.WriteLine($"   {c.Status} {c.Display} {c.Passed}/{c.Total} {c.Problem} {GrammarCatalog.SerializeRules(c.Rules)}");
        foreach (var e in p.Examples)
        {
            var ms = analyzer.Analyze(e.Ja).Sentences.SelectMany(s => s.Morphemes ?? []);
            Console.WriteLine("   " + string.Join(" ", ms.Select(m => $"{m.Surface}[{m.Lemma}/{m.Pos1}/{m.CForm}]")));
        }
    }
}

// Precision check: KOTOBA_GRAMMAR_TEXT_FILE=path → every match per sentence.
if (Environment.GetEnvironmentVariable("KOTOBA_GRAMMAR_TEXT_FILE") is { Length: > 0 } textFile)
{
    var matcher = new GrammarMatcher(compiled.Select((c, i) => (c, i)).Where(x => x.c.Display != GrammarDisplay.Off)
        .SelectMany(x => x.c.Rules.Select(r => new GrammarPattern(x.i, x.c.Source.Level, r, x.c.Display))));
    var text = File.ReadAllText(textFile);
    var dist = new int[6];
    foreach (var s in analyzer.Analyze(text).Sentences)
    {
        Console.WriteLine($"\n{text[s.Start..s.End]}");
        foreach (var m in matcher.Match(s.Morphemes ?? []))
        {
            var c = compiled[m.GrammarId];
            dist[c.Source.Level]++;
            Console.WriteLine($"   {(m.Display == GrammarDisplay.Panel ? "·" : "_")} N{c.Source.Level} {string.Join("…", m.Spans.Select(sp => text[sp.Start..sp.End])),-12} {c.Source.Title}");
        }
    }
    Console.WriteLine($"\nhits by level: N5 {dist[5]}, N4 {dist[4]}, N3 {dist[3]}, N2 {dist[2]}, N1 {dist[1]}");
}
