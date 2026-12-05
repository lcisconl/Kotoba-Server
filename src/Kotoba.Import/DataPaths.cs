namespace Kotoba.Import;

/// <summary>Locations of the provisioned files under the data root (deploy/provision/manifest.json).</summary>
public sealed class DataPaths(string root)
{
    public string Root { get; } = root;
    public string Dict => Path.Combine(Root, "dict");
    public string UniDic => Path.Combine(Dict, "unidic-cwj-202512");
    public string Jmdict => Path.Combine(Dict, "jmdict", "jmdict-eng.json");
    public string Kanjidic => Path.Combine(Dict, "jmdict", "kanjidic2-en.json");
    public string Kradfile => Path.Combine(Dict, "jmdict", "kradfile.json");
    public string TomoshiZst => Path.Combine(Dict, "tomoshi", "tomoshi-dict-open.db.zst");
    public string TomoshiDb => Path.Combine(Root, "cache", "tomoshi.db");
    public string Wiktionary => Path.Combine(Dict, "wiktionary", "kaikki-zh-ja.jsonl");
    public string TatoebaJpn => Path.Combine(Dict, "tatoeba", "jpn_sentences.tsv.bz2");
    public string TatoebaCmn => Path.Combine(Dict, "tatoeba", "cmn_sentences.tsv.bz2");
    public string TatoebaLinks => Path.Combine(Dict, "tatoeba", "jpn-cmn_links.tsv.bz2");
    public string Jlpt(int n) => Path.Combine(Dict, "jlpt", $"n{n}.csv");
    public string Accents => Path.Combine(Dict, "kanjium", "accents.txt");
    public string Wordfreq => Path.Combine(Dict, "wordfreq", "large_ja.msgpack.gz");
    /// <summary>hanabira.org grammar points of JLPT level N<paramref name="n"/>.</summary>
    public string Grammar(int n) => Path.Combine(Dict, "grammar", $"N{n}.json");
    public string Models => Path.Combine(Root, "models");
}
