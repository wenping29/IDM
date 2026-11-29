using System.Text;
using System.Text.RegularExpressions;

namespace Fidm.Core.Links;

/// <summary>
/// 把任意文本里的下载链接拆出来并归一化。除了 http/https/ftp，还负责解开
/// 迅雷(<c>thunder://</c>)、旋风(<c>qqdl://</c>)、快车(<c>flashget://</c>) 这三种专用链：
/// 它们本身不是协议，只是把真实地址做了一次 base64（有的还套了 AA…ZZ / [FLASHGET] 标记）。
/// 解开后照常走 HTTP 引擎，所以「粘贴迅雷链直接能下」是这一层唯一新增的能力。
/// </summary>
public static partial class LinkParser
{
    /// <summary>
    /// 全角标点必须排除：一行里用「，」「；」并列多个链接时，
    /// 否则整段会被当成一个 URL 吞下去，最后一条被静默丢掉。
    /// magnet 的查询串里 &amp; 是合法字符，所以单独一条分支，不能套用同一套终止符。
    /// 专用链分支限定 base64 字符集，避免把紧跟其后的英文一起吞掉。
    /// </summary>
    [GeneratedRegex(
        @"(?:https?|ftp)://[^\s""'<>`\u3000-\u303F\uFF00-\uFFEF]+" +
        @"|magnet:\?[^\s""'<>`\u3000-\u303F\uFF00-\uFFEF]+" +
        @"|(?:thunder|qqdl|flashget)://[A-Za-z0-9+/=\-_]+" +
        @"|ed2k://[^\s""'<>`]+" +
        @"|(?:[A-Za-z]:[\\/]|\\\\)[^\s""'<>|*?\r\n]+\.torrent",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LinkPattern();

    /// <summary>链接末尾常被带上的标点，不属于地址本身。</summary>
    private static readonly char[] TrailingJunk = { ',', ';', '、', '，', '。', '）', ')', '>', '"', '\'' };

    private const string FlashgetTag = "[FLASHGET]";

    /// <summary>
    /// 按出现顺序提取并去重。<see cref="LinkSupport.Invalid"/> 仍会保留：
    /// eD2k 这类「认得出但不支持」的条目要告诉用户为什么不行，而不是静默消失。
    /// 只有完全解析不出协议（Kind 为 Unknown）的碎片才丢弃。
    /// </summary>
    public static IReadOnlyList<ParsedLink> Extract(string? text)
    {
        var result = new List<ParsedLink>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in LinkPattern().Matches(text))
        {
            var raw = match.Value.TrimEnd(TrailingJunk);
            if (raw.Length == 0) continue;

            var link = Parse(raw);
            if (link.Kind == LinkKind.Unknown) continue;

            if (seen.Add(DedupKey(link))) result.Add(link);
        }

        return result;
    }

    /// <summary>解析单条链接。不抛异常，解不开返回 <see cref="LinkKind.Unknown"/>。</summary>
    public static ParsedLink Parse(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0) return Unknown(text, "空链接");

        if (Starts(text, "magnet:")) return ParseMagnet(text);
        if (Starts(text, "thunder://")) return ParseWrapped(text, LinkKind.Thunder, "thunder://");
        if (Starts(text, "qqdl://")) return ParseWrapped(text, LinkKind.Qqdl, "qqdl://");
        if (Starts(text, "flashget://")) return ParseWrapped(text, LinkKind.Flashget, "flashget://");
        if (Starts(text, "ed2k://")) return ParseEd2k(text);
        if (TryParseTorrentPath(text, out var torrentLink)) return torrentLink;

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            {
                return new ParsedLink
                {
                    Raw = text,
                    Kind = LinkKind.Http,
                    Url = text,
                    Support = LinkSupport.Supported
                };
            }

            if (uri.Scheme == Uri.UriSchemeFtp)
            {
                return new ParsedLink
                {
                    Raw = text,
                    Kind = LinkKind.Ftp,
                    Url = text,
                    Support = LinkSupport.Pending,
                    Note = "FTP 引擎尚未接入"
                };
            }
        }

        return Unknown(text, "无法识别的链接");
    }

    private static ParsedLink ParseMagnet(string raw)
    {
        string? hash = null;
        string? name = null;

        var query = raw["magnet:?".Length..];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;

            var key = pair[..eq];
            var value = Unescape(pair[(eq + 1)..]);

            if (key.Equals("xt", StringComparison.OrdinalIgnoreCase))
            {
                // 可能有多条 xt，取第一条能认出来的 btih。
                if (hash is null && value.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase))
                {
                    hash = NormalizeInfoHash(value["urn:btih:".Length..]);
                }
            }
            else if (key.Equals("dn", StringComparison.OrdinalIgnoreCase) && name is null)
            {
                name = value;
            }
        }

        return new ParsedLink
        {
            Raw = raw,
            Kind = LinkKind.Magnet,
            Url = raw,
            InfoHash = hash,
            FileName = name,
            Support = hash is null ? LinkSupport.Invalid : LinkSupport.Supported,
            Note = hash is null ? "磁力链接缺少可用的 btih" : "BT 磁力链，需要节点交换元数据"
        };
    }

    /// <summary>
    /// 本地 .torrent 路径。不做「内容是不是 bencode」的校验：那是引擎的活，
    /// 这里只要求「绝对路径 + .torrent 后缀 + 文件存在」，避免把说明文字里的路径当链接。
    /// </summary>
    private static bool TryParseTorrentPath(string text, out ParsedLink link)
    {
        link = null!;

        if (!text.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) return false;

        string full;
        try
        {
            full = Path.GetFullPath(text);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!File.Exists(full)) return false;

        link = new ParsedLink
        {
            Raw = text,
            Kind = LinkKind.Torrent,
            Url = full,
            FileName = Path.GetFileName(full),
            Support = LinkSupport.Supported,
            Note = "种子文件"
        };

        return true;
    }

    /// <summary>
    /// 解开专用链：base64 → 去掉包装标记 → 递归解析内部地址。
    /// 迅雷链的包装是首尾各 2 个字符 AA / ZZ，快车是首尾各一个 [FLASHGET]，旋风是纯 base64。
    /// </summary>
    private static ParsedLink ParseWrapped(string raw, LinkKind kind, string prefix)
    {
        var decoded = DecodeBase64(raw[prefix.Length..]);
        if (decoded is null) return Broken(raw, kind, "专用链解码失败");

        decoded = Unwrap(decoded, kind).Trim();
        if (decoded.Length == 0) return Broken(raw, kind, "专用链内容为空");

        var inner = Parse(decoded);
        if (inner.Kind == LinkKind.Unknown) return Broken(raw, kind, $"专用链解出无法识别的内容：{decoded}");

        return inner with
        {
            Raw = raw,
            Kind = kind,
            Note = $"由{KindLabel(kind)}解出 {inner.KindName} 地址"
        };
    }

    /// <summary>eD2k：<c>ed2k://|file|name|size|hash|/</c>。认得出但下不了，所以标 Invalid 并说明原因。</summary>
    private static ParsedLink ParseEd2k(string raw)
    {
        var body = raw["ed2k://".Length..];
        var parts = body.Split('|', StringSplitOptions.RemoveEmptyEntries);

        // parts[0] 是类型（file / server），file 型才有 文件名 大小 哈希 三段。
        if (parts.Length < 4 || !parts[0].Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            return Broken(raw, LinkKind.Ed2k, "eD2k 链接格式不完整");
        }

        var size = long.TryParse(parts[2], out var parsed) ? parsed : -1;

        return new ParsedLink
        {
            Raw = raw,
            Kind = LinkKind.Ed2k,
            InfoHash = parts[3].ToLowerInvariant(),
            FileName = parts[1],
            SizeBytes = size,
            Support = LinkSupport.Invalid,
            Note = "eD2k 需要 eMule 协议栈，当前版本不支持"
        };
    }

    private static string Unwrap(string decoded, LinkKind kind) => kind switch
    {
        LinkKind.Thunder when decoded.Length > 4
                              && decoded.StartsWith("AA", StringComparison.Ordinal)
                              && decoded.EndsWith("ZZ", StringComparison.Ordinal)
            => decoded[2..^2],

        LinkKind.Flashget when decoded.StartsWith(FlashgetTag, StringComparison.Ordinal)
                              && decoded.EndsWith(FlashgetTag, StringComparison.Ordinal)
            => decoded[FlashgetTag.Length..^FlashgetTag.Length],

        _ => decoded
    };

    /// <summary>base64 容错解码：兼容 URL-safe 字母表与缺失的 = 补齐，失败返回 null。</summary>
    private static string? DecodeBase64(string value)
    {
        var text = value.Trim().Replace('-', '+').Replace('_', '/');

        // 去掉专用链末尾可能被一起复制进来的分隔符。
        text = text.TrimEnd('.', ',', ';', '）', ')');

        switch (text.Length % 4)
        {
            case 2: text += "=="; break;
            case 3: text += "="; break;
            case 1: return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(text));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>btih 有 40 位 hex 和 32 位 base32 两种写法，统一成小写 hex。</summary>
    private static string? NormalizeInfoHash(string value)
    {
        if (value.Length == 40 && value.All(Uri.IsHexDigit)) return value.ToLowerInvariant();
        if (value.Length == 32) return Base32ToHex(value);
        return null;
    }

    /// <summary>RFC 4648 base32（A-Z2-7）→ 小写 hex。BT 的 v1 哈希是 20 字节，其他长度一律不认。</summary>
    private static string? Base32ToHex(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        var buffer = 0;
        var bits = 0;
        var bytes = new List<byte>(20);

        foreach (var c in value.ToUpperInvariant())
        {
            var index = alphabet.IndexOf(c);
            if (index < 0) return null;

            buffer = (buffer << 5) | index;
            bits += 5;

            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        return bytes.Count == 20 ? Convert.ToHexString(bytes.ToArray()).ToLowerInvariant() : null;
    }

    /// <summary>magnet 的 dn 可能是百分号编码，解不开就原样用。</summary>
    private static string Unescape(string value)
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

    /// <summary>
    /// 去重键：BT 用 infohash（同一资源的不同 magnet 写法应合并），其余用
    /// scheme/host/端口 + 路径。路径大小写敏感，所以整串不转小写。
    /// </summary>
    private static string DedupKey(ParsedLink link)
    {
        if (link.InfoHash is { Length: > 0 } hash) return $"{link.Kind}:{hash}";

        if (link.Url is { Length: > 0 } url
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Host.Length > 0)
        {
            return $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}:{uri.Port}{uri.PathAndQuery}";
        }

        return link.Raw;
    }

    private static ParsedLink Unknown(string raw, string note) => new()
    {
        Raw = raw,
        Kind = LinkKind.Unknown,
        Support = LinkSupport.Invalid,
        Note = note
    };

    private static ParsedLink Broken(string raw, LinkKind kind, string note) => new()
    {
        Raw = raw,
        Kind = kind,
        Support = LinkSupport.Invalid,
        Note = note
    };

    private static string KindLabel(LinkKind kind) => kind switch
    {
        LinkKind.Thunder => "迅雷链",
        LinkKind.Qqdl => "旋风链",
        LinkKind.Flashget => "快车链",
        _ => "专用链"
    };

    private static bool Starts(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
