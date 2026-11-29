namespace Fidm.Core.Links;

/// <summary>
/// 一条已识别链接的解析结果。专用链（迅雷/旋风/快车）在这里被还原成真实地址，
/// 调用方只看 <see cref="Url"/> 与 <see cref="Support"/>，不必知道它原本长什么样。
/// </summary>
public sealed record ParsedLink
{
    /// <summary>原始输入片段，保留给界面显示与错误信息定位。</summary>
    public required string Raw { get; init; }

    public required LinkKind Kind { get; init; }

    /// <summary>
    /// 可直接交给传输门面的地址：专用链解开后是原始地址，magnet 是它自己，
    /// .torrent 是本地绝对路径。只有 eD2k 这类「认得出但不支持」的为 null。
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// 内容哈希。BT 的是 info hash（40 位小写十六进制，base32 写法已转成 hex）；
    /// eD2k 的是 MD4 文件哈希（32 位小写十六进制）。两者长度不同，按 <see cref="Kind"/> 区分。
    /// </summary>
    public string? InfoHash { get; init; }

    /// <summary>可读文件名：magnet 的 dn 参数、eD2k 的文件名，或地址末段。</summary>
    public string? FileName { get; init; }

    /// <summary>文件大小，未知为 -1。只有 eD2k 链接自带这个信息。</summary>
    public long SizeBytes { get; init; } = -1;

    public required LinkSupport Support { get; init; }

    /// <summary>面向用户的一句话说明，例如「需要 BT 引擎」「由迅雷链解出」。可为空。</summary>
    public string? Note { get; init; }

    /// <summary>协议的可读名字，用于界面提示。</summary>
    public string KindName => Kind switch
    {
        LinkKind.Http => "HTTP",
        LinkKind.Ftp => "FTP",
        LinkKind.Magnet => "磁力",
        LinkKind.Torrent => "种子",
        LinkKind.Thunder => "迅雷链",
        LinkKind.Qqdl => "旋风链",
        LinkKind.Flashget => "快车链",
        LinkKind.Ed2k => "eD2k",
        _ => "未知"
    };
}
