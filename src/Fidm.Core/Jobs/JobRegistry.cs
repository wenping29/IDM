using System.Collections.Concurrent;
using Fidm.Core;
using Fidm.Core.Engine;
using Fidm.Core.Links;
using Fidm.Core.Models;
using Fidm.Core.Storage;
using Fidm.Core.BitTorrent;

namespace Fidm.Core.Jobs;

public sealed class JobRuntime
{
    private DownloadProgress _progress;

    public JobRuntime(DownloadJob job) => Job = job;

    public DownloadJob Job { get; }

    public DownloadProgress Progress => _progress;

    /// <summary>后台执行体；仅登记不运行的任务为已完成 Task。</summary>
    public Task Task { get; internal set; } = Task.CompletedTask;

    public void Update(DownloadProgress progress) => _progress = progress;
}

public sealed record RecoverySummary(int Scanned, int Resumed, int Skipped, int Failed);

/// <summary>
/// 内存任务表 + 执行调度。进程重启后任务状态来自 JSON 快照，由 <see cref="RestoreAsync"/> 重新入队。
/// </summary>
public sealed class JobRegistry : IAsyncDisposable
{
    private readonly TransferEngine _engine;
    private readonly IProgressStore _store;
    private readonly FidmOptions _options;

    private readonly ConcurrentDictionary<string, JobRuntime> _jobs = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancels = new();

    /// <summary>因进程退出而被中断的任务 Id —— 收尾时据此判定为 Paused 而非 Canceled。</summary>
    private readonly ConcurrentDictionary<string, byte> _interrupted = new();

    /// <summary>任务级并发闸门。每个任务内部还有 MaxConnections 条连接。</summary>
    private readonly SemaphoreSlim _slots;

    /// <summary>单次批量提交的上限，防止一次误操作塞进上万个任务。</summary>
    private const int MaxBatchSize = 500;

    private int _stopped;

    public JobRegistry(TransferEngine engine, IProgressStore store, FidmOptions options)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _slots = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentJobs));
    }

    /// <param name="adjustTarget">
    /// 落盘前调整目标路径的回调，供宿主解决重名（批量入队时多个链接可能同名）。
    /// </param>
    public async Task<JobRuntime> SubmitAsync(
        string url,
        string? fileName,
        HashSpec? expectedHash,
        CancellationToken ct,
        Func<string, string>? adjustTarget = null)
    {
        var job = await _engine.PrepareAsync(url, fileName, expectedHash, ct, adjustTarget).ConfigureAwait(false);
        return Enqueue(job);
    }

    /// <summary>
    /// 启动恢复：把快照里的任务重新登记进内存表，未完成的重新入队。
    /// 每个任务都会重新探测远端（源文件可能已变），由引擎判断续传还是重下。
    /// </summary>
    public async Task<RecoverySummary> RestoreAsync(CancellationToken ct = default)
    {
        var saved = await _store.LoadAllAsync(ct).ConfigureAwait(false);

        var resumed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var entry in saved)
        {
            ct.ThrowIfCancellationRequested();

            if (_jobs.ContainsKey(entry.Id)) continue;

            switch (entry.Status)
            {
                case JobStatus.Completed:
                case JobStatus.Canceled:
                    // 只登记，让扩展还能看到历史；不重下已完成、不复活用户主动取消的。
                    Register(entry);
                    skipped++;
                    continue;

                case JobStatus.Failed when !_options.RetryFailedOnStartup:
                    Register(entry);
                    skipped++;
                    continue;
            }

            try
            {
                // 必须重新探测：服务器的 ETag / 长度 / Range 支持都可能变了，
                // 直接拿旧快照续传会拼出两个版本的混合文件。
                // BT 任务则由门面按 Kind 转给 BT 引擎，用保存目录 + infohash 复原。
                var job = await _engine.PrepareSavedAsync(entry, ct).ConfigureAwait(false);

                Enqueue(job);
                resumed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 源站不可达时保留进度，不判死：下次启动或手动 /resume 还能接着下。
                entry.Status = JobStatus.Pending;
                entry.Error = $"恢复探测失败：{ex.Message}";
                Register(entry);
                await SafeSaveAsync(entry).ConfigureAwait(false);
                failed++;
            }
        }

        return new RecoverySummary(saved.Count, resumed, skipped, failed);
    }

    /// <summary>手动继续一个未在运行的任务（Pending / Paused / Failed / Canceled 均可）。</summary>
    public async Task<JobRuntime?> ResumeAsync(string id, CancellationToken ct = default)
    {
        if (!_jobs.TryGetValue(id, out var runtime)) return null;
        if (!runtime.Task.IsCompleted) return runtime;

        var job = await _engine.PrepareSavedAsync(runtime.Job, ct).ConfigureAwait(false);

        return Enqueue(job);
    }

    public JobRuntime? Get(string id) => _jobs.TryGetValue(id, out var runtime) ? runtime : null;

    /// <summary>
    /// 批量入队：立刻返回受理数量，实际的探测与入队在后台顺序进行。
    /// 每个任务入队前都要探测远端（拿长度与 Range 支持），几百个串起来会让这个 HTTP 请求挂上几分钟。
    /// </summary>
    public int ScheduleBatch(IReadOnlyList<string> urls, string? directory)
    {
        // 走 LinkParser 而不是 Uri.TryCreate：磁力链也是 Uri，但它没有「文件名」可平铺，
        // 而且专用链要在这里就还原成真实地址，否则批量里混进的迅雷链会被静默丢掉。
        var targets = new List<string>(Math.Min(urls.Count, MaxBatchSize));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in urls)
        {
            if (targets.Count >= MaxBatchSize) break;

            var link = LinkParser.Parse(raw);
            if (link.Support != LinkSupport.Supported || string.IsNullOrWhiteSpace(link.Url)) continue;

            if (seen.Add(link.Url)) targets.Add(link.Url);
        }

        if (targets.Count == 0) return 0;

        // 批内去重目标路径：200 个 URL 可能解析出同一个文件名（?page=1、?page=2 这种），
        // 平铺到同一目录就会多个任务抢同一个文件，最终 IOException。跨批次不去重，
        // 那是同一任务的续传语义，改名反而把断点弄丢。
        var usedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _ = Task.Run(async () =>
        {
            foreach (var url in targets)
            {
                if (Volatile.Read(ref _stopped) != 0) return;

                try
                {
                    // BT 的落盘结构由种子决定，只能给根目录；再拼一层 dname 就变成
                    // downloads/name/name/ 了。
                    var target = directory is null
                        ? null
                        : TorrentSources.LooksLikeTorrent(url)
                            ? directory
                            : TargetFor(directory, url, usedTargets);

                    await SubmitAsync(url, target, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 单个 URL 探测失败（404 / 超时）不该中断整批。
                }
            }
        }, CancellationToken.None);

        return targets.Count;
    }

    /// <summary>把 URL 落到目录下，只保留文件名 —— 抓取场景的目录结构已由调用方决定。</summary>
    private static string TargetFor(string directory, string url, ISet<string> used)
    {
        var name = Path.GetFileName(new Uri(url).AbsolutePath);
        if (string.IsNullOrEmpty(name)) name = Guid.NewGuid().ToString("N") + ".bin";

        try
        {
            name = Uri.UnescapeDataString(name);
        }
        catch (UriFormatException)
        {
        }

        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());

        var candidate = Path.Combine(directory, safe);
        if (used.Add(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(safe);
        var ext = Path.GetExtension(safe);
        for (var n = 2; n < 10_000; n++)
        {
            candidate = Path.Combine(directory, $"{stem} ({n}){ext}");
            if (used.Add(candidate)) return candidate;
        }

        candidate = Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
        used.Add(candidate);
        return candidate;
    }

    public IEnumerable<JobRuntime> All() => _jobs.Values.OrderByDescending(r => r.Job.CreatedAt);

    /// <summary>
    /// 从内存表与状态库里移除一条任务记录。<b>只删记录，不动磁盘上的文件</b>。
    /// 在途任务拒绝移除（否则 worker 会往一个已经没人跟踪的作业里写）。
    /// </summary>
    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default)
    {
        if (!_jobs.TryGetValue(id, out var runtime)) return false;
        if (!runtime.Task.IsCompleted) return false;

        // 先删存储：反过来的话，存储删失败会留下「内存没有、库里还在」的孤儿记录，
        // 下次启动又被恢复出来。
        await _store.DeleteAsync(id, ct).ConfigureAwait(false);

        _jobs.TryRemove(id, out _);
        _cancels.TryRemove(id, out _);
        return true;
    }

    public bool Cancel(string id)
    {        if (!_cancels.TryRemove(id, out var cts)) return false;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 任务恰好在同一瞬间收尾并释放了 CTS：等于已经停下，按成功处理。
        }

        return true;
    }

    /// <summary>
    /// 退出前收尾：中断在途任务并落盘。被打断的任务标 Paused（下次启动续传），
    /// 与用户主动 Cancel 区分开。
    /// </summary>
    public async Task ShutdownAsync(TimeSpan grace)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        var active = _jobs.Values.Where(r => !r.Task.IsCompleted).ToArray();
        if (active.Length == 0) return;

        foreach (var runtime in active) _interrupted[runtime.Job.Id] = 0;

        foreach (var cts in _cancels.Values)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 任务刚好自己结束并释放了 CTS，忽略。
            }
        }

        var all = active.Select(r => r.Task).ToArray();
        await Task.WhenAny(Task.WhenAll(all), Task.Delay(grace)).ConfigureAwait(false);

        // 宽限期过了还没停下来（例如正卡在磁盘 IO）：直接补写暂停状态，
        // 引擎后续那次 Canceled 写入会被它覆盖回来。
        foreach (var runtime in active.Where(r => !r.Task.IsCompleted))
        {
            runtime.Job.Status = JobStatus.Paused;
            await SafeSaveAsync(runtime.Job).ConfigureAwait(false);
        }
    }

    private JobRuntime Enqueue(DownloadJob job)
    {
        // 同一任务已在跑就直接复用，否则两套 worker 会抢同一批段、互相覆盖进度。
        if (_jobs.TryGetValue(job.Id, out var existing) && !existing.Task.IsCompleted) return existing;

        // 重新入队的任务此刻是「排队中」而不是上次的终态，否则接口会先返回一遍旧状态。
        if (job.Status is JobStatus.Canceled or JobStatus.Failed or JobStatus.Paused)
            job.Status = JobStatus.Pending;

        var runtime = new JobRuntime(job);
        _jobs[job.Id] = runtime;
        Start(runtime);
        return runtime;
    }

    private void Start(JobRuntime runtime)
    {
        var job = runtime.Job;
        var cts = new CancellationTokenSource();
        _cancels[job.Id] = cts;

        var reporter = new Progress<DownloadProgress>(runtime.Update);

        runtime.Task = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _slots.WaitAsync(cts.Token).ConfigureAwait(false);
                acquired = true;

                await _engine.RunAsync(job, reporter, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                job.Status = _interrupted.ContainsKey(job.Id) ? JobStatus.Paused : JobStatus.Canceled;
                await SafeSaveAsync(job).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                if (job.Status is not (JobStatus.Completed or JobStatus.Canceled or JobStatus.Paused))
                    job.Status = JobStatus.Failed;

                await SafeSaveAsync(job).ConfigureAwait(false);
            }
            finally
            {
                if (acquired) _slots.Release();
                _cancels.TryRemove(job.Id, out _);
                _interrupted.TryRemove(job.Id, out _);
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void Register(DownloadJob job)
    {
        var runtime = new JobRuntime(job);
        _jobs[job.Id] = runtime;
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

    public async ValueTask DisposeAsync()
    {
        // 不 Dispose _slots：宽限期超时的任务之后仍会 Release，对已释放的 Semaphore 操作会抛异常。
        await ShutdownAsync(_options.ShutdownGracePeriod).ConfigureAwait(false);
    }
}
