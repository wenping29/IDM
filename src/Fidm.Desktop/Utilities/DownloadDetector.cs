using System.IO;

namespace Fidm.Desktop.Utilities;

/// <summary>一条被判定为「像文件」的链接，用于剪贴板提示框展示。</summary>
public sealed record DownloadCandidate(string Url, string DisplayName, string Host);

/// <summary>
/// 判断剪贴板里的一坨文本值不值得弹框。
/// 关键是把「普通网页链接」排除掉：否则用户每复制一个页面地址都会被打断，
/// 这种功能一旦烦人就会被立刻关掉，等于没做。
/// </summary>
public static class DownloadDetector
{
    /// <summary>文件类扩展名。刻意不含 .html/.php/.aspx 这些页面。</summary>
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst",
        ".iso", ".img", ".exe", ".msi", ".msix", ".apk", ".dmg", ".pkg", ".deb", ".rpm",
        ".pdf", ".epub", ".mobi", ".chm",
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm",
        ".mp3", ".flac", ".wav", ".aac", ".m4a",
        ".tif", ".tiff", ".dem", ".shp", ".gpkg", ".las", ".laz", ".hgt", ".asc",
        ".kml", ".kmz", ".nc", ".hdf", ".h5", ".grd", ".img",
        ".csv", ".tsv", ".bin", ".dat", ".sqlite", ".db", ".pbf", ".mbtiles",
        ".dll", ".jar", ".whl", ".nupkg", ".vsix", ".crx", ".xapk"
    };

    /// <summary>这些主机上的路径即使没有扩展名也基本是文件（对象存储 / 发布产物的签名地址）。</summary>
    private static readonly string[] DownloadHosts =
    {
        "release-assets.githubusercontent.com",
        "objects.githubusercontent.com",
        "codeload.github.com",
        "raw.githubusercontent.com",
        "blob.core.windows.net",
        "s3.amazonaws.com",
        "storage.googleapis.com",
        "sourceforge.net"
    };

    /// <summary>签名地址把真实文件名放在查询串里，见 S3 预签名与各类 CDN。</summary>
    private static readonly string[] QueryHints = { "response-content-disposition", "filename=", "download=" };

    private const int MaxCandidates = 100;

    public static List<DownloadCandidate> Detect(string? text)
    {
        var result = new List<DownloadCandidate>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        foreach (var url in UrlBatch.Parse(text))
        {
            if (result.Count >= MaxCandidates) break;
            if (!IsDownloadLike(url, out var uri)) continue;

            result.Add(new DownloadCandidate(url, GuessName(uri), uri.Host));
        }

        return result;
    }

    private static bool IsDownloadLike(string url, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        uri = parsed;

        var path = uri.AbsolutePath;
        var extension = Path.GetExtension(path);
        var host = uri.Host.ToLowerInvariant();

        // GitHub 的 /blob/、/tree/ 是网页视图，路径里的扩展名属于「正在浏览的文件」，
        // 点开会是 HTML 而不是文件。必须在扩展名判断之前排除，否则永远命中不了这条规则。
        if ((host == "github.com" || host.EndsWith(".github.com", StringComparison.Ordinal)) &&
            (path.Contains("/blob/", StringComparison.OrdinalIgnoreCase) ||
             path.Contains("/tree/", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (extension.Length > 0 && FileExtensions.Contains(extension)) return true;

        // .tar.gz 这类双扩展名，Path.GetExtension 只给 .gz，已被上面覆盖；这里补其余组合。
        var lower = path.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tar.xz", StringComparison.Ordinal)) return true;

        foreach (var known in DownloadHosts)
        {
            if (host == known || host.EndsWith("." + known, StringComparison.Ordinal)) return true;
        }

        var query = uri.Query.ToLowerInvariant();
        foreach (var hint in QueryHints)
        {
            if (query.Contains(hint, StringComparison.Ordinal)) return true;
        }

        // 路径里明确带 download 段（/download/、/download.php?id=…）也算。
        return path.Contains("/download", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>展示用的名字：优先路径末段，其次查询串里的 filename=，最后退回主机名。</summary>
    private static string GuessName(Uri uri)
    {
        var segment = uri.Segments.LastOrDefault()?.Trim('/');
        if (!string.IsNullOrEmpty(segment))
        {
            var decoded = Uri.UnescapeDataString(segment);

            // 路径末段是 GUID / 纯哈希时没有意义，宁可显示主机名。
            if (decoded.Length > 0 && (decoded.Contains('.') || !IsOpaque(decoded))) return decoded;
        }

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            if (index <= 0) continue;

            var key = pair[..index];
            if (!key.Equals("filename", StringComparison.OrdinalIgnoreCase)) continue;

            var value = Uri.UnescapeDataString(pair[(index + 1)..]).Trim('"');
            if (value.Length > 0) return value;
        }

        return uri.Host;
    }

    /// <summary>形如 GUID 或 32/40 位哈希的末段，对用户没有信息量。</summary>
    private static bool IsOpaque(string segment)
    {
        var hex = 0;
        var separators = 0;

        foreach (var c in segment)
        {
            if (char.IsAsciiHexDigit(c)) hex++;
            else if (c is '-' or '_') separators++;
            else return false;
        }

        return hex >= 24 && hex + separators == segment.Length;
    }
}
