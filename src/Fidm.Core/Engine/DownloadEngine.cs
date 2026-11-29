using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Fidm.Core.Http;
using Fidm.Core.Models;
using Fidm.Core.Storage;
using Microsoft.Win32.SafeHandles;

namespace Fidm.Core.Engine;

/// <summary>
/// 分段下载引擎。整体流程：
/// 探测（GET + Range: bytes=0-0）→ 规划分段 → N 个 worker 竞争「剩余量最大的段」
/// → 拿到段后对半切、后半回池（动态负载均衡）→ Range 请求 → RandomAccess 定点写入
/// → 定期把段进度落盘（续传依据）。
///
/// 进程内单实例可复用；HttpClient 内部连接池由 SocketsHttpHandler 维护。
/// </summary>
public sealed class DownloadEngine : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly bool _ownsStore;
    private readonly FidmOptions _options;
    private readonly IProgressStore _store;

    /// <summary>全局限速桶：所有任务共用，改速率走 <see cref="ApplyRateLimit"/>。</summary>
    private readonly RateLimiter _limiter;

    public DownloadEngine(FidmOptions options, IProgressStore? store = null, HttpClient? httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        // 不自己 new 具体实现：默认后端已经换成 SQLite，这里写死会让未传 store 的调用方落到旧存储。
        _ownsStore = store is null;
        _store = store ?? ProgressStoreFactory.Create(options);

        if (httpClient is null)
        {
            _http = CreateDefaultClient(options);
            _ownsHttpClient = true;
        }
        else
        {
            _http = httpClient;
        }

        _limiter = new RateLimiter(options.MaxBytesPerSecond);
    }

    public FidmOptions Options => _options;

    /// <summary>
    /// 运行期改全局限速（字节/秒，0 为不限）。只改引擎持有的桶与配置对象，
    /// 不改并发数等其他项 —— 那些需要重建引擎。对已在进行中的任务同样立即生效。
    /// </summary>
    public void ApplyRateLimit(long bytesPerSecond)
    {
        var value = Math.Max(0, bytesPerSecond);
        _options.MaxBytesPerSecond = value;
        _limiter.SetRate(value);
    }

    public long CurrentBytesPerSecond => _limiter.BytesPerSecond;

    /// <summary>当前使用的进度存储。调用方可据此做诊断或显式释放。</summary>
    public IProgressStore Store => _store;

    /// <summary>
    /// 构造默认 HttpClient。四个关键点：
    /// 1) Timeout 必须无限，否则大文件会在默认 100s 处整体超时；
    /// 2) 关闭 AutomaticDecompression —— 压缩流与 Range 偏移无法对齐，会写坏文件；
    /// 3) 池上限是「整个进程对一个主机」的，不是每任务：3 个任务各 8 连接要 24 条，
    ///    按单任务值给池会让后面的任务排在池里等前面的任务放连接，表现为「多任务同时下反而更慢」。
    ///    所以按「任务数 × 每任务连接数」给，并设一个硬顶防止误配成几百条；
    /// 4) 每个连接只跑一个 Range 请求，HTTP/1.1 不会多路复用，连接数就是并发的物理上限。
    /// </summary>
    public static HttpClient CreateDefaultClient(FidmOptions options)
    {
        var perJob = Math.Max(options.MaxConnections, options.MaxConnectionsPerServer);
        var perServer = (long)perJob * Math.Max(1, options.MaxConcurrentJobs);

        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = (int)Math.Clamp(perServer, 8, 256),
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        return client;
    }

    /// <summary>阶段提示（如「正在校验 SHA256…」），供 CLI 等宿主输出。</summary>
    public event Action<string>? StageChanged;

    /// <summary>探测远端文件并规划分段，不实际开始传输。</summary>
    /// <param name="adjustTarget">
    /// 落盘前调整目标路径的回调，供宿主解决重名（批量入队时多个链接可能同名）。
    /// 必须在 PrepareAsync 内部生效：路径一旦进了 store，改路径就会留下孤儿记录。
    /// </param>
    public async Task<DownloadJob> PrepareAsync(
        string url,
        string? filePath = null,
        HashSpec? expectedHash = null,
        CancellationToken ct = default,
        Func<string, string>? adjustTarget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var probe = await RemoteFileProbe
            .ProbeAsync(_http, url, _options.TrustETagAsMd5, ct)
            .ConfigureAwait(false);

        var target = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(_options.DownloadDirectory, probe.FileName ?? "download.bin")
            : filePath;

        if (adjustTarget is not null) target = adjustTarget(target);

        target = Path.GetFullPath(target);
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var job = new DownloadJob
        {
            Id = JobIdentity.From(url, target),
            Url = url,
            FilePath = target,
            TotalBytes = probe.TotalBytes,
            SupportsRange = probe.SupportsRange,
            ETag = probe.ETag,
            LastModified = probe.LastModified
        };

        // 哈希来源优先级：用户显式指定 > 服务器 Digest/Content-MD5 > 侧车文件。
        job.ExpectedHash = expectedHash ?? probe.Hash;
        if (job.ExpectedHash is null && _options.TrySidecarHash)
        {
            job.ExpectedHash = await HashDiscovery.FromSidecarAsync(_http, url, ct).ConfigureAwait(false);
        }

        var saved = await _store.LoadAsync(job.Id, ct).ConfigureAwait(false);
        if (saved is not null && CanResume(saved, job))
        {
            job.Segments = saved.Segments;
            job.CreatedAt = saved.CreatedAt;

            // 快照里的 Running 是上次进程中断时留下的残影，返回的任务此刻并未运行。
            // 归一到 Pending，避免宿主（API/UI）在真正开跑前就显示「下载中」。
            job.Status = saved.Status == JobStatus.Running ? JobStatus.Pending : saved.Status;

            job.ExpectedHash ??= saved.ExpectedHash;
            job.ActualHash = saved.ActualHash;
            job.HashVerified = saved.HashVerified;
            job.HashError = saved.HashError;
        }
        else
        {
            job.Segments = PlanSegments(job);
            job.Status = JobStatus.Pending;
            await _store.SaveAsync(job, ct).ConfigureAwait(false);
        }

        return job;
    }

    /// <summary>探测 + 下载一步完成，适合 CLI 场景。</summary>
    public async Task<DownloadJob> DownloadAsync(
        string url,
        string? filePath = null,
        IProgress<DownloadProgress>? progress = null,
        HashSpec? expectedHash = null,
        CancellationToken ct = default)
    {
        var job = await PrepareAsync(url, filePath, expectedHash, ct).ConfigureAwait(false);
        return await RunAsync(job, progress, ct).ConfigureAwait(false);
    }

    /// <summary>执行（或续传）一个已规划好的任务。</summary>
    public async Task<DownloadJob> RunAsync(
        DownloadJob job,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        // 哈希不一致时允许自动重下一次；重下仍不一致就失败，不无限循环。
        var maxRepairs = _options.RepairOnMismatch ? 1 : 0;

        for (var repair = 0; ; repair++)
        {
            var needsRetry = await RunCoreAsync(job, progress, ct, repair < maxRepairs).ConfigureAwait(false);
            if (!needsRetry) return job;
        }
    }

    private async Task<bool> RunCoreAsync(
        DownloadJob job,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct,
        bool allowRepair)
    {
        if (job.Status == JobStatus.Completed && TargetLooksComplete(job))
        {
            // 文件已完整：只在「有期望值但从未校验过」时补一次，
            // 已有校验结论就信任记录，避免每次重跑都重算整个大文件。
            if (_options.VerifyEnabled && job.HashVerified is null && job.ExpectedHash is not null)
            {
                await VerifyAsync(job, ct).ConfigureAwait(false);
            }

            return false;
        }

        var handle = File.OpenHandle(job.FilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        try
        {
            // 预分配：一次 SetLength 到位，避免边下边扩文件带来的碎片与元数据抖动。
            if (job.TotalBytes > 0) RandomAccess.SetLength(handle, job.TotalBytes);

            job.Status = JobStatus.Running;
            job.Error = null;

            var scheduler = new SegmentScheduler();
            int workerCount;
            lock (job.Segments)
            {
                foreach (var segment in job.Segments.Where(s => s.Remaining > 0))
                {
                    segment.State = SegmentState.Pending;
                    scheduler.Push(segment);
                }

                workerCount = job.Segments.Count(s => s.Remaining > 0);
            }

            workerCount = Math.Max(1, Math.Min(_options.MaxConnections, workerCount));

            // 单连接降级模式必须串行，否则多个 worker 会抢同一段并互相踩写偏移。
            if (!job.SupportsRange) workerCount = 1;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

            Exception? fatal = null;
            var activeWorkers = 0;

            async Task WorkerAsync()
            {
                Interlocked.Increment(ref activeWorkers);
                try
                {
                    while (true)
                    {
                        var segment = scheduler.TakeLargest();
                        if (segment is null) return;

                        segment.State = SegmentState.Running;

                        // 只有服务器真支持 Range 时才拆分；单连接降级模式下拆段会导致重复请求同一份全量数据。
                        if (job.SupportsRange)
                        {
                            SplitIfWorthwhile(job, segment, scheduler);
                        }

                        await RunSegmentAsync(job, segment, handle, _limiter, linked.Token).ConfigureAwait(false);
                        segment.State = SegmentState.Done;
                    }
                }
                catch (OperationCanceledException)
                {
                    // 由外部取消或其它 worker 失败触发，统一在下方判定。
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref fatal, ex, null);
                    linked.Cancel();
                }
                finally
                {
                    Interlocked.Decrement(ref activeWorkers);
                }
            }

            var reporters = new[]
            {
                ReportLoopAsync(job, progress, linked.Token, () => Volatile.Read(ref activeWorkers)),
                FlushLoopAsync(job, linked.Token)
            };

            var workers = Enumerable
                .Range(0, workerCount)
                .Select(_ => Task.Run(WorkerAsync, CancellationToken.None))
                .ToArray();

            await Task.WhenAll(workers).ConfigureAwait(false);

            linked.Cancel();
            try
            {
                await Task.WhenAll(reporters).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (ct.IsCancellationRequested)
            {
                job.Status = JobStatus.Canceled;
                await SafeSaveAsync(job).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            if (fatal is not null)
            {
                job.Status = JobStatus.Failed;
                job.Error = fatal.Message;
                await SafeSaveAsync(job).ConfigureAwait(false);
                throw new IOException($"下载失败：{fatal.Message}", fatal);
            }

            var downloaded = job.DownloadedBytes;
            if (job.TotalBytes > 0 && downloaded != job.TotalBytes)
            {
                job.Status = JobStatus.Failed;
                job.Error = $"字节数校验失败：期望 {job.TotalBytes}，实际 {downloaded}。";
                await SafeSaveAsync(job).ConfigureAwait(false);
                throw new IOException(job.Error);
            }

            // 字节数对上了才做哈希校验：分段是乱序写入的，必须等全部落盘后单遍顺序读。
            // 校验前先释放写句柄，否则 FileHash 的读打开会被自己的 FileShare.Read 写锁挡住。
            handle.Dispose();

            await VerifyAsync(job, ct).ConfigureAwait(false);

            if (job.HashVerified == false)
            {
                if (allowRepair)
                {
                    StageChanged?.Invoke($"哈希不一致，清理后重下：{Path.GetFileName(job.FilePath)}");
                    ResetForRepair(job);
                    return true;
                }

                job.Status = JobStatus.Failed;
                job.Error = job.HashError;
                await SafeSaveAsync(job).ConfigureAwait(false);
                throw new IOException(job.HashError ?? "哈希校验失败。");
            }

            job.Status = JobStatus.Completed;
            await SafeSaveAsync(job).ConfigureAwait(false);
            progress?.Report(new DownloadProgress(downloaded, job.TotalBytes, 0, 0));
            return false;
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>
    /// 计算实际哈希并与期望值比对。没有期望值时也会计算并记录，仅供核对。
    /// </summary>
    private async Task VerifyAsync(DownloadJob job, CancellationToken ct)
    {
        if (!_options.VerifyEnabled || !File.Exists(job.FilePath)) return;

        var spec = job.ExpectedHash;
        var algorithm = spec?.Name ?? HashAlgorithmName.SHA256;

        StageChanged?.Invoke(spec is null
            ? $"计算 {algorithm.Name}（无期望值，仅记录）…"
            : $"校验 {algorithm.Name}…");

        job.ActualHash = await FileHash.ComputeAsync(job.FilePath, algorithm, null, ct).ConfigureAwait(false);

        if (spec is null)
        {
            job.HashVerified = null;
            job.HashError = null;
            await SafeSaveAsync(job).ConfigureAwait(false);
            StageChanged?.Invoke($"{algorithm.Name}：{job.ActualHash}");
            return;
        }

        job.HashVerified = spec.Matches(job.ActualHash);
        job.HashError = job.HashVerified == true
            ? null
            : $"{spec.Algorithm.ToUpperInvariant()} 不一致（来源 {spec.Source}）：期望 {spec.Hex}，实际 {job.ActualHash}。";

        await SafeSaveAsync(job).ConfigureAwait(false);

        StageChanged?.Invoke(job.HashVerified == true
            ? $"{spec.Algorithm.ToUpperInvariant()} 校验通过"
            : $"{spec.Algorithm.ToUpperInvariant()} 校验失败");
    }

    private void ResetForRepair(DownloadJob job)
    {
        lock (job.Segments)
        {
            job.Segments.Clear();
            job.Segments.AddRange(PlanSegments(job));
        }

        job.Status = JobStatus.Pending;
        job.ActualHash = null;
        job.HashVerified = null;
        job.HashError = null;
        job.Error = null;

        try
        {
            File.Delete(job.FilePath);
        }
        catch (IOException)
        {
        }
    }

    private async Task RunSegmentAsync(
        DownloadJob job,
        Segment segment,
        SafeFileHandle handle,
        RateLimiter limiter,
        CancellationToken ct)
    {
        var attempt = 0;
        var supportsRange = job.SupportsRange;

        while (segment.Remaining > 0)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, job.Url);
                if (supportsRange)
                {
                    request.Headers.Range = new RangeHeaderValue(segment.NextOffset, segment.End);
                }

                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                if (supportsRange)
                {
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new HttpRequestException(
                            $"服务器未按 Range 返回 206（实际 {(int)response.StatusCode}），分段已中止。");
                    }
                }
                else
                {
                    // 单连接降级：不发 Range，也就只能接受 2xx 全量响应。
                    response.EnsureSuccessStatusCode();
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try
                {
                    while (segment.Remaining > 0)
                    {
                        var want = (int)Math.Min(buffer.Length, segment.Remaining);

                        // 每次读取前重置停滞计时：HttpClient.Timeout 是无限的，
                        // 没有这个兜底，服务器建立连接后不再吐数据就会永久挂死。
                        stall.CancelAfter(_options.ReadStallTimeout);

                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer.AsMemory(0, want), stall.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new IOException($"读取停滞超过 {_options.ReadStallTimeout.TotalSeconds:F0} 秒，主动中断以触发重试。");
                        }

                        if (read <= 0) break;

                        // 定点写入：多 worker 并发写同一文件的各自偏移，不需要任何共享锁。
                        await RandomAccess
                            .WriteAsync(handle, buffer.AsMemory(0, read), segment.NextOffset, ct)
                            .ConfigureAwait(false);

                        segment.Done += read;

                        await limiter.ConsumeAsync(read, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                // 顺序很重要：open-ended 段必须先用实际字节数回填 End，否则 Remaining 恒为无穷大会空转。
                if (segment.IsOpenEnded)
                {
                    if (segment.Done <= 0)
                    {
                        throw new IOException("服务器返回空响应。");
                    }

                    segment.End = segment.Done - 1;
                }
                else if (segment.Remaining > 0)
                {
                    throw new IOException($"连接提前结束，段 [{segment.Start},{segment.End}] 还差 {segment.Remaining} 字节。");
                }

                attempt = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (++attempt > _options.MaxRetries)
                {
                    throw new IOException($"段 [{segment.Start},{segment.End}] 重试 {_options.MaxRetries} 次后仍失败。", ex);
                }

                // 长度未知时无法用 Range 续接，重来必须归零，否则会写到错误偏移。
                if (segment.IsOpenEnded) segment.Done = 0;

                await Task.Delay(BackoffDelay(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 动态分块：拿到一段后若剩余量足够大，切一半回池给其它 worker 抢。
    /// 这就是「快的线程多干活」——不需要中心调度器算权重。
    /// </summary>
    private void SplitIfWorthwhile(DownloadJob job, Segment segment, SegmentScheduler scheduler)
    {
        if (segment.IsOpenEnded) return;

        var remaining = segment.Remaining;
        if (remaining < _options.MinSegmentBytes * 2) return;

        var cut = segment.NextOffset + remaining / 2;
        if (cut <= segment.Start || cut > segment.End) return;

        var tail = new Segment { Start = cut, End = segment.End, State = SegmentState.Pending };
        segment.End = cut - 1;

        lock (job.Segments) job.Segments.Add(tail);
        scheduler.Push(tail);
    }

    /// <summary>
    /// 初始分段。段数直接就是并发上限：少切一段就少一条连接，而且工作窃取补不回来——
    /// 没有空闲 worker，就没人去抢被切出来的尾巴。
    /// 所以这里按连接数尽量切满，只用一个较小的单段下限兜住碎片，
    /// 而不是按 MinSegmentBytes(1MB) 切：那样 2.3MB 的文件只有 2 段，8 条连接有 6 条空转。
    /// </summary>
    private List<Segment> PlanSegments(DownloadJob job)
    {
        if (!job.SupportsRange || job.TotalBytes <= 0)
        {
            // 单连接：末尾未知，读到 EOF 为止；不发 Range，也不具备续接能力。
            return new List<Segment> { new() { Start = 0, End = -1 } };
        }

        var floor = Math.Max(1, _options.MinInitialSegmentBytes);

        // 写成 (TotalBytes - 1) / floor + 1 而不是 (TotalBytes + floor - 1) / floor，避免大文件相加溢出。
        var affordable = (job.TotalBytes - 1) / floor + 1;
        var count = (int)Math.Clamp(affordable, 1, Math.Clamp(_options.MaxConnections, 1, 32));

        var chunk = job.TotalBytes / count;
        var segments = new List<Segment>(count);

        for (var i = 0; i < count; i++)
        {
            var start = i * chunk;
            var end = i == count - 1 ? job.TotalBytes - 1 : start + chunk - 1;
            segments.Add(new Segment { Start = start, End = end });
        }

        return segments;
    }

    private static bool CanResume(DownloadJob saved, DownloadJob current)
    {
        // 单连接模式无法按偏移续接，重来必须从头写，否则会错位。
        if (!current.SupportsRange) return false;

        if (saved.Segments.Count == 0) return false;
        if (saved.TotalBytes != current.TotalBytes) return false;
        if (saved.SupportsRange != current.SupportsRange) return false;

        // 源文件变了就必须重下，否则拼出来的是两个版本的混合体。
        if (!string.Equals(saved.ETag, current.ETag, StringComparison.Ordinal)) return false;
        if (!string.Equals(saved.LastModified, current.LastModified, StringComparison.Ordinal)) return false;

        // 进度记录还在、但磁盘文件已被删除或长度不符（用户手工删了、上次失败后清理了、
        // 或被别的程序覆盖），此时复用「已完成」的段会直接产出全零文件。必须重新规划。
        if (!File.Exists(current.FilePath)) return false;
        if (current.TotalBytes > 0 && new FileInfo(current.FilePath).Length != current.TotalBytes) return false;

        // 所有段都标记完成、整体却是 Failed，说明上次栽在哈希校验上，这份进度不可信。
        if (saved.Status == JobStatus.Failed && saved.Segments.All(s => s.Remaining == 0)) return false;

        return saved.Segments.All(s => s.Done >= 0);
    }

    private static bool TargetLooksComplete(DownloadJob job)
    {
        if (!File.Exists(job.FilePath)) return false;
        return job.TotalBytes <= 0 || new FileInfo(job.FilePath).Length == job.TotalBytes;
    }

    private async Task ReportLoopAsync(
        DownloadJob job,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct,
        Func<int> activeWorkers)
    {
        if (progress is null)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            return;
        }

        var lastBytes = job.DownloadedBytes;
        var lastTimestamp = Stopwatch.GetTimestamp();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.ProgressReportInterval, ct).ConfigureAwait(false);

                var current = job.DownloadedBytes;
                var now = Stopwatch.GetTimestamp();
                var seconds = Stopwatch.GetElapsedTime(lastTimestamp, now).TotalSeconds;
                var speed = seconds > 0.05 ? (current - lastBytes) / seconds : 0;

                progress.Report(new DownloadProgress(current, job.TotalBytes, speed, activeWorkers()));

                lastBytes = current;
                lastTimestamp = now;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FlushLoopAsync(DownloadJob job, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.ProgressFlushInterval, ct).ConfigureAwait(false);
                await _store.SaveAsync(job, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // 快照写失败不应中断下载，下一轮会重试。
        }
    }

    private async Task SafeSaveAsync(DownloadJob job)
    {
        try
        {
            await _store.SaveAsync(job, CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
    }

    private TimeSpan BackoffDelay(int attempt)
    {
        var milliseconds = _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 6));
        var jitter = 0.85 + Random.Shared.NextDouble() * 0.3;
        return TimeSpan.FromMilliseconds(Math.Min(milliseconds * jitter, 30_000));
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsHttpClient) _http.Dispose();

        _limiter.Dispose();

        // 自己创建的 store 要自己关：SQLite 连接不关就不会 checkpoint，
        // 数据全留在 -wal 里，主库文件看起来是空的（备份只拷 .db 就丢进度）。
        // 外部传入的 store 归调用方所有，不能替它释放。
        if (_ownsStore && _store is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }
}
