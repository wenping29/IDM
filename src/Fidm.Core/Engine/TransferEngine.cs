using Fidm.Core.Models;
using Fidm.Core.Storage;
using Fidm.Core.BitTorrent;

namespace Fidm.Core.Engine;

/// <summary>
/// 传输门面：把「一个任务交给哪个引擎」这件事收在一处。
///
/// 上层（CLI / API / 桌面端 / 任务表）只跟它打交道，不必知道 magnet 走 BT、
/// ftp 走谁。路由依据是来源形态而不是协议名——.torrent 是 http 取回来的，
/// 但内容必须按 piece 下载。
/// </summary>
public sealed class TransferEngine : IAsyncDisposable
{
    private readonly IProgressStore? _ownedStore;

    public TransferEngine(FidmOptions options, IProgressStore? store = null, HttpClient? httpClient = null)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));

        // 两个引擎必须看到同一份进度记录，否则同一个任务在两边各留一条。
        var shared = store ?? ProgressStoreFactory.Create(options);
        _ownedStore = store is null ? shared : null;

        Http = new DownloadEngine(options, shared, httpClient);
        Torrent = new TorrentEngine(options, shared, httpClient);

        Http.StageChanged += message => StageChanged?.Invoke(message);
        Torrent.StageChanged += message => StageChanged?.Invoke(message);
    }

    public DownloadEngine Http { get; }

    public TorrentEngine Torrent { get; }

    public FidmOptions Options { get; }

    public IProgressStore Store => Http.Store;

    /// <summary>阶段提示，两个引擎的事件都汇总到这里。</summary>
    public event Action<string>? StageChanged;

    /// <summary>
    /// 探测来源并登记任务。BT 来源（magnet / .torrent）走 BT 引擎，
    /// 其余交给 HTTP 引擎；FTP 仍是识别得出但未接入的状态。
    /// </summary>
    /// <param name="filePath">
    /// HTTP 是目标文件全路径；BT 是保存根目录（可空，空则用默认下载目录）。
    /// </param>
    public Task<DownloadJob> PrepareAsync(
        string source,
        string? filePath = null,
        HashSpec? expectedHash = null,
        CancellationToken ct = default,
        Func<string, string>? adjustTarget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        if (TorrentSources.LooksLikeTorrent(source))
        {
            // adjustTarget 是给「多个链接解析出同名文件」用的，BT 的落盘结构由种子决定，
            // 不存在重名冲突，故不传。
            return Torrent.PrepareAsync(source, string.IsNullOrWhiteSpace(filePath) ? null : filePath, ct);
        }

        return Http.PrepareAsync(source, filePath, expectedHash, ct, adjustTarget);
    }

    /// <summary>
    /// 按状态库里的旧记录重新准备任务（启动恢复 / 手动继续）。
    /// BT 必须传回保存根目录与 infohash：前者决定落到哪，后者决定能不能命中种子副本。
    /// </summary>
    public Task<DownloadJob> PrepareSavedAsync(DownloadJob saved, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(saved);

        if (saved.Kind == JobKind.BitTorrent)
        {
            return Torrent.PrepareAsync(
                saved.Url,
                saved.SaveDirectory ?? Options.DownloadDirectory,
                ct,
                saved.InfoHash);
        }

        return Http.PrepareAsync(saved.Url, saved.FilePath, saved.ExpectedHash, ct);
    }

    public Task RunAsync(
        DownloadJob job,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        return job.IsBitTorrent
            ? Torrent.RunAsync(job, progress, ct)
            : Http.RunAsync(job, progress, ct);
    }

    /// <summary>探测 + 执行一步完成，CLI 的主路径。</summary>
    public async Task<DownloadJob> DownloadAsync(
        string source,
        string? filePath = null,
        IProgress<DownloadProgress>? progress = null,
        HashSpec? expectedHash = null,
        CancellationToken ct = default)
    {
        var job = await PrepareAsync(source, filePath, expectedHash, ct).ConfigureAwait(false);
        await RunAsync(job, progress, ct).ConfigureAwait(false);
        return job;
    }

    /// <summary>全局限速。HTTP 是共享一个令牌桶；BT 是逐任务上限（MonoTorrent 的限制）。</summary>
    public void ApplyRateLimit(long bytesPerSecond)
    {
        var value = Math.Max(0, bytesPerSecond);
        Http.ApplyRateLimit(value);
        Torrent.ApplyRateLimit(value);
    }

    public async ValueTask DisposeAsync()
    {
        await Torrent.DisposeAsync().ConfigureAwait(false);
        await Http.DisposeAsync().ConfigureAwait(false);

        // 两个引擎都只借用 store，不负责释放；真正的主人在门面这里。
        if (_ownedStore is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }
}
