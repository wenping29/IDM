using System.Text.RegularExpressions;

namespace Fidm.Core.Grab;

/// <summary>
/// 命中规则匹配器。规则故意只给两种语义，避免「我写的到底是通配符还是正则」这种含糊：
/// <list type="bullet">
/// <item>含 <c>*</c> 或 <c>?</c> → 通配符，整条路径全匹配（<c>*.tif</c> 可跨目录，即 <c>/a/b/x.tif</c> 也命中）</item>
/// <item>不含通配符 → 子串匹配（<c>dem</c> 命中 <c>/data/dem_10m.tif</c>）</item>
/// <item>以 <c>.</c> 开头 → 自动当扩展名，<c>.tif</c> 等价于 <c>*.tif</c></item>
/// </list>
/// 匹配目标是 URL 的路径部分（已 URL 解码），不含查询串。
/// </summary>
public sealed class GrabPatterns
{
    private readonly List<Func<string, bool>> _include = new();
    private readonly List<Func<string, bool>> _exclude = new();

    private GrabPatterns()
    {
    }

    public int IncludeCount => _include.Count;

    public static GrabPatterns Parse(
        IEnumerable<string>? include,
        IEnumerable<string>? exclude = null)
    {
        var patterns = new GrabPatterns();

        if (include is not null)
        {
            foreach (var pattern in include)
            {
                var rule = Build(pattern);
                if (rule is not null) patterns._include.Add(rule);
            }
        }

        if (exclude is not null)
        {
            foreach (var pattern in exclude)
            {
                var rule = Build(pattern);
                if (rule is not null) patterns._exclude.Add(rule);
            }
        }

        return patterns;
    }

    /// <summary>没有命中规则时一律不匹配 —— 空规则不该等于「抓全站」。</summary>
    public bool IsMatch(string path)
    {
        if (_include.Count == 0) return false;
        if (string.IsNullOrEmpty(path)) return false;

        var decoded = TryDecode(path);

        // 排除优先：先判排除，避免为大目录写一堆 include 例外。
        foreach (var rule in _exclude)
        {
            if (rule(decoded)) return false;
        }

        foreach (var rule in _include)
        {
            if (rule(decoded)) return true;
        }

        return false;
    }

    /// <summary>给前端回显用：把用户输入拆成规则列表。</summary>
    public static IReadOnlyList<string> Split(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();

        return raw
            .Split(new[] { ',', ';', '|', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();
    }

    private static Func<string, bool>? Build(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;

        var text = pattern.Trim();

        // ".tif" 这种写法太常见了，直接认成 "*.tif"。
        if (text[0] == '.') text = "*" + text;

        if (!text.Contains('*') && !text.Contains('?'))
        {
            return path => path.Contains(text, StringComparison.OrdinalIgnoreCase);
        }

        // 通配符 → 正则：先整体转义，再把转义后的 \* \? 还原成通配。
        var regex = "^" + Regex.Escape(text).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        var compiled = new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        return path => compiled.IsMatch(path);
    }

    private static string TryDecode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
