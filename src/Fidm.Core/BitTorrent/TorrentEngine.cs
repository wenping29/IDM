using System.Collections.Concurrent;
using System.Diagnostics;
using Fidm.Core.Engine;
using Fidm.Core.Models;
using Fidm.Core.Storage;
using MonoTorrent;
using MonoTorrent.Client;

namespace Fidm.Core.BitTorrent;

/// <summary>
/// BitTorrent 引擎（MonoTorrent 封装）。
///
/// 与 HTTP 引擎的分工：
/// <list type="bullet">
/// <item>HTTP 按字节区间切段，进度是「每段 Done 偏移」，续传靠自己的状态库；</item>
/// <item>BT 按 piece 校验，进度是「哪些 piece 已有」，续传靠 MonoTorrent 的 fastresume。</item>
/// </list>
/// 两者唯一共享的是任务外壳 <see cref="DownloadJob"/> 与状态库。
///
/// 生命周期：一个进程一个 <see cref="ClientEngine"/>（监听端口、DHT 路由表、连接池都是全局资源），
/// 每个任务一个 <see cref="TorrentManager"/>。引擎懒创建——只用 HTTP 的进程不会白占 6881 端口。
/// </summary>
public sealed class TorrentEngine : IAsyncDisposable
{
    /// <summary>种子文件本体很小，超过这个大小基本是拿错了地址（比如返回了 HTML 错误页）。</summary>
    private const int MaxTorrentFileBytes = 8 * 1024 * 1024;

    private readonly FidmOptions _options;
    private readonly IProgressStore _store;
    private readonly bool _ownsStore;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TorrentManager> _managers = new();

    private ClientEngine? _client;
    private bool _disposed;

    public TorrentEngine(FidmOptions options, IProgressStore? store = null, HttpClient? httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ownsStore = store is null;
        _store = store ?? ProgressStoreFactory.Create(options);

        if (httpClient is null)
        {
            // 只用来取 .torrent 本体，不参与内容下载，所以单个默认 client 足够。
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
        }
    }

    /// <summary>阶段提示（等待元数据、校验已有数据），供 CLI 输出。</summary>
    public event Action<string>? StageChanged;

    /// <summary>当前 BT 引擎占用的监听端口；引擎未启动时为 0。</summary>
    public int ListenPort => _client?.Settings.ListenPort ?? 0;

    /// <summary>
    /// 探测并登记一个 BT 任务，不开始传输。
    /// <paramref name="expectedHash"/> 在这里没有意义：BT 的每个 piece 自带 SHA1，
    /// 下载过程本身就是逐块校验，外部再给一个全文件哈希只会白算一遍。
    /// </summary>
    /// <param name="saveDirectory">保存根目录。为 null 时用 <see cref="FidmOptions.DownloadDirectory"/>。</param>
    /// <param name="knownInfoHash">恢复任务时已知的 infohash，用于命中本地种子缓存、免去重新下载 .torrent。</param>
    public async Task<DownloadJob> PrepareAsync(
        string source,
        string? saveDirectory = null,
        CancellationToken ct = default,
        string? knownInfoHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var detected = TorrentSources.Detect(source)
            ?? throw new ArgumentException($"不是 BT 来源（需要 magnet: 或 .torrent）：{source}", nameof(source));

        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(saveDirectory)
            ? _options.DownloadDirectory
            : saveDirectory);

        var (torrent, magnet) = await LoadSourceAsync(detected, knownInfoHash, ct).ConfigureAwait(false);

        var infoHash = (torrent?.InfoHash ?? magnet!.InfoHash).ToHex();

        var saved = await _store.LoadAsync(JobIdentity.From($"bt://{infoHash}", root), ct).ConfigureAwait(false);
        if (saved is not null && saved.Kind != JobKind.BitTorrent) saved = null;

        // 名字来源优先级：种子元数据 > 上次记录 > magnet 的 dn > infohash 前缀。
        var name = torrent?.Name;
        if (string.IsNullOrWhiteSpace(name)) name = saved?.TorrentName;
        if (string.IsNullOrWhiteSpace(name)) name = magnet?.Name;
        if (string.IsNullOrWhiteSpace(name)) name = infoHash[..12];

        var job = new DownloadJob
        {
            // infohash 是 BT 的天然幂等键：同一个种子从 magnet 进还是从 .torrent 进，都是同一个任务。
            Id = JobIdentity.From($"bt://{infoHash}", root),
            Kind = JobKind.BitTorrent,
            Url = source,
            SaveDirectory = root,
            InfoHash = infoHash,
            TorrentName = name,
            FilePath = Path.Combine(root, name),
            TotalBytes = torrent?.Size ?? -1,
            PieceLength = torrent?.PieceLength ?? 0,
            PieceCount = torrent?.Pieces?.Count ?? 0,
            // BT 没有 Range 语义，这个字段只影响界面提示，置 false 更诚实。
            SupportsRange = false
        };

        if (saved is not null && saved.InfoHash == job.InfoHash)
        {
            job.CreatedAt = saved.CreatedAt;
            job.PiecesDone = saved.PiecesDone;
            job.PieceBitmap = saved.PieceBitmap;

            // magnet 首次入队时还没有元数据：长度、piece 数要从旧记录里补。
            if (job.TotalBytes <= 0 && saved.TotalBytes > 0) job.TotalBytes = saved.TotalBytes;
            if (job.PieceCount <= 0 && saved.PieceCount > 0) job.PieceCount = saved.PieceCount;
            if (job.PieceLength <= 0 && saved.PieceLength > 0) job.PieceLength = saved.PieceLength;

            // 与 HTTP 一致：快照里的 Running 是上次进程被杀的残影。
            job.Status = saved.Status == JobStatus.Running ? JobStatus.Pending : saved.Status;
            job.Error = saved.Error;
        }
        else
        {
            job.Status = JobStatus.Pending;
            await _store.SaveAsync(job, ct).ConfigureAwait(false);
        }

        return job;
    }

    /// <summary>执行（或继续）一个 BT 任务。下载完成后停止做种并释放文件句柄。</summary>
    public async Task RunAsync(
        DownloadJob job,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!job.IsBitTorrent) throw new InvalidOperationException($"{job.Kind} 任务不应交给 BT 引擎。");
        ArgumentException.ThrowIfNullOrEmpty(job.InfoHash);

        var manager = await AddManagerAsync(job, ct).ConfigureAwait(false);

        try
        {
            job.Status = JobStatus.Running;
            job.Error = null;

            await manager.StartAsync().ConfigureAwait(false);

            if (!manager.HasMetadata)
            {
                StageChanged?.Invoke("等待种子元数据（DHT / 已连接节点交换）…");
                await WaitForMetadataAsync(manager, ct).ConfigureAwait(false);
            }

            SyncMetadata(job, manager);
            await SafeSaveAsync(job).ConfigureAwait(false);

            await MonitorAsync(job, manager, progress, ct).ConfigureAwait(false);

            job.Status = JobStatus.Completed;
            job.PiecesDone = job.PieceCount;
            job.PieceBitmap = PieceBitmap.Full(job.PieceCount);
            job.Error = null;

            progress?.Report(new DownloadProgress(job.TotalBytes, job.TotalBytes, 0, 0));
        }
        finally
        {
            // 无论成功、失败还是取消都要停下来：不停就没有释放文件句柄，
            // 用户接着打开刚下完的视频会被系统拒绝。
            await TeardownAsync(job, manager).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 运行期改 BT 下载限速。
    /// 注意 MonoTorrent 的引擎级限速是创建时的快照，所以这里逐个任务更新，
    /// 语义是「每个任务不超过该值」，与 HTTP 的全局共享桶不同（见 README）。
    /// </summary>
    public void ApplyRateLimit(long bytesPerSecond)
    {
        var limit = SpeedClamp(bytesPerSecond);

        foreach (var manager in _managers.Values)
        {
            try
            {
                var settings = new TorrentSettingsBuilder(manager.Settings)
                {
                    MaximumDownloadSpeed = limit
                }.ToSettings();

                // 事件回调里不能 await，改了设置也不影响正在跑的连接，失败就算了。
                _ = manager.UpdateSettingsAsync(settings);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    // ---------- 引擎与任务 ----------

    private async Task<ClientEngine> GetClientAsync(CancellationToken ct)
    {
        if (_client is not null) return _client;

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null) return _client;
            if (_disposed) throw new ObjectDisposedException(nameof(TorrentEngine));

            _client = CreateClient(_options.BtListenPort);
            return _client;
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <summary>
    /// 监听端口被占用（常见于同时开了别的 BT 客户端）时退回系统分配，
    /// 而不是让整个 BT 功能不可用——入站端口随机只影响连通率，不影响能不能下。
    /// </summary>
    private ClientEngine CreateClient(int listenPort)
    {
        try
        {
            return new ClientEngine(BuildSettings(listenPort));
        }
        catch (Exception) when (listenPort != 0)
        {
            return new ClientEngine(BuildSettings(0));
        }
    }

    private EngineSettings BuildSettings(int listenPort)
    {
        var cache = _options.ResolveBtCacheDirectory();
        Directory.CreateDirectory(cache);

        var builder = new EngineSettingsBuilder
        {
            // 不指定的话 MonoTorrent 会把缓存写进当前工作目录的 ./cache，
            // 装好的程序会莫名其妙在安装目录下长出一堆文件。
            // fastresume / metadata 子目录由它从 CacheDirectory 派生，不用单独给。
            CacheDirectory = cache,

            // fastresume 让重启后跳过「整盘重新校验」；磁力元数据缓存让同一个 magnet 第二次秒开。
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            FastResumeMode = FastResumeMode.BestEffort,

            AllowPortForwarding = _options.BtAllowPortForwarding,
            AllowLocalPeerDiscovery = true,
            ListenPort = listenPort,

            MaximumConnections = Math.Clamp(
                _options.BtMaxConnections * Math.Max(1, _options.MaxConcurrentJobs), 60, 400),

            MaximumDownloadSpeed = SpeedClamp(_options.MaxBytesPerSecond),
            MaximumUploadSpeed = Math.Clamp(_options.BtMaxUploadBytesPerSecond, 0, int.MaxValue)
        };

        return builder.ToSettings();
    }

    private TorrentSettings CreateTorrentSettings()
    {
        return new TorrentSettingsBuilder
        {
            MaximumConnections = Math.Clamp(_options.BtMaxConnections, 8, 200),
            MaximumDownloadSpeed = SpeedClamp(_options.MaxBytesPerSecond),
            MaximumUploadSpeed = Math.Clamp(_options.BtMaxUploadBytesPerSecond, 0, int.MaxValue),
            AllowDht = _options.BtEnableDht,
            AllowPeerExchange = true,
            AllowInitialSeeding = false,
            CreateContainingDirectory = true
        }.ToSettings();
    }

    private async Task<TorrentManager> AddManagerAsync(DownloadJob job, CancellationToken ct)
    {
        var client = await GetClientAsync(ct).ConfigureAwait(false);

        var root = job.SaveDirectory ?? _options.DownloadDirectory;
        Directory.CreateDirectory(root);

        var settings = CreateTorrentSettings();
        var cached = CachePath(job.InfoHash!);

        // fastresume 是「跳过校验」的凭据，但它由 MonoTorrent 只在停止时写。
        // 进程被强杀时留下的是启动那一刻的版本（通常是 0 块），引擎会照着它
        // 把整份文件重下一遍。这里发现它比我们记录的进度还旧就先删掉，
        // 让引擎老老实实扫一遍磁盘——校验几十秒，比重新下载几十分钟划算。
        DropStaleFastResume(job, client);

        TorrentManager manager;
        if (File.Exists(cached))
        {
            // 有本地种子副本就直接用：省掉一次 HTTP 请求，也不怕原地址失效。
            manager = await client.AddAsync(Torrent.Load(cached), root, settings).ConfigureAwait(false);
        }
        else if (TorrentSources.Detect(job.Url) is { Kind: TorrentSourceKind.Magnet } magnetSource)
        {
            manager = await client
                .AddAsync(MagnetLink.Parse(magnetSource.Value), root, settings)
                .ConfigureAwait(false);
        }
        else
        {
            // .torrent 来源但副本丢了：重新读一遍源文件/源地址。
            var detected = TorrentSources.Detect(job.Url)
                ?? throw new IOException("找不到种子来源，请重新添加任务。");

            var (torrent, _) = await LoadSourceAsync(detected, job.InfoHash, ct).ConfigureAwait(false);
            if (torrent is null) throw new IOException("种子元数据不可用，请重新添加任务。");

            manager = await client.AddAsync(torrent, root, settings).ConfigureAwait(false);
        }

        _managers[job.Id] = manager;
        return manager;
    }

    /// <summary>
    /// 丢掉「比状态库还旧」的 fastresume。判断依据是位图里的完成块数：
    /// 引擎写它时一定 ≥ 我们落库的进度（我们是从引擎的位图抄的），
    /// 小于就说明这份文件停在更早的时刻，不可信。
    /// </summary>
    private void DropStaleFastResume(DownloadJob job, ClientEngine client)
    {
        if (job.PiecesDone <= 0 || string.IsNullOrEmpty(job.InfoHash)) return;

        try
        {
            var path = client.Settings.GetFastResumePath(InfoHash.FromHex(job.InfoHash));
            if (!File.Exists(path)) return;

            var usable = FastResume.TryLoad(path, out var resume) && resume is not null &&
                         resume.Bitfield.TrueCount >= job.PiecesDone;

            if (!usable) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 删不掉就让它留着：最坏结果是重下一遍，不该因此让任务失败。
        }
    }

    /// <summary>
    /// 主动落一份 fastresume。MonoTorrent 只在 Stop 时自动写，而「强杀 / 断电」
    /// 恰恰没有 Stop —— 不自己定期写，恢复时就没有可用的位图。
    /// </summary>
    private void SaveFastResume(TorrentManager manager)
    {
        if (_client is null || manager.Torrent is null) return;

        try
        {
            var path = _client.Settings.GetFastResumePath(manager.InfoHash);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 先写临时文件再原子替换：引擎自己也可能在同一时刻写同一个路径，
            // 直接覆盖会留下半截 bencode，反倒是把可用的副本弄坏。
            var temp = path + ".tmp";
            using (var stream = File.Create(temp))
            {
                manager.SaveFastResume().Encode(stream);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 快照写失败不影响下载，下一轮再试。
        }
    }

    private async Task WaitForMetadataAsync(TorrentManager manager, CancellationToken ct)
    {
        var timeout = _options.BtMetadataTimeout;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero) linked.CancelAfter(timeout);

        try
        {
            await manager.WaitForMetadataAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(
                $"等待种子元数据超时（{(int)timeout.TotalSeconds} 秒）：没有节点响应，磁力链接可能已经没人做种。");
        }
    }

    /// <summary>
    /// 把元数据写回任务。magnet 在第一秒还是「无名无长度」的，元数据到手后
    /// 文件名、总大小、piece 数才成立，界面才能显示正常的大小与路径。
    /// </summary>
    private void SyncMetadata(DownloadJob job, TorrentManager manager)
    {
        var torrent = manager.Torrent;
        if (torrent is null) return;

        job.InfoHash = torrent.InfoHash.ToHex();
        job.TorrentName = torrent.Name;
        job.TotalBytes = torrent.Size;
        job.PieceLength = torrent.PieceLength;
        job.PieceCount = torrent.Pieces.Count;

        if (!string.IsNullOrEmpty(job.SaveDirectory))
            job.FilePath = Path.Combine(job.SaveDirectory, torrent.Name);
    }

    private async Task MonitorAsync(
        DownloadJob job,
        TorrentManager manager,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        var lastSave = Stopwatch.GetTimestamp();
        var lastState = manager.State;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var state = manager.State;
            if (state != lastState)
            {
                if (state == TorrentState.Hashing) StageChanged?.Invoke("正在校验已下载的数据…");
                if (state == TorrentState.Error) throw new IOException(DescribeError(manager));
                lastState = state;
            }

            if (state == TorrentState.Error) throw new IOException(DescribeError(manager));

            // Complete 比 State==Seeding 更可靠：没有 peer 时也可能因为本地数据齐全而直接进 Seeding。
            if (manager.Complete) return;

            if (state == TorrentState.Stopped && manager.Bitfield.TrueCount > 0 && !manager.Complete)
                throw new IOException("BT 引擎已停止（种子被移除或内部错误）。");

            SyncProgress(job, manager);

            var total = job.TotalBytes > 0 ? job.TotalBytes : job.DownloadedBytes;
            progress?.Report(new DownloadProgress(
                EstimateDownloaded(job, manager),
                total,
                manager.Monitor.DownloadSpeed,
                manager.OpenConnections));

            if (Stopwatch.GetElapsedTime(lastSave) >= _options.ProgressFlushInterval)
            {
                await SafeSaveAsync(job).ConfigureAwait(false);

                // 与进度快照同频：强杀后能接上的前提是「位图已落盘」。
                SaveFastResume(manager);

                lastSave = Stopwatch.GetTimestamp();
            }

            await Task.Delay(_options.ProgressReportInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>把引擎侧的 piece 位图同步到任务快照，重启后能立刻看到进度。</summary>
    private static void SyncProgress(DownloadJob job, TorrentManager manager)
    {
        var bitfield = manager.Bitfield;
        if (bitfield.Length <= 0) return;

        // 启动 / 校验阶段位图还没读出来，这时把 0 写回任务会把上次的进度抹平，
        // 表现为「续传任务先跳回 0% 再爬回来」。等引擎真正有数据了再记。
        if (bitfield.TrueCount == 0 && job.PiecesDone > 0 &&
            manager.State is TorrentState.Starting or TorrentState.Hashing or TorrentState.Metadata)
        {
            return;
        }

        job.PieceCount = bitfield.Length;
        job.PiecesDone = bitfield.TrueCount;
        job.PieceBitmap = PieceBitmap.Encode(bitfield.Length, i => bitfield[i]);

        if (manager.Torrent is { } torrent && job.TotalBytes <= 0) job.TotalBytes = torrent.Size;
    }

    /// <summary>
    /// 字节级进度。piece 粒度太粗（4GB 文件 4MB 一块，界面会每 4MB 跳一下），
    /// 所以展示用 MonoTorrent 的 Progress（含片内部分进度），持久化仍用位图。
    /// </summary>
    private static long EstimateDownloaded(DownloadJob job, TorrentManager manager)
    {
        var total = job.TotalBytes;
        if (total <= 0) return job.DownloadedBytes;

        var percent = manager.Progress;
        if (percent <= 0) return 0;

        return Math.Clamp((long)(total * percent / 100d), 0, total);
    }

    private async Task TeardownAsync(DownloadJob job, TorrentManager manager)
    {
        try
        {
            SyncProgress(job, manager);
        }
        catch (ObjectDisposedException)
        {
        }

        await SafeSaveAsync(job).ConfigureAwait(false);

        try
        {
            // 给磁盘写入留出收尾时间；超时也继续往下走，不能把任务卡在退出流程里。
            await manager.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _managers.TryRemove(job.Id, out _);

        if (_client is null) return;

        try
        {
            // KeepAllData：只把任务从引擎里摘掉（释放文件句柄、停止宣告），
            // 已下载的内容与 fastresume 都保留，下次继续还能少校验一遍。
            await _client.RemoveAsync(manager, RemoveMode.KeepAllData).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    // ---------- 元数据加载 ----------

    private async Task<(Torrent? Torrent, MagnetLink? Magnet)> LoadSourceAsync(
        TorrentSource source,
        string? knownInfoHash,
        CancellationToken ct)
    {
        switch (source.Kind)
        {
            case TorrentSourceKind.TorrentFile:
            {
                var bytes = await File.ReadAllBytesAsync(source.Value, ct).ConfigureAwait(false);
                var torrent = Torrent.Load(bytes);
                CacheTorrent(torrent.InfoHash.ToHex(), bytes);
                return (torrent, null);
            }

            case TorrentSourceKind.TorrentUrl:
            {
                // 恢复任务时优先用副本：种子站挂了不该让断点作废。
                if (knownInfoHash is { Length: 40 } && TryLoadCached(knownInfoHash) is { } cached)
                    return (cached, null);

                var bytes = await DownloadTorrentFileAsync(source.Value, ct).ConfigureAwait(false);
                var torrent = Torrent.Load(bytes);
                CacheTorrent(torrent.InfoHash.ToHex(), bytes);
                return (torrent, null);
            }

            default:
            {
                if (!MagnetLink.TryParse(source.Value, out var magnet) || magnet is null)
                    throw new ArgumentException("磁力链接解析失败：缺少可用的 btih。", nameof(source));

                // 之前拿到过元数据（引擎的 metadata 缓存或我们自己的副本）就不用再等节点。
                if (TryLoadCached(knownInfoHash ?? magnet.InfoHash.ToHex()) is { } cached)
                    return (cached, magnet);

                return (null, magnet);
            }
        }
    }

    private async Task<byte[]> DownloadTorrentFileAsync(string url, CancellationToken ct)
    {
        using var response = await _http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > MaxTorrentFileBytes)
            throw new IOException($"种子文件过大（{response.Content.Headers.ContentLength} 字节），地址可能不是 .torrent。");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();

        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxTorrentFileBytes)
                throw new IOException("种子文件超过 8MB，地址可能不是 .torrent。");
        }

        if (buffer.Length == 0) throw new IOException("种子文件为空。");
        return buffer.ToArray();
    }

    private string CachePath(string infoHash) =>
        Path.Combine(_options.ResolveBtCacheDirectory(), "torrents", $"{infoHash.ToLowerInvariant()}.torrent");

    private Torrent? TryLoadCached(string? infoHash)
    {
        if (string.IsNullOrWhiteSpace(infoHash)) return null;

        var path = CachePath(infoHash);
        if (!File.Exists(path)) return null;

        try
        {
            return Torrent.Load(path);
        }
        catch (Exception)
        {
            // 副本损坏就当没有：重新从源地址取一份比在这里报错更好。
            return null;
        }
    }

    private void CacheTorrent(string infoHash, byte[] bytes)
    {
        try
        {
            var path = CachePath(infoHash);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (!File.Exists(path)) File.WriteAllBytes(path, bytes);
        }
        catch (IOException)
        {
            // 缓存失败不影响本次下载，只是下次要重新取种子。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string DescribeError(TorrentManager manager)
    {
        var error = manager.Error;
        var detail = error?.Exception?.Message;
        return string.IsNullOrWhiteSpace(detail)
            ? $"BT 引擎错误（{error?.Reason}）。"
            : $"BT 引擎错误：{detail}";
    }

    /// <summary>MonoTorrent 的速度单位是 int 字节/秒，超出范围要夹一下，0 表示不限。</summary>
    private static int SpeedClamp(long bytesPerSecond) =>
        (int)Math.Clamp(bytesPerSecond, 0, int.MaxValue);

    private async Task SafeSaveAsync(DownloadJob job)
    {
        try
        {
            await _store.SaveAsync(job, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var manager in _managers.Values)
        {
            try
            {
                await manager.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _managers.Clear();
        _client?.Dispose();

        if (_ownsHttp) _http.Dispose();
        _initGate.Dispose();

        if (_ownsStore && _store is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }
}
