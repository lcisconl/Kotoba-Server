using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace Kotoba.Import;

public sealed class ArticleFetchException(string message) : Exception(message);

public sealed record ExtractedArticle(string Title, string Text);

/// <summary>
/// Fetches a web page with SSRF protection (only http/https; every connection — including
/// redirects — is checked after DNS resolution and refused for private, loopback, link-local,
/// CGNAT, multicast and metadata addresses), caps size/time/redirects, decodes the charset
/// (Shift_JIS/EUC-JP pages included), removes furigana (&lt;rt&gt;/&lt;rp&gt;) and extracts the
/// article with site-specific selectors or SmartReader tuned for Japanese.
/// </summary>
public sealed partial class ArticleExtractor : IDisposable
{
    public const long MaxBytes = 5 * 1024 * 1024;
    private readonly HttpClient _http;

    static ArticleExtractor() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public ArticleExtractor(bool allowPrivateAddresses = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (ctx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var allowed = addresses.Where(a => allowPrivateAddresses || IsPublic(a)).ToList();
                if (allowed.Count == 0) throw new ArticleFetchException("该地址不允许访问（内网或保留地址）");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(allowed[0], ctx.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; KotobaReader/1.0)");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ja,zh;q=0.8,en;q=0.5");
    }

    public void Dispose() => _http.Dispose();

    public static bool IsPublic(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return false;
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && b[1] is 18 or 19));
        }
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6Multicast || a.Equals(IPAddress.IPv6Any)) return false;
            var b = a.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
            return true;
        }
        return false;
    }

    public async Task<ExtractedArticle> ExtractAsync(Uri url, CancellationToken ct)
    {
        if (url.Scheme is not ("http" or "https")) throw new ArticleFetchException("只支持 http 或 https 网址");
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new ArticleFetchException($"网页返回 HTTP {(int)response.StatusCode}");
        var media = response.Content.Headers.ContentType?.MediaType ?? "text/html";
        if (!media.Contains("html", StringComparison.OrdinalIgnoreCase) && !media.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            throw new ArticleFetchException("链接不是网页");
        if (response.Content.Headers.ContentLength > MaxBytes) throw new ArticleFetchException("网页太大");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > MaxBytes) throw new ArticleFetchException("网页太大");
        }
        var bytes = ms.ToArray();
        var html = Decode(bytes, response.Content.Headers.ContentType?.CharSet);
        var finalUrl = response.RequestMessage?.RequestUri ?? url;
        return Extract(finalUrl, html);
    }

    [GeneratedRegex("<meta[^>]+charset\\s*=\\s*[\"']?([A-Za-z0-9_\\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MetaCharset();

    [GeneratedRegex("<(rt|rp)\\b[^>]*>.*?</\\1\\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RubyAnnotations();

    [GeneratedRegex("[ \\t\\u3000]+")]
    private static partial Regex Spaces();

    [GeneratedRegex("\\n{3,}")]
    private static partial Regex ManyNewlines();

    internal static string Decode(byte[] bytes, string? headerCharset)
    {
        Encoding? enc = null;
        if (!string.IsNullOrWhiteSpace(headerCharset)) enc = TryEncoding(headerCharset.Trim('"'));
        if (enc is null)
        {
            var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
            var m = MetaCharset().Match(head);
            if (m.Success) enc = TryEncoding(m.Groups[1].Value);
        }
        return (enc ?? Encoding.UTF8).GetString(bytes);
    }

    private static Encoding? TryEncoding(string name)
    {
        try { return Encoding.GetEncoding(name); } catch (ArgumentException) { return null; }
    }

    /// <summary>Selectors for sites the generic extractor handles poorly.</summary>
    private static readonly (string Host, string Title, string Body)[] SiteRules =
    [
        ("www3.nhk.or.jp", ".article-title, h1", "#js-article-body, .article-body"),
        ("news.web.nhk", ".content--title, h1", ".content--body, .body-text, article"),
    ];

    internal static ExtractedArticle Extract(Uri url, string html)
    {
        html = RubyAnnotations().Replace(html, "");
        foreach (var (host, titleSel, bodySel) in SiteRules)
        {
            if (!url.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) continue;
            var doc = new HtmlParser().ParseDocument(html);
            var body = doc.QuerySelector(bodySel);
            if (body is null) break;
            var title = doc.QuerySelector(titleSel)?.TextContent?.Trim() ?? doc.Title ?? "";
            var paragraphs = body.QuerySelectorAll("p").Select(p => p.TextContent.Trim()).Where(t => t.Length > 0).ToList();
            var text = paragraphs.Count > 0 ? string.Join("\n", paragraphs) : body.TextContent;
            return new ExtractedArticle(Clean(title), Clean(text));
        }

        var reader = new SmartReader.Reader(url.ToString(), html) { CharThreshold = 80 };
        var article = reader.GetArticle();
        var body2 = article.IsReadable ? article.TextContent : null;
        if (string.IsNullOrWhiteSpace(body2) || body2.Length < 40)
        {
            // Fallback: all paragraph texts.
            var doc = new HtmlParser().ParseDocument(html);
            body2 = string.Join("\n", doc.QuerySelectorAll("p").Select(p => p.TextContent.Trim()).Where(t => t.Length > 0));
            if (string.IsNullOrWhiteSpace(body2)) throw new ArticleFetchException("没有找到正文");
            return new ExtractedArticle(Clean(doc.Title ?? url.Host), Clean(body2));
        }
        return new ExtractedArticle(Clean(article.Title ?? url.Host), Clean(body2));
    }

    private static string Clean(string s)
    {
        s = s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = s.Split('\n').Select(l => Spaces().Replace(l, " ").Trim());
        return ManyNewlines().Replace(string.Join("\n", lines), "\n\n").Trim();
    }
}
