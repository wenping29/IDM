namespace Fidm.Core;

public sealed class FidmOptions
{
    /// <summary>同一文件最多几条连接并行。FIDM 上限 32，实际 8~16 是最优区间。</summary>
    public int MaxConnections { get; set; } = 8;

    /// <summary>
    /// 每个任务的连接预留下限。实际连接池按「任务数 × max(MaxConnections, 本值)」开，
    /// 上限 256 条，见 <c>DownloadEngine.CreateDefaultClient</c>。
    /// </summary>
    public int MaxConnectionsPerServer { get; set; } = 16;

    /// <summary>切分阈值下限。小于该值的剩余量不再拆分，避免段过碎导致握手开销压过收益。</summary>
    public long MinSegmentBytes { get; set; } = 1L * 1024 * 1024;

    /// <summary>
    /// 初始分段时单段的下限，默认 256KB。这个值和 <see cref="MinSegmentBytes"/> 分工不同：
    /// 前者决定「一开始切几段」（段数 = 并发上限），后者决定「运行中还能不能再切」。
    /// 初始值过大是并发跑不满的主因——按 1MB 切，2.3MB 的文件只切 2 段，8 条连接有 6 条空转。
    /// </summary>
    public long MinInitialSegmentBytes { get; set; } = 256L * 1024;

    /// <summary>全局限速（字节/秒）。0 表示不限速。</summary>
    public long MaxBytesPerSecond { get; set; }

    /// <summary>单段最大重试次数。</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>
    /// 同时进行的任务数上限。每个任务内部还有 MaxConnections 条连接，
    /// 两者相乘才是真实并发连接数，别一起调大。
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 3;

    /// <summary>指数退避的基准延迟。</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>进度快照落盘间隔，越小越不易丢进度，IO 越频繁。</summary>
    public TimeSpan ProgressFlushInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>进度采样/上报间隔。</summary>
    public TimeSpan ProgressReportInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>单次读取缓冲区大小。64KB 是吞吐与内存的平衡点。</summary>
    public int BufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// 单次读取停滞超时。HttpClient.Timeout 是无限的（大文件必需），
    /// 所以必须靠这个兜住「连接建立后服务器不再吐数据」的挂死场景。
    /// </summary>
    public TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public string UserAgent { get; set; } = "FidmSb/0.1 (+https://localhost)";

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

    /// <summary>进度状态目录（续传元数据）。JSON 后端直接放快照文件，SQLite 后端默认放 state.db。</summary>
    public string StateDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FidmSb", "state");

    /// <summary>进度持久化后端。默认 SQLite：任务上千后 JSON 的目录扫描与整份重写都会拖慢启动。</summary>
    public Storage.ProgressStoreBackend StorageBackend { get; set; } = Storage.ProgressStoreBackend.Sqlite;

    /// <summary>SQLite 库文件路径。null 表示 <c>{StateDirectory}/state.db</c>。</summary>
    public string? DatabasePath { get; set; }

    /// <summary>
    /// 首次使用 SQLite 时，把 StateDirectory 下的旧 JSON 快照导入并归档到
    /// <c>legacy-json/</c>。关闭后升级即丢全部断点。
    /// </summary>
    public bool MigrateJsonOnStartup { get; set; } = true;

    /// <summary>库文件实际路径。</summary>
    public string ResolveDatabasePath() => string.IsNullOrWhiteSpace(DatabasePath)
        ? Path.Combine(StateDirectory, "state.db")
        : Path.GetFullPath(DatabasePath);

    /// <summary>启动时是否自动恢复未完成任务（Pending / Running / Paused）。</summary>
    public bool ResumeOnStartup { get; set; } = true;

    /// <summary>启动后延迟多久开始恢复，给宿主（API/窗口）留出就绪时间。</summary>
    public TimeSpan RecoveryStartupDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 启动时是否也重试 Failed 的任务。默认关闭：失败多半是源站 404 / 需要登录，
    /// 每次开机重试一批只会白耗带宽。
    /// </summary>
    public bool RetryFailedOnStartup { get; set; }

    /// <summary>进程退出时等待在途任务落盘并转为 Paused 的宽限期。</summary>
    public TimeSpan ShutdownGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 默认下载目录。落在最后一块非系统盘根目录下的 FIDM Downloads，
    /// 单盘机或无写权限时才退回 <c>~/Downloads</c>，规则见 <see cref="DefaultDownloadDirectory"/>。
    /// </summary>
    public string DownloadDirectory { get; set; } = DefaultDownloadDirectory.Resolve();

    // ---------- BitTorrent ----------

    /// <summary>
    /// BT 监听端口。0 交给系统分配；被占用时会自动退回 0。
    /// 固定的入站端口能显著提升连通率，默认值取 BT 传统区间首个端口。
    /// </summary>
    public int BtListenPort { get; set; } = 6881;

    /// <summary>是否启用 DHT。magnet 没有 tracker 时全靠它找节点，关掉基本等于下不动。</summary>
    public bool BtEnableDht { get; set; } = true;

    /// <summary>单个 BT 任务的最大连接数。MonoTorrent 默认 60，再多主要是抢上传槽。</summary>
    public int BtMaxConnections { get; set; } = 60;

    /// <summary>
    /// BT 上传限速（字节/秒，0 不限）。下载自己的文件时也在给别的节点传，
    /// 不限上行会把家用宽带的上传打满，连带拖慢下载。
    /// </summary>
    public int BtMaxUploadBytesPerSecond { get; set; } = 32 * 1024;

    /// <summary>
    /// magnet 等待元数据（BEP 9）的上限。超过就判失败——没有节点的种子等多久都还是 0%。
    /// 设 0 表示无限等待。
    /// </summary>
    public TimeSpan BtMetadataTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 是否尝试 UPnP / NAT-PMP 端口映射。默认关闭：会在局域网里广播，
    /// 企业网关上常被当成异常流量，收益又不稳定。
    /// </summary>
    public bool BtAllowPortForwarding { get; set; }

    /// <summary>
    /// BT 缓存目录（fastresume、磁力元数据、种子副本）。null 表示
    /// <c>{StateDirectory}/bt</c>。这几样都是「丢了就重下」的性质，但留着能免掉整盘重校验。
    /// </summary>
    public string? BtCacheDirectory { get; set; }

    public string ResolveBtCacheDirectory() => string.IsNullOrWhiteSpace(BtCacheDirectory)
        ? Path.Combine(StateDirectory, "bt")
        : Path.GetFullPath(BtCacheDirectory!);
}
