namespace Fidm.Core.Grab;

/// <summary>
/// 站点抓取参数。所有上限都是硬上限：宁可截断也不让一次「抓一下」变成全站爬取。
/// </summary>
public sealed class GrabOptions
{
    /// <summary>入口地址，必须含路径（<c>https://site/dir/</c> 与 <c>https://site/dir</c> 解析结果不同）。</summary>
    public string StartUrl { get; init; } = string.Empty;

    /// <summary>命中规则，见 <see cref="GrabPatterns"/>：含 */? 按通配符全路径匹配，否则按子串匹配。</summary>
    public IReadOnlyList<string> IncludePatterns { get; init; } = Array.Empty<string>();

    /// <summary>排除规则，优先级高于命中规则。</summary>
    public IReadOnlyList<string> ExcludePatterns { get; init; } = Array.Empty<string>();

    /// <summary>跟进深度。0 = 只解析入口页，1 = 再跟进一层。</summary>
    public int MaxDepth { get; init; } = 1;

    /// <summary>最多抓多少个 HTML 页面。</summary>
    public int MaxPages { get; init; } = 200;

    /// <summary>最多收集多少个匹配文件。</summary>
    public int MaxMatches { get; init; } = 500;

    /// <summary>
    /// 是否限制在同主机。开启时外站链接既不跟进也不算匹配 —— 否则一个外链就能把你带出站外。
    /// </summary>
    public bool SameHostOnly { get; init; } = true;

    /// <summary>两次页面请求之间的间隔，礼貌爬取。</summary>
    public TimeSpan DelayBetweenRequests { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>单页请求超时。抓取用有限超时，和下载的无限超时不是一回事。</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>单个 HTML 最多读多少字节，防止把巨型页面整个拉进内存。</summary>
    public long MaxHtmlBytes { get; init; } = 4 * 1024 * 1024;

    public string UserAgent { get; init; } = "FidmSb/0.2 (+https://localhost)";
}

public sealed record GrabMatch(string Url, string FileName, string Path, int Depth);

public sealed record GrabError(string Url, string Message);

public sealed record GrabPageEvent(string Url, int Depth, int Links, int Matches);

public sealed class GrabResult
{
    public List<GrabMatch> Matches { get; } = new();

    public List<GrabError> Errors { get; } = new();

    /// <summary>实际解析的 HTML 页面数。</summary>
    public int PagesCrawled { get; set; }

    /// <summary>见过的候选 URL 总数（含去重前）。</summary>
    public int UrlsSeen { get; set; }

    /// <summary>是否因为触到页数/匹配数上限而提前结束。</summary>
    public bool Truncated { get; set; }

    public TimeSpan Elapsed { get; set; }
}
