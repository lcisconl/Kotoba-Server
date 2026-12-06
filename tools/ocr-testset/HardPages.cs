using System.Text;
using OpenCvSharp;

/// <summary>
/// Hard pages (--hard): layouts the plain --pages set lacks, from original sentences, rendered by
/// Edge/Chrome like <see cref="Pages"/>. Each vertical layout is also scored as a curved page (an open
/// book bending toward its spine) and as a phone photo:
/// <list type="bullet">
/// <item>ruby: furigana beside the kanji, some longer than their base (the base glyphs are spread out);
/// the truth is the base text, so ruby read as text counts as errors</item>
/// <item>emphasis: 傍点 (sesame dots) beside some words</item>
/// <item>tracking: letter-spacing 0.18em</item>
/// <item>tcy-latin: 縦中横 digits and Latin words set sideways</item>
/// <item>dialogue: paragraphs that start with 「 at the top of the column (no indent)</item>
/// <item>sign: two short columns of large text</item>
/// <item>r180: a vertical page turned upside down</item>
/// <item>list: a horizontal list without punctuation turned 90° both ways (read as rotated lines)</item>
/// <item>tiers2, tiers3: a vertical page set in two / three tiers (段組, as in magazines); paragraphs
/// run on from the last column of a tier to the first column of the next</item>
/// <item>tiers-head: a headline column spanning the page on the right, the article in two tiers</item>
/// </list>
/// Results are grouped by layout.
/// </summary>
public static class HardPages
{
    private sealed record Layout(string Name, (string Html, string Text)[] Paragraphs, string Font, int Size,
        double LineHeight, int W, int H, string Css = "", bool Vertical = true, string BoxCss = "", string? Head = null);

    // Markup: [base|ruby] for ruby, {text} for 傍点, <n> for 縦中横.
    private static readonly Layout[] Layouts =
    [
        new("ruby", P(
            "[灯台|とうだい]の明かりが、[霧|きり]の向こうで静かに[瞬|またた]いていた。",
            "[祖父|そふ]は古い[羅針盤|らしんばん]を磨きながら、昔の航海の話をしてくれた。",
            "港の[倉庫|そうこ]には、[潮|しお]の香りがかすかに残っている。"),
            "Noto Serif JP", 50, 2.1, 1080, 1440),
        new("emphasis", P(
            "その手紙には、たった一行だけ「{ありがとう}」と書かれていた。",
            "彼女が探していたのは、{本物}の青い石だった。",
            "約束の時間まで、あと{五分}しかない。"),
            "BIZ UDMincho", 52, 2.0, 1080, 1440),
        new("tracking", P(
            "夜の商店街は、シャッターの音がひびくだけで静かだった。",
            "ちょっとした坂をのぼると、小さな神社が見えてくる。",
            "きゅうに風が強くなって、ぼうしが飛ばされそうになった。"),
            "Yu Gothic", 48, 1.9, 1080, 1600, "letter-spacing:.18em;"),
        new("tcy-latin", P(
            "会議は<10>時<30>分から、第<2>会議室で始まる。",
            "新しいPCには、USBの差し込み口が<3>つしかない。",
            "「OK」と返事をして、私はWi-Fiの設定を見直した。"),
            "MS Mincho", 50, 2.0, 1080, 1440),
        new("dialogue", P(
            "「おはよう、今日は早いね」",
            "「うん、朝ごはんを作ろうと思って」",
            "「それなら、卵を二つ使っていいよ」",
            "母はそう言って、新聞を広げた。",
            "『料理の基本』という本が、棚の上に置いてある。"),
            "Noto Serif JP", 50, 1.9, 1080, 1440, "text-indent:0;"),
        new("sign", P("営業時間のご案内", "毎週水曜日は定休日"),
            "Noto Sans JP", 120, 1.5, 640, 1400, "text-indent:0;"),
        new("r180", P(
            "図書室の窓から、運動場で遊ぶ子どもたちの声が聞こえた。",
            "机の引き出しには、使いかけの消しゴムが三つも入っていた。"),
            "Meiryo", 50, 1.9, 1080, 1440),
        new("list", P("本日のおすすめ", "焼き魚定食", "季節の野菜カレー", "白身魚のフライ", "抹茶プリン"),
            "Yu Gothic", 56, 1.7, 1080, 900, "text-indent:0;", Vertical: false),
        new("tiers2", P(
            "駅の裏手にある古い商店街は、最近になって少しずつ人通りが戻ってきた。空き店舗だった場所に、若い人たちが小さな店を開き始めたからだ。",
            "角のパン屋では、朝七時になると焼きたてのパンが並ぶ。店主によると、一番人気は地元の牛乳を使った食パンで、昼前には売り切れてしまうことも多いという。",
            "その向かいには、古本と雑貨を扱う店ができた。棚には絵本や料理の本が並び、奥の小さな机では、近所の子どもたちが宿題をしていることもある。",
            "「にぎやかだったころの商店街を、もう一度見てみたいんです」と、店を営む女性は笑った。"),
            "Yu Mincho", 34, 1.8, 1080, 1440, BoxCss: "column-count:2;column-gap:2.5em;"),
        new("tiers3", P(
            "山あいの小さな村では、毎年秋になると、収穫を祝う祭りが開かれる。",
            "祭りの前の晩、村の人たちは集会所に集まり、提灯の準備をする。子どもたちは、自分の名前を書いた紙を提灯に貼るのを楽しみにしている。",
            "当日の朝は、太鼓の音で一日が始まる。神社までの坂道には屋台が並び、焼きとうもろこしや甘酒のにおいが漂ってくる。",
            "夕方になると、提灯に一斉に明かりがともされる。山のふもとから見上げると、まるで光の川が流れているように見えるそうだ。",
            "祭りが終わると、村には本格的な冬が近づいてくる。"),
            "Noto Serif JP", 28, 1.75, 1080, 1440, BoxCss: "column-count:3;column-gap:2.2em;"),
        new("tiers-head", P(
            "海の見える丘の上に、新しい図書館が完成した。大きな窓からは港を行き来する船が見え、天気のいい日には遠くの島まで見渡せる。",
            "館内には約五万冊の本があり、そのうち一万冊は子ども向けの本だという。二階には、波の音を聞きながら本を読める静かな部屋も用意された。",
            "開館の日には、朝から多くの人が訪れた。「毎週ここに来るのが楽しみになりそうです」と、近くに住む男性は話していた。"),
            "Yu Gothic", 32, 1.8, 1080, 1440, Head: "海辺の町に新しい図書館"),
    ];

    public static List<Pages.Page> Build(string outDir)
    {
        var dir = Path.Combine(outDir, "hard");
        Directory.CreateDirectory(dir);
        var browser = Pages.FindBrowser();
        var pages = new List<Pages.Page>();
        for (var i = 0; i < Layouts.Length; i++)
        {
            var l = Layouts[i];
            var page = Make(dir, l, browser) with { Group = l.Name };
            switch (l.Name)
            {
                case "r180":
                    var turned = Turn(page, RotateFlags.Rotate180, "r180");
                    pages.Add(turned);
                    pages.Add(Pages.Photo(turned, 100 + i));
                    break;
                case "list":
                    pages.Add(Turn(page, RotateFlags.Rotate90Clockwise, "cw"));
                    pages.Add(Turn(page, RotateFlags.Rotate90Counterclockwise, "ccw"));
                    break;
                default:
                    pages.Add(page);
                    pages.Add(Curved(page, bow: 0.012, sag: 0.02));
                    pages.Add(Pages.Photo(page, 100 + i));
                    break;
            }
        }
        return pages;
    }

    private static (string Html, string Text)[] P(params string[] marked) => marked.Select(m => (Html(m), Text(m))).ToArray();

    private static string Html(string marked)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < marked.Length; i++)
        {
            var c = marked[i];
            if (c == '[')
            {
                var bar = marked.IndexOf('|', i);
                var end = marked.IndexOf(']', bar);
                sb.Append($"<ruby>{Enc(marked[(i + 1)..bar])}<rt>{Enc(marked[(bar + 1)..end])}</rt></ruby>");
                i = end;
            }
            else if (c == '{')
            {
                var end = marked.IndexOf('}', i);
                sb.Append($"<span class=\"em\">{Enc(marked[(i + 1)..end])}</span>");
                i = end;
            }
            else if (c == '<')
            {
                var end = marked.IndexOf('>', i);
                sb.Append($"<span class=\"tcy\">{Enc(marked[(i + 1)..end])}</span>");
                i = end;
            }
            else sb.Append(Enc(c.ToString()));
        }
        return sb.ToString();
    }

    private static string Text(string marked)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < marked.Length; i++)
        {
            var c = marked[i];
            if (c == '[')
            {
                var bar = marked.IndexOf('|', i);
                sb.Append(marked[(i + 1)..bar]);
                i = marked.IndexOf(']', bar);
            }
            else if (c is not ('{' or '}' or '<' or '>')) sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Enc(string s) => System.Net.WebUtility.HtmlEncode(s);

    private static Pages.Page Make(string dir, Layout l, string? browser)
    {
        var html = Path.Combine(dir, l.Name + ".html");
        var png = Path.Combine(dir, l.Name + ".png");
        var body = string.Concat(l.Paragraphs.Select(p => $"<p>{p.Html}</p>"));
        // A headline column on the right, then the paragraphs in two tiers beside it.
        if (l.Head is not null) body = $"<h1 class=\"head\">{Enc(l.Head)}</h1><div class=\"mc\">{body}</div>";
        var box = l.Vertical
            ? $"writing-mode:vertical-rl;box-sizing:border-box;width:{l.W}px;height:{l.H}px;padding:100px 90px;"
            : $"box-sizing:border-box;width:{l.W}px;padding:90px 100px;";
        File.WriteAllText(html, $$"""
            <!DOCTYPE html><html lang="ja"><head><meta charset="utf-8"><style>
            html,body{margin:0;width:{{l.W}}px;height:{{l.H}}px;overflow:hidden}
            body{background:#f5efe2;color:#2a251f;font-family:"{{l.Font}}",serif}
            .t{ {{box}} font-size:{{l.Size}}px;line-height:{{l.LineHeight}};letter-spacing:.03em;{{l.BoxCss}} }
            .head{margin:0 0 0 1.2em;font-size:1.6em;line-height:1.3;font-weight:bold}
            .mc{height:100%;column-count:2;column-gap:2.5em}
            p{margin:0;text-indent:1em}
            .t p{ {{l.Css}} }
            rt{font-size:.5em}
            .em{text-emphasis:filled sesame;-webkit-text-emphasis:filled sesame}
            .tcy{text-combine-upright:all;-webkit-text-combine:horizontal}
            </style></head><body><div class="t">{{body}}</div></body></html>
            """, new UTF8Encoding(false));
        if (browser is not null && !File.Exists(png)) Pages.Render(browser, html, png, l.W, l.H, dir);
        var truth = l.Head is null ? l.Paragraphs.Select(p => p.Text) : l.Paragraphs.Select(p => p.Text).Prepend(l.Head);
        return new Pages.Page(l.Name, png, truth.ToArray(), l.Vertical, Photo: false);
    }

    private static Pages.Page Turn(Pages.Page p, RotateFlags flag, string tag)
    {
        var path = Path.ChangeExtension(p.Path, null) + $"-{tag}.png";
        if (!File.Exists(path))
        {
            using var src = Cv2.ImRead(p.Path);
            using var dst = new Mat();
            Cv2.Rotate(src, dst, flag);
            Cv2.ImWrite(path, dst);
        }
        return p with { Name = $"{p.Name}-{tag}", Path = path };
    }

    /// <summary>
    /// The page as an open book photographed from above: the columns bow (by up to
    /// <paramref name="bow"/> × width, most on the spine side, the right of a vertical book) and
    /// the page sags toward the spine (rows shift by up to <paramref name="sag"/> × height).
    /// </summary>
    public static Pages.Page Curved(Pages.Page p, double bow, double sag)
    {
        var path = Path.ChangeExtension(p.Path, null) + "-curved.png";
        if (!File.Exists(path))
        {
            using var src = Cv2.ImRead(p.Path, ImreadModes.Color);
            int w = src.Width, h = src.Height;
            var xs = new float[w * h];
            var ys = new float[w * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                double u = (double)x / w, v = (double)y / h;
                xs[y * w + x] = (float)(x - bow * w * Math.Sin(Math.PI * v) * (0.3 + 0.7 * u));
                ys[y * w + x] = (float)(y - sag * h * u * u);
            }
            using var mapX = new Mat(h, w, MatType.CV_32FC1);
            using var mapY = new Mat(h, w, MatType.CV_32FC1);
            mapX.SetArray(xs);
            mapY.SetArray(ys);
            using var dst = new Mat();
            Cv2.Remap(src, dst, mapX, mapY, InterpolationFlags.Cubic, BorderTypes.Replicate);
            Cv2.ImWrite(path, dst);
        }
        return p with { Name = p.Name + "-curved", Path = path };
    }
}
