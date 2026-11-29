namespace Fidm.Core.BitTorrent;

/// <summary>BT 任务的三种来源形态。</summary>
public enum TorrentSourceKind
{
    /// <summary>magnet:?xt=urn:btih:…，元数据要靠 DHT / 节点交换。</summary>
    Magnet,

    /// <summary>本地 .torrent 文件，元数据现成。</summary>
    TorrentFile,

    /// <summary>http(s) 上的 .torrent，先下载种子再下载内容。</summary>
    TorrentUrl
}

public sealed record TorrentSource(TorrentSourceKind Kind, string Value)
{
    /// <summary>本地文件形态时的绝对路径。</summary>
    public string? FilePath => Kind == TorrentSourceKind.TorrentFile ? Value : null;

    public string? Url => Kind == TorrentSourceKind.TorrentUrl ? Value : null;
}

/// <summary>
/// 判断一个输入该不该进 BT 引擎。
/// 刻意只认「magnet:」「.torrent 后缀」两类：靠 Content-Type 猜会把普通下载
/// 也吸进来，而 BT 引擎不接受单个文件的 Range 语义，误判的代价是任务直接失败。
/// </summary>
public static class TorrentSources
{
    private const string TorrentExtension = ".torrent";

    public static TorrentSource? Detect(string? source)
    {
        var text = source?.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        if (text.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            return new TorrentSource(TorrentSourceKind.Magnet, text);

        if (text.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(text, UriKind.Absolute, out var fileUri))
        {
            var local = fileUri.LocalPath;
            return IsTorrentPath(local)
                ? new TorrentSource(TorrentSourceKind.TorrentFile, local)
                : null;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            // 查票参数不算后缀：/down.php?id=1&file=x.torrent 这种只能靠路径判断。
            return IsTorrentPath(uri.AbsolutePath)
                ? new TorrentSource(TorrentSourceKind.TorrentUrl, text)
                : null;
        }

        // 本地路径（含 UNC）——只认 .torrent 结尾且文件确实存在，
        // 否则把「复制了一段带 .torrent 字样的说明文字」也当任务。
        return IsTorrentPath(text) && File.Exists(text)
            ? new TorrentSource(TorrentSourceKind.TorrentFile, Path.GetFullPath(text))
            : null;
    }

    public static bool LooksLikeTorrent(string? source) => Detect(source) is not null;

    private static bool IsTorrentPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.EndsWith(TorrentExtension, StringComparison.OrdinalIgnoreCase);
}
