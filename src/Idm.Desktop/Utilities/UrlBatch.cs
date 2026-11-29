using System.Text.RegularExpressions;

namespace Idm.Desktop.Utilities;

/// <summary>
/// 把用户粘贴或拖进来的一坨文本拆成可下载的链接列表。
/// 输入形态很杂：一行一个、标题+换行+链接、markdown 列表、网页里框选复制的多行、
/// 甚至一行里用空格并列了多个链接，所以不能只按行切。
/// </summary>
public static partial class UrlBatch
{
    /// <summary>与 JobRegistry 的单次批量上限一致，超出的截断。</summary>
    public const int MaxCount = 500;

    /// <summary>
    /// 全角标点必须排除：一行里用「，」「；」并列多个链接时，
    /// 否则整段会被当成一个 URL 吞下去，最后一条被静默丢掉。
    /// </summary>
    [GeneratedRegex(@"https?://[^\s""'<>`\u3000-\u303F\uFF00-\uFFEF]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LinkPattern();

    /// <summary>链接末尾常被带上的标点，不属于地址本身。</summary>
    private static readonly char[] TrailingJunk = { ',', ';', '、', '，', '。', '）', ')', '>', '"', '\'' };

    /// <summary>解析并按出现顺序去重（忽略大小写）。不抛异常，非法内容直接丢弃。</summary>
    public static List<string> Parse(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            // 一行里可能同时有标题和多个链接（浏览器多选拖拽），逐个取出。
            var matches = LinkPattern().Matches(trimmed);
            if (matches.Count == 0) continue;

            foreach (Match match in matches)
            {
                var url = match.Value.TrimEnd(TrailingJunk);
                if (url.Length == 0) continue;

                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
                if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) continue;
                if (string.IsNullOrEmpty(uri.Host)) continue;

                // 去重只忽略 scheme / host / 端口 的大小写：路径和查询串是大小写敏感的，
                // 一律忽略会把 /Same.zip 和 /same.zip 当成同一个文件，默默少下一个。
                var key = $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}:{uri.Port}{uri.PathAndQuery}";
                if (seen.Add(key)) result.Add(url);
            }
        }

        return result;
    }
}
