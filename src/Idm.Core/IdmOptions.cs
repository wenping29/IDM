namespace Idm.Core;

public sealed class IdmOptions
{
    /// <summary>同一文件最多几条连接并行。IDM 上限 32，实际 8~16 是最优区间。</summary>
    public int MaxConnections { get; set; } = 8;

    /// <summary>HttpClient 连接池上限，应 >= MaxConnections。</summary>
    public int MaxConnectionsPerServer { get; set; } = 16;

    /// <summary>切分阈值下限。小于该值的剩余量不再拆分，避免段过碎导致握手开销压过收益。</summary>
    public long MinSegmentBytes { get; set; } = 1L * 1024 * 1024;

    /// <summary>全局限速（字节/秒）。0 表示不限速。</summary>
    public long MaxBytesPerSecond { get; set; }

    /// <summary>单段最大重试次数。</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>指数退避的基准延迟。</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>进度快照落盘间隔，越小越不易丢进度，IO 越频繁。</summary>
    public TimeSpan ProgressFlushInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>进度采样/上报间隔。</summary>
    public TimeSpan ProgressReportInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>单次读取缓冲区大小。64KB 是吞吐与内存的平衡点。</summary>
    public int BufferSize { get; set; } = 64 * 1024;

    public string UserAgent { get; set; } = "IdmSb/0.1 (+https://localhost)";

    /// <summary>是否在下载完成后计算并比对哈希。</summary>
    public bool VerifyEnabled { get; set; } = true;

    /// <summary>
    /// 是否把纯 32 位十六进制的 ETag 当作 MD5。
    /// 默认关闭：S3 多段上传的 ETag 是 md5-of-md5s，nginx 的是 mtime-size，直接当 MD5 会误判。
    /// </summary>
    public bool TrustETagAsMd5 { get; set; }

    /// <summary>没有期望哈希时，尝试拉取 <c>{url}.sha256/.sha512/.md5</c> 侧车文件。</summary>
    public bool TrySidecarHash { get; set; } = true;

    /// <summary>哈希不一致时是否自动清空重下一次。</summary>
    public bool RepairOnMismatch { get; set; }

    /// <summary>进度状态目录（续传元数据）。</summary>
    public string StateDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IdmSb", "state");

    /// <summary>默认下载目录。</summary>
    public string DownloadDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}
