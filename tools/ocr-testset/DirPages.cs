using System.Text.Json;

/// <summary>
/// Test images from a folder (--dir), for sets made outside this tool (the sealed final set, other
/// people's adversarial pages). Per image NAME.png / .jpg / .jpeg:
/// <list type="bullet">
/// <item>NAME.txt: UTF-8 truth, one paragraph per line (empty lines ignored). Variants may share a
/// base truth: "a-ruby-curved.jpg" uses "a-ruby.txt" when it has none of its own (looked up by
/// dropping "-suffix" parts, in the image's folder and its parent).</item>
/// <item>NAME.json (optional): {"vertical": bool, "category": "...", "variant": "..."}. Results are
/// grouped by category; without it, by the variant suffix of the name ("curved", or "clean"), and a
/// name starting "h-" is a horizontal page.</item>
/// </list>
/// Subfolders are searched too; images without truth are skipped.
/// </summary>
public static class DirPages
{
    public static List<Pages.Page> Load(string dir)
    {
        var pages = new List<Pages.Page>();
        var images = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".") && !f.Contains('/' + "."))
            .Order(StringComparer.Ordinal);
        foreach (var image in images)
        {
            var name = Path.GetFileNameWithoutExtension(image);
            if (Truth(image, name) is not { Path: { } truthPath } truth) continue;
            var baseName = truth.BaseName;
            var paragraphs = File.ReadAllLines(truthPath).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            bool vertical = !name.StartsWith("h-");
            // Older sets mark the orientation ("v" / "h") or the page size ("1080x1600") on the first line.
            if (paragraphs.Length > 0 && paragraphs[0] is "v" or "h")
            {
                vertical = paragraphs[0] == "v";
                paragraphs = paragraphs[1..];
            }
            else if (paragraphs.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(paragraphs[0], @"^\d+x\d+$"))
                paragraphs = paragraphs[1..];
            if (paragraphs.Length == 0) continue;
            var meta = Path.ChangeExtension(image, ".json");
            string group;
            if (File.Exists(meta))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(meta));
                var root = doc.RootElement;
                if (root.TryGetProperty("vertical", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) vertical = v.GetBoolean();
                group = root.TryGetProperty("category", out var c) && c.GetString() is { Length: > 0 } cat ? cat : "uncategorised";
            }
            else
            {
                group = name.Length > baseName.Length ? name[(baseName.Length + 1)..] : "clean";
            }
            var rel = Path.GetRelativePath(dir, image);
            pages.Add(new Pages.Page(rel, image, paragraphs, vertical, Photo: false, Group: group));
        }
        return pages;
    }

    /// <summary>The truth file of an image and the base name it belongs to.</summary>
    private static (string? Path, string BaseName)? Truth(string image, string name)
    {
        var folders = new[] { Path.GetDirectoryName(image)!, Path.GetDirectoryName(Path.GetDirectoryName(image)!) }.Where(f => f is not null);
        for (var stem = name; ; )
        {
            foreach (var folder in folders)
            {
                var txt = Path.Combine(folder!, stem + ".txt");
                if (File.Exists(txt)) return (txt, stem);
            }
            var dash = stem.LastIndexOf('-');
            if (dash <= 0) return null;
            stem = stem[..dash];
        }
    }
}
