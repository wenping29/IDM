using System.Text.Json.Serialization;

namespace Fidm.Core.Models;

public enum JobStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Canceled = 4,

    /// <summary>
    /// 进程正常退出导致的中断，与用户主动 <see cref="Canceled"/> 区分：暂停的任务下次启动会继续，
    /// 取消的任务不会。硬杀进程来不及写这个状态，快照里会残留 Running，恢复时同等对待。
    /// </summary>
    Paused = 5
}

/// <summary>
/// 一个下载任务的完整状态。序列化后即为断点续传所需的全部信息。
/// </summary>
public sealed class DownloadJob
{
    /// <summary>由 URL + 目标路径推导的稳定 Id，同一个任务重跑可命中续传。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 执行该任务的引擎。BT 任务的分段/哈希/进度语义与 HTTP 完全不同，
    /// 恢复时必须先看这个字段再决定调哪个引擎，不能靠 Url 前缀猜。
    /// </summary>
    public JobKind Kind { get; set; } = JobKind.Http;

    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// 落盘位置。HTTP 是文件全路径；BT 是「保存根目录 + 种子名」，
    /// 多文件种子下面是一个目录，用这个字段给界面显示与「打开所在目录」。
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    // ---------- 以下仅 BT 任务使用 ----------

    /// <summary>BT 保存根目录。种子的内容会落在它下面（单文件即 <c>root/name</c>）。</summary>
    public string? SaveDirectory { get; set; }

    /// <summary>v1 info hash（40 位小写十六进制）。BT 任务的幂等键就是它。</summary>
    public string? InfoHash { get; set; }

    /// <summary>种子名（多文件种子就是顶层目录名）。magnet 要等元数据到手才有值。</summary>
    public string? TorrentName { get; set; }

    /// <summary>piece 长度，用来把「已完成 piece 数」换算成字节。</summary>
    public int PieceLength { get; set; }

    /// <summary>piece 总数。为 0 表示元数据还没到手。</summary>
    public int PieceCount { get; set; }

    /// <summary>已完成 piece 数。BT 没有段偏移，进度就是这个计数 + 位图。</summary>
    public int PiecesDone { get; set; }

    /// <summary>
    /// piece 位图（base64，第 i 位=1 表示第 i 块已落盘且校验通过）。
    /// 只用于重启后立刻显示进度——真正的续传由 MonoTorrent 的 fastresume 负责。
    /// </summary>
    public string? PieceBitmap { get; set; }

    /// <summary>文件总字节数；未知时为 -1。</summary>
    public long TotalBytes { get; set; } = -1;

    /// <summary>服务器是否支持 Range 分段请求（判定依据：探测请求返回 206）。</summary>
    public bool SupportsRange { get; set; }

    /// <summary>校验字段。续传前必须与服务器当前值一致，否则源文件已变，需重下。</summary>
    public string? ETag { get; set; }

    public string? LastModified { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Pending;

    /// <summary>期望哈希（用户指定或从响应头/侧车发现）。为 null 时只计算不比对。</summary>
    public HashSpec? ExpectedHash { get; set; }

    /// <summary>下载完成后实际算出的哈希（小写十六进制）。</summary>
    public string? ActualHash { get; set; }

    /// <summary>true=一致，false=不一致，null=无期望值或未校验。</summary>
    public bool? HashVerified { get; set; }

    public string? HashError { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public string? Error { get; set; }

    public List<Segment> Segments { get; set; } = new();

    [JsonIgnore]
    public bool IsBitTorrent => Kind == JobKind.BitTorrent;

    [JsonIgnore]
    public long DownloadedBytes
    {
        get
        {
            // BT 没有段：已落盘的字节 = 已完成 piece 数 × piece 长度。
            // 末片可能不满，所以最后再按 TotalBytes 截断，避免出现 101%。
            if (Kind == JobKind.BitTorrent)
            {
                if (PieceCount <= 0 || PieceLength <= 0) return 0;

                var done = Math.Clamp(PiecesDone, 0, PieceCount);
                var bytes = (long)done * PieceLength;
                return TotalBytes > 0 ? Math.Min(bytes, TotalBytes) : bytes;
            }

            lock (Segments) return Segments.Sum(s => s.Done);
        }
    }

    [JsonIgnore]
    public double Percent
    {
        get
        {
            if (TotalBytes <= 0) return 0;
            return Math.Min(100d, DownloadedBytes * 100d / TotalBytes);
        }
    }
}
