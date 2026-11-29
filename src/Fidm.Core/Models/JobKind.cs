namespace Fidm.Core.Models;

/// <summary>
/// 任务由哪个引擎执行。持久化进状态库（<c>jobs.Kind</c>），升级前的记录
/// 全部是 HTTP，所以枚举从 0 起必须保持 Http = 0。
/// </summary>
public enum JobKind
{
    /// <summary>HTTP/HTTPS，Range 分段引擎。</summary>
    Http = 0,

    /// <summary>BitTorrent：magnet / .torrent，按 piece 校验，进度是位图而不是段偏移。</summary>
    BitTorrent = 1,

    /// <summary>FTP。协议已识别，引擎尚未接入。</summary>
    Ftp = 2
}

public static class JobKindExtensions
{
    /// <summary>界面与日志里用的短标签。</summary>
    public static string Label(this JobKind kind) => kind switch
    {
        JobKind.BitTorrent => "BT",
        JobKind.Ftp => "FTP",
        _ => "HTTP"
    };
}
