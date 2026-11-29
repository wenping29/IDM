using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Fidm.Core.Grab;

/// <summary>
/// 站点抓取：广度优先遍历 HTML 页面，按 URL 路径匹配收集目标文件。
///
/// 三个刻意的设计取舍：
/// 1. **命中即记录，不预下载**。匹配只看 URL，命中项直接进结果集，不再为它发请求 ——
///    几百个文件的站点不会因为「看一眼大小」而多出几百次 HEAD。
/// 2. **二进制不跟进**。已知扩展名的链接一律不抓，省掉大量无用请求。
/// 3. **只认 href/src**。不执行 JS、不解析 sitemap —— 懒加载的站点抓不全，这是明确的能力边界。
/// </summary>
public sealed class SiteGrabber : IAsyncDisposable
{
    /// <summary>这些扩展名基本不可能是 HTML，既不用抓也不用当成页面跟进。</summary>
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "gif", "webp", "bmp", "svg", "ico", "css", "js", "mjs", "map",
        "woff", "woff2", "ttf", "otf", "eot", "mp4", "mp3", "wav", "avi", "mov", "mkv", "flv", "webm",
        "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "pdf",
        "doc", "docx", "xls", "xlsx", "ppt", "pptx", "exe", "msi", "dmg", "iso", "bin",
        "tif", "tiff", "img", "shp", "shx", "dbf", "prj", "cpg", "geojson", "gpkg",
        "mbtiles", "pbf", "kml", "kmz", "gpx", "las", "laz", "dem", "hgt",
        "nc", "hdf", "h5", "grd", "csv", "tsv", "parquet", "xml", "json", "txt"
    };

    private static readonly Regex LinkRegex = new(
        """(?:href|src)\s*=\s*(?:"(?<u>[^"]*)"|'(?<u>[^']*)'|(?<u>[^\s"'>`]+))""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BaseHrefRegex = new(
        """<base\s+[^>]*href\s*=\s*["'](?<u>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] HtmlMediaTypes =
    {
        "text/html", "application/xhtml+xml", "application/xml", "text/plain"
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly GrabOptions _options;
    private readonly GrabPatterns _patterns;
    private readonly Uri _start;

    /// <summary>每解析完一个页面回调一次，CLI 用它实时打印进度。</summary>
    public event Action<GrabPageEvent>? PageVisited;

    public SiteGrabber(GrabOptions options, HttpClient? httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StartUrl);
        _start = new Uri(options.StartUrl, UriKind.Absolute);

        if (_start.Scheme != Uri.UriSchemeHttp && _start.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("只支持 http/https 地址。", nameof(options));

        if (options.IncludePatterns.Count == 0)
            throw new ArgumentException("至少要给一条命中规则，空规则不等于抓全站。", nameof(options));

        _patterns = GrabPatterns.Parse(options.IncludePatterns, options.ExcludePatterns);

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                // 抓取反而要开自动解压：页面 gzip 很常见，且这里没有 Range 偏移问题。
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };

            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = options.RequestTimeout
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            _ownsHttpClient = true;
        }
        else
        {
            _http = httpClient;
        }
    }

    public async Task<GrabResult> GrabAsync(CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var result = new GrabResult();
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Canonical(_start) };
        var queue = new Queue<(Uri Url, int Depth)>();
        queue.Enqueue((_start, 0));

        // 入口 URL 自身命中也要收（直接丢一个 .zip 直链进来的常见场景）—— 但必须过规则，
        // 否则任何入口页（比如 / ）都会被当成一个「匹配文件」。
        if (_patterns.IsMatch(_start.AbsolutePath)) TryAddMatch(_start, 0);

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            if (result.PagesCrawled >= _options.MaxPages)
            {
                result.Truncated = true;
                break;
            }

            if (result.Matches.Count >= _options.MaxMatches)
            {
                result.Truncated = true;
                break;
            }

            var (pageUrl, depth) = queue.Dequeue();
            result.PagesCrawled++;

            string html;
            try
            {
                html = await FetchHtmlAsync(pageUrl, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Errors.Add(new GrabError(pageUrl.ToString(), Describe(ex)));
                PageVisited?.Invoke(new GrabPageEvent(pageUrl.ToString(), depth, 0, 0));
                await PolitenessAsync(ct).ConfigureAwait(false);
                continue;
            }

            // 不是网页（或太大）就只算访问过，不解析。
            var links = html.Length == 0 ? Array.Empty<string>() : ExtractLinks(html, pageUrl);
            var foundHere = 0;

            foreach (var raw in links)
            {
                result.UrlsSeen++;

                if (!TryResolve(raw, pageUrl, out var link)) continue;
                if (_options.SameHostOnly && !SameHost(link)) continue;
                if (!seen.Add(Canonical(link))) continue;

                // 命中规则优先：是目标文件就收下，不再为它发请求。
                if (_patterns.IsMatch(link.AbsolutePath))
                {
                    if (TryAddMatch(link, depth + 1)) foundHere++;
                    continue;
                }

                if (depth + 1 > _options.MaxDepth) continue;
                if (!LooksLikePage(link)) continue;

                queue.Enqueue((link, depth + 1));
            }

            PageVisited?.Invoke(new GrabPageEvent(pageUrl.ToString(), depth, links.Length, foundHere));
            await PolitenessAsync(ct).ConfigureAwait(false);
        }

        clock.Stop();
        result.Elapsed = clock.Elapsed;
        return result;

        bool TryAddMatch(Uri url, int depth)
        {
            if (result.Matches.Count >= _options.MaxMatches) return false;

            var key = Canonical(url);
            if (!matches.Add(key)) return false;

            result.Matches.Add(new GrabMatch(
                url.AbsoluteUri,
                FileNameOf(url),
                url.AbsolutePath,
                depth));

            return true;
        }
    }

    /// <summary>
    /// 取一个页面的 HTML。返回空串表示「不是 HTML / 太大」，调用方据此跳过解析。
    /// </summary>
    private async Task<string> FetchHtmlAsync(Uri url, CancellationToken ct)
    {
        using var owned = CancellationTokenSource.CreateLinkedTokenSource(ct);
        owned.CancelAfter(_options.RequestTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, owned.Token)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !HtmlMediaTypes.Any(m => mediaType.StartsWith(m, StringComparison.OrdinalIgnoreCase)))
            return string.Empty;

        var declared = response.Content.Headers.ContentLength;
        if (declared is > 0 && declared > _options.MaxHtmlBytes) return string.Empty;

        await using var stream = await response.Content
            .ReadAsStreamAsync(owned.Token)
            .ConfigureAwait(false);

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var memory = new MemoryStream();
            long total = 0;

            while (total < _options.MaxHtmlBytes)
            {
                var want = (int)Math.Min(buffer.Length, _options.MaxHtmlBytes - total);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), owned.Token).ConfigureAwait(false);
                if (read <= 0) break;

                memory.Write(buffer, 0, read);
                total += read;
            }

            // 注意：C# 12 的 async 方法里不能用 Span（C# 13 才放开），这里落到数组。
            // 单页上限 4MB，这点拷贝可以接受。
            return Decode(memory.ToArray(), response.Content.Headers.ContentType?.CharSet);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Decode(byte[] bytes, string? charset)
    {
        // 先在 HTML 头部的 meta 里找 charset —— 中文站点常是 gbk 却没在响应头声明。
        var effective = charset ?? SniffCharset(bytes);

        if (!string.IsNullOrWhiteSpace(effective))
        {
            try
            {
                return Encoding.GetEncoding(effective.Trim().Trim('"')).GetString(bytes);
            }
            catch (ArgumentException)
            {
                // 不认识的编码名，退回 UTF-8。
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string? SniffCharset(ReadOnlySpan<byte> bytes)
    {
        var head = bytes.Length > 2048 ? bytes[..2048] : bytes;
        var text = Encoding.ASCII.GetString(head);
        var match = Regex.Match(text, @"charset\s*=\s*[""']?\s*(?<c>[\w\-]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["c"].Value : null;
    }

    private static string[] ExtractLinks(string html, Uri pageUrl)
    {
        // <base href> 会改变所有相对链接的基准，先取出来。
        var baseUri = pageUrl;
        var baseMatch = BaseHrefRegex.Match(html);
        if (baseMatch.Success && Uri.TryCreate(pageUrl, baseMatch.Groups["u"].Value, out var resolvedBase))
        {
            baseUri = resolvedBase;
        }

        var links = new List<string>();

        foreach (Match match in LinkRegex.Matches(html))
        {
            var value = match.Groups["u"].Value.Trim();
            if (value.Length == 0) continue;

            // 最常见的 HTML 实体，别为了完整解码引一个解析器。
            if (value.Contains('&'))
            {
                value = value
                    .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
                    .Replace("&#38;", "&", StringComparison.OrdinalIgnoreCase)
                    .Replace("&#x26;", "&", StringComparison.OrdinalIgnoreCase);
            }

            links.Add(value);
        }

        return links.ToArray();
    }

    private static bool TryResolve(string raw, Uri pageUrl, out Uri resolved)
    {
        resolved = null!;

        if (raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.StartsWith('#')) return false;

        if (!Uri.TryCreate(pageUrl, raw, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

        resolved = uri;
        return true;
    }

    private bool SameHost(Uri url) =>
        string.Equals(url.Host, _start.Host, StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikePage(Uri url)
    {
        var path = url.AbsolutePath;
        if (path.Length == 0 || path.EndsWith('/')) return true;

        var lastDot = path.LastIndexOf('.');
        var lastSlash = path.LastIndexOf('/');
        if (lastDot <= lastSlash) return true;   // 无扩展名，可能是伪静态页

        var ext = path[(lastDot + 1)..];
        return !BinaryExtensions.Contains(ext);
    }

    /// <summary>这些结尾等价于目录本身，用于把 /dir/index.html 和 /dir/ 归一。</summary>
    private static readonly string[] IndexPages =
    {
        "index.html", "index.htm", "default.html", "default.htm", "index.php", "index.aspx"
    };

    /// <summary>
    /// 去重用的规范化键：去 fragment、把目录默认页折回目录。
    /// 查询串必须保留（分页靠它），但 index 归一很关键 —— 否则「/ 和 /index.html」
    /// 会让同一份页面被爬两遍，整站规模直接翻倍。
    /// </summary>
    private static string Canonical(Uri url)
    {
        var builder = new UriBuilder(url) { Fragment = string.Empty };
        var path = builder.Path;

        foreach (var index in IndexPages)
        {
            if (!path.EndsWith("/" + index, StringComparison.OrdinalIgnoreCase)) continue;

            builder.Path = path[..^(index.Length)];
            break;
        }

        return builder.Uri.AbsoluteUri;
    }

    private static string FileNameOf(Uri url)
    {
        var name = Path.GetFileName(url.AbsolutePath);
        if (string.IsNullOrEmpty(name)) name = url.Host;

        try
        {
            return Uri.UnescapeDataString(name);
        }
        catch (UriFormatException)
        {
            return name;
        }
    }

    private async Task PolitenessAsync(CancellationToken ct)
    {
        if (_options.DelayBetweenRequests > TimeSpan.Zero)
            await Task.Delay(_options.DelayBetweenRequests, ct).ConfigureAwait(false);
    }

    private static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "请求超时",
        HttpRequestException http => http.Message,
        _ => ex.Message
    };

    public ValueTask DisposeAsync()
    {
        if (_ownsHttpClient) _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
