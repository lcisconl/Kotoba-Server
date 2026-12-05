using System.Text.Json;
using Kotoba.Text;

namespace Kotoba.Text.Tests;

/// <summary>Loads UniDic and JMdict headwords from KOTOBA_DATA (default G:\Kotoba\data) once.</summary>
public sealed class AnalyzerFixture : IDisposable
{
    public static readonly string DataRoot = Environment.GetEnvironmentVariable("KOTOBA_DATA") ?? @"G:\Kotoba\data";
    public static string DicDir => Path.Combine(DataRoot, "dict", "unidic-cwj-202512");
    public static string JmdictPath => Path.Combine(DataRoot, "dict", "jmdict", "jmdict-eng.json");
    public static bool Available => File.Exists(Path.Combine(DicDir, "sys.dic")) && File.Exists(JmdictPath);

    public HeadwordIndex Index { get; } = new();
    public UniDicAnalyzer? Analyzer { get; }

    public AnalyzerFixture()
    {
        if (!Available) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(JmdictPath));
        foreach (var w in doc.RootElement.GetProperty("words").EnumerateArray())
        {
            var id = int.Parse(w.GetProperty("id").GetString()!);
            var kanji = w.GetProperty("kanji").EnumerateArray().Select(k => k.GetProperty("text").GetString()!);
            var kana = w.GetProperty("kana").EnumerateArray().Select(k => k.GetProperty("text").GetString()!);
            Index.Add(id, kanji, kana);
        }
        Analyzer = new UniDicAnalyzer(DicDir, () => Index);
    }

    public void Dispose() => Analyzer?.Dispose();
}
