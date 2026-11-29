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

    public string Url { get; set; } = string.Empty;

    public string FilePath { get; set; } = string.Empty;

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
    public long DownloadedBytes
    {
        get
        {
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
