using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using Fidm.Core;
using Fidm.Core.Engine;
using Fidm.Core.Jobs;
using Fidm.Core.Links;
using Fidm.Core.Models;
using Fidm.Core.Storage;
using Fidm.Desktop.Utilities;

namespace Fidm.Desktop.ViewModels;

/// <summary>
/// 桌面端主视图模型。直接驱动 JobRegistry（与 HTTP API 同一套调度），
/// 进度靠定时轮询而不是事件订阅 —— JobRuntime 只存最新快照，没有变更通知。
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly FidmOptions _options;
    private readonly IProgressStore _store;
    private readonly TransferEngine _engine;
    private readonly JobRegistry _registry;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _netTimer;
    private readonly NetworkSpeed _networkSpeed = new();
    private readonly PublicIp _publicIp = new();
    private readonly Dictionary<string, JobItemViewModel> _index = new(StringComparer.Ordinal);
    private readonly string _storeDescription;

    /// <summary>全量行（未过滤）。Jobs 是它在当前分类下的视图。</summary>
    private readonly List<JobItemViewModel> _all = new();

    /// <summary>
    /// 本次会话已经分配出去的目标路径。只看 File.Exists 不够：
    /// 排队中的任务还没创建文件，同名链接会在同一秒里抢到同一个路径。
    /// </summary>
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);

    private string _urlInput = string.Empty;
    private string _saveDirectory;
    private string _statusLine = "正在启动…";
    private string? _busyStatus;
    private string? _notice;
    private DateTime _noticeUntil;
    private bool _isBusy;
    private bool _clipboardWatchEnabled = true;
    private bool _hasJobs;
    private int _lastCount = -1;
    private int _connections;
    private long _rateLimitKb;
    private CategoryItem? _selectedCategory;
    private JobItemViewModel? _selectedJob;
    private string _machineSpeedText = "↓ —   ↑ —";
    private string _publicIpText = "公网 IP 查询中…";
    private string _publicIpTip = "正在查询公网出口 IP";
    private int _activeCount;
    private bool _publicIpBusy;
    private DateTime _publicIpNextAt;
    private bool _disposed;

    // 输入框每敲一个字符都要算链接数量，粘贴几百条时重复正则会卡，缓存上一次结果。
    private string _parsedFrom = "\u0000";
    private List<ParsedLink> _parsedLinks = new();

    public MainViewModel(FidmOptions? options = null)
    {
        _options = options ?? new FidmOptions();
        _store = ProgressStoreFactory.Create(_options);
        _engine = new TransferEngine(_options, _store);
        _registry = new JobRegistry(_engine, _store, _options);
        _storeDescription = ProgressStoreFactory.Describe(_store, _options);
        _saveDirectory = _options.DownloadDirectory;
        _connections = Math.Clamp(_options.MaxConnections, 1, 32);
        _rateLimitKb = Math.Max(0, _options.MaxBytesPerSecond / 1024);

        Categories = new ObservableCollection<CategoryItem>
        {
            new("all", "全部任务", "\uE8B7", Gray(), 8),
            new(FileKind.Archive, "压缩文件", "\uE8B7", Colored(FileKind.Archive), 26),
            new(FileKind.Document, "文档", "\uE8A5", Colored(FileKind.Document), 26),
            new(FileKind.Music, "音乐", "\uE8D6", Colored(FileKind.Music), 26),
            new(FileKind.Program, "程序", "\uE756", Colored(FileKind.Program), 26),
            new(FileKind.Video, "视频", "\uE714", Colored(FileKind.Video), 26),
            new("unfinished", "未完成", "\uE896", Gray(), 8),
            new("finished", "已完成", "\uE73E", Colored(FileKind.Program), 8),
            new("grab", "站点抓取方案", "\uE774", Gray(), 8, selectable: false),
            new("queue", "队列", "\uE8FD", Gray(), 8, selectable: false)
        };

        _selectedCategory = Categories[0];

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _timer.Tick += (_, _) => Refresh();

        // 网速单独用 1 秒节拍：300ms 的刷新间隔做差分会把速率抖成噪声。
        _netTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _netTimer.Tick += OnNetTick;
        _netTimer.Start();

        _ = RefreshPublicIpAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>当前分类下的可见行。</summary>
    public ObservableCollection<JobItemViewModel> Jobs { get; } = new();

    public ObservableCollection<CategoryItem> Categories { get; }

    public static IReadOnlyList<int> ConnectionOptions { get; } = new[] { 1, 2, 4, 8, 16, 32 };

    public CategoryItem? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (!Set(ref _selectedCategory, value, nameof(SelectedCategory))) return;
            SyncVisible();
        }
    }

    public JobItemViewModel? SelectedJob
    {
        get => _selectedJob;
        set
        {
            if (!Set(ref _selectedJob, value, nameof(SelectedJob))) return;
            OnPropertyChanged(nameof(CanResumeSelected));
            OnPropertyChanged(nameof(CanCancelSelected));
        }
    }

    public bool CanResumeSelected => _selectedJob?.CanResume == true;

    public bool CanCancelSelected => _selectedJob?.CanCancel == true;

    public string UrlInput
    {
        get => _urlInput;
        set
        {
            if (!Set(ref _urlInput, value, nameof(UrlInput))) return;

            _parsedFrom = "\u0000";
            OnPropertyChanged(nameof(InputHint));
            OnPropertyChanged(nameof(AddButtonText));
        }
    }

    public string SaveDirectory
    {
        get => _saveDirectory;
        set => Set(ref _saveDirectory, value, nameof(SaveDirectory));
    }

    /// <summary>每个任务内部的连接数（1–32）。</summary>
    public int Connections
    {
        get => _connections;
        set => Set(ref _connections, Math.Clamp(value, 1, 32), nameof(Connections));
    }

    /// <summary>全局限速，单位 KB/s，0 表示不限；改动立即作用到运行中的任务。</summary>
    public long RateLimitKb
    {
        get => _rateLimitKb;
        set
        {
            if (!Set(ref _rateLimitKb, Math.Max(0, value), nameof(RateLimitKb))) return;
            _engine.ApplyRateLimit(_rateLimitKb * 1024L);
        }
    }

    public string StoreDescription => _storeDescription;

    public string StateDirectory => _options.StateDirectory;

    public string StatusLine
    {
        get => _statusLine;
        private set => Set(ref _statusLine, value, nameof(StatusLine));
    }

    /// <summary>本机整机上下行速率，与任务的下载速度不是一回事。</summary>
    public string MachineSpeedText
    {
        get => _machineSpeedText;
        private set => Set(ref _machineSpeedText, value, nameof(MachineSpeedText));
    }

    public string PublicIpText
    {
        get => _publicIpText;
        private set => Set(ref _publicIpText, value, nameof(PublicIpText));
    }

    public string PublicIpTip
    {
        get => _publicIpTip;
        private set => Set(ref _publicIpTip, value, nameof(PublicIpTip));
    }

    /// <summary>状态为下载中的任务数。</summary>
    public int ActiveCount
    {
        get => _activeCount;
        private set
        {
            if (!Set(ref _activeCount, value, nameof(ActiveCount))) return;
            OnPropertyChanged(nameof(ActiveCountText));
        }
    }

    public string ActiveCountText => $"下载中 {_activeCount}";

    /// <summary>
    /// 输入框旁边那行小字。要区分「能下的」「认得出但引擎没接的」和「根本不支持的」，
    /// 否则用户粘贴磁力链后会看到「0 个链接」却不知道为什么。
    /// </summary>
    public string InputHint
    {
        get
        {
            var links = ParsedInput();
            if (links.Count == 0) return "每行一个链接，支持 HTTP / 磁力 / 种子文件 / 迅雷链；Shift+Enter 换行";

            var supported = links.Count(link => link.Support == LinkSupport.Supported);
            var rest = links.Where(link => link.Support != LinkSupport.Supported).ToList();
            if (rest.Count == 0) return supported == 1 ? "1 个链接" : $"已识别 {supported} 个链接，会一起加入队列";

            var kinds = string.Join("、", rest.Select(link => link.KindName).Distinct().Take(3));

            if (supported == 0)
            {
                return rest.Any(link => link.Support == LinkSupport.Pending)
                    ? $"识别到 {links.Count} 个链接（{kinds}），当前版本还不能下载"
                    : $"识别到 {links.Count} 个链接（{kinds}），没有可下载的地址";
            }

            return $"已识别 {supported} 个可下载链接，另有 {rest.Count} 个暂不支持（{kinds}）";
        }
    }

    public string AddButtonText
    {
        get
        {
            var count = InputCount();
            return count > 1 ? $"下载 {count} 个" : "下载";
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value, nameof(IsBusy))) OnPropertyChanged(nameof(CanAdd));
        }
    }

    public bool CanAdd => !_isBusy;

    public bool HasJobs
    {
        get => _hasJobs;
        private set => Set(ref _hasJobs, value, nameof(HasJobs));
    }

    /// <summary>是否监视剪贴板。关掉后不再弹下载提示，但监听器仍挂着（开关不重建句柄）。</summary>
    public bool ClipboardWatchEnabled
    {
        get => _clipboardWatchEnabled;
        set => Set(ref _clipboardWatchEnabled, value, nameof(ClipboardWatchEnabled));
    }

    /// <summary>该地址是否已在任务列表里（含历史记录）。</summary>
    public bool ContainsUrl(string url) =>
        _registry.All().Any(r => string.Equals(r.Job.Url, url, StringComparison.OrdinalIgnoreCase));

    public async Task<string> InitializeAsync()
    {
        _timer.Start();

        try
        {
            var summary = await _registry.RestoreAsync();
            Refresh();

            return summary.Resumed > 0
                ? $"已恢复 {summary.Resumed} 个未完成任务"
                : summary.Scanned > 0
                    ? $"就绪，已载入 {summary.Scanned} 条历史记录"
                    : "就绪";
        }
        catch (Exception ex)
        {
            Refresh();
            return $"载入历史任务失败：{ex.Message}";
        }
    }

    /// <summary>提交输入框里的全部链接。不支持或引擎未接入的协议在这里被拦下并说明原因。</summary>
    public async Task<(bool Ok, string Message)> AddAsync()
    {
        var links = ParsedInput();
        var urls = links
            .Where(link => link.Support == LinkSupport.Supported && !string.IsNullOrEmpty(link.Url))
            .Select(link => link.Url!)
            .ToList();

        if (urls.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(UrlInput)) return (false, "请先粘贴下载链接，每行一个");

            var pending = links
                .Where(link => link.Support == LinkSupport.Pending)
                .Select(link => link.KindName)
                .Distinct()
                .ToList();

            return pending.Count > 0
                ? (false, $"识别到 {string.Join("、", pending)} 链接，当前版本还没接入对应引擎")
                : (false, "没有识别到可下载的链接");
        }

        var unsupported = links.Count - urls.Count;

        var (ok, message) = await AddUrlsAsync(urls);
        if (ok) UrlInput = string.Empty;

        // 混合输入时不能静默丢掉不可用的那几条，否则用户以为整批都进了队列。
        if (ok && unsupported > 0) message += $"；另有 {unsupported} 个链接因协议未接入被跳过";

        return (ok, message);
    }

    /// <summary>
    /// 直接提交一批地址（新建任务对话框、剪贴板提示框都走这里）。
    /// 逐条解析（每条要探一次响应头拿真实文件名），单条失败不影响其余，最后汇总数量。
    /// </summary>
    public async Task<(bool Ok, string Message)> AddUrlsAsync(IReadOnlyList<string> source)
    {
        var urls = source as List<string> ?? source.ToList();

        if (urls.Count == 0) return (false, "没有可下载的链接");

        if (string.IsNullOrWhiteSpace(SaveDirectory)) return (false, "请选择保存目录");

        var truncated = urls.Count > UrlBatch.MaxCount;
        if (truncated) urls = urls.Take(UrlBatch.MaxCount).ToList();

        IsBusy = true;
        try
        {
            Directory.CreateDirectory(SaveDirectory);

            // 落盘目录交给引擎决定文件名，这里只提供目录。
            _options.DownloadDirectory = SaveDirectory;
            _options.MaxConnections = Connections;
            _engine.ApplyRateLimit(RateLimitKb * 1024L);

            var known = new HashSet<string>(_registry.All().Select(r => r.Job.Url), StringComparer.OrdinalIgnoreCase);

            var added = 0;
            var skipped = 0;
            var failed = 0;
            string? firstError = null;

            for (var i = 0; i < urls.Count; i++)
            {
                var url = urls[i];

                SetBusy(urls.Count == 1
                    ? "正在解析链接…"
                    : $"正在解析 {i + 1}/{urls.Count}…");

                if (!known.Add(url))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    // 文件名由引擎从 Content-Disposition 推导，重名在落盘前通过回调改掉。
                    await _registry.SubmitAsync(url, null, null, CancellationToken.None, ReservePath);
                    added++;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                }
            }

            var parts = new List<string> { $"已加入 {added} 个任务" };
            if (skipped > 0) parts.Add($"跳过 {skipped} 个已在列表中的链接");
            if (failed > 0) parts.Add($"{failed} 个提交失败（{firstError}）");
            if (truncated) parts.Add($"单次上限 {UrlBatch.MaxCount} 个");

            var message = string.Join("；", parts);

            if (added > 0) SetNotice(message);

            Refresh();
            return (added > 0, message);
        }
        catch (Exception ex)
        {
            return (false, $"添加失败：{ex.Message}");
        }
        finally
        {
            _busyStatus = null;
            IsBusy = false;
        }
    }

    public bool Cancel(string id)
    {
        var ok = _registry.Cancel(id);
        if (ok) Refresh();
        return ok;
    }

    public async Task<string?> ResumeAsync(string id)
    {
        try
        {
            await _registry.ResumeAsync(id);
            Refresh();
            return null;
        }
        catch (Exception ex)
        {
            return $"继续失败：{ex.Message}";
        }
    }

    /// <summary>继续当前分类下所有可续传的任务。</summary>
    public async Task<string> StartAllAsync()
    {
        var targets = _all.Where(item => item.CanResume).ToList();
        if (targets.Count == 0) return "当前没有可继续的任务";

        var failed = 0;
        foreach (var item in targets)
        {
            try
            {
                await _registry.ResumeAsync(item.Id);
            }
            catch (Exception)
            {
                failed++;
            }
        }

        Refresh();
        SetNotice(failed == 0
            ? $"已继续 {targets.Count} 个任务"
            : $"已继续 {targets.Count - failed} 个，{failed} 个启动失败");

        return StatusLine;
    }

    /// <summary>停止所有在途任务（保留进度，之后可继续）。</summary>
    public int StopAll()
    {
        var active = _all.Where(item => item.CanCancel).ToList();
        foreach (var item in active) _registry.Cancel(item.Id);

        Refresh();
        if (active.Count > 0) SetNotice($"已停止 {active.Count} 个任务");
        return active.Count;
    }

    /// <summary>从列表移除记录（不动磁盘文件）。在途任务会被跳过。</summary>
    public async Task<int> RemoveAsync(IReadOnlyList<JobItemViewModel> targets)
    {
        var removed = 0;
        foreach (var item in targets)
        {
            try
            {
                if (await _registry.RemoveAsync(item.Id)) removed++;
            }
            catch (Exception)
            {
                // 单条删不掉不该让整批中断。
            }
        }

        Refresh();
        return removed;
    }

    /// <summary>清掉已完成 / 失败 / 已取消的记录。</summary>
    public Task<int> RemoveFinishedAsync() => RemoveAsync(
        _all.Where(item => item.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Canceled)
            .ToList());

    /// <summary>「删除全部」：移除所有已结束的记录，在途任务跳过并计数。</summary>
    public async Task<(int Removed, int Skipped)> RemoveAllAsync()
    {
        var targets = _all.Where(item => !item.CanCancel).ToList();
        var skipped = _all.Count - targets.Count;

        if (targets.Count == 0) return (0, skipped);

        var removed = await RemoveAsync(targets);
        return (removed, skipped);
    }

    public void Refresh()
    {
        var runtimes = _registry.All().ToList();

        _all.Clear();
        var alive = new HashSet<string>(runtimes.Count, StringComparer.Ordinal);

        foreach (var runtime in runtimes)
        {
            var id = runtime.Job.Id;
            alive.Add(id);

            if (_index.TryGetValue(id, out var item))
            {
                item.Update(runtime);
            }
            else
            {
                item = new JobItemViewModel(runtime);
                _index[id] = item;
            }

            _all.Add(item);
        }

        // 注册表里已经没有的（被移除或从未存在），一并从索引里清掉。
        if (_index.Count != alive.Count)
        {
            foreach (var id in _index.Keys.Where(id => !alive.Contains(id)).ToList())
                _index.Remove(id);
        }

        UpdateCategoryCounts();
        SyncVisible();

        if (_all.Count != _lastCount)
        {
            _lastCount = _all.Count;
            HasJobs = _all.Count > 0;
        }

        // 下载中数量与状态文案无关，先更新：忙碌提示期间状态栏被占，但数字不能停住。
        var running = runtimes.Count(r => !r.Task.IsCompleted);
        ActiveCount = running;

        // 提交期间状态栏留给进度提示，否则每 300ms 的轮询会把它盖掉。
        if (IsBusy && _busyStatus is not null)
        {
            StatusLine = _busyStatus;
            return;
        }

        if (_notice is not null && DateTime.UtcNow < _noticeUntil)
        {
            StatusLine = _notice;
            return;
        }

        var speed = runtimes.Where(r => !r.Task.IsCompleted).Sum(r => r.Progress.BytesPerSecond);

        StatusLine = running > 0
            ? $"活动 {running} 个   ·   任务速度 {Format.Speed(speed)}   ·   共 {_all.Count} 个任务   ·   {_storeDescription}"
            : $"空闲   ·   共 {_all.Count} 个任务   ·   {_storeDescription}";
    }

    /// <summary>状态栏右侧的整机网速与公网 IP 都用这个 1 秒节拍推进。</summary>
    private void OnNetTick(object? sender, EventArgs e)
    {
        var (down, up) = _networkSpeed.Sample();
        MachineSpeedText = $"↓ {Format.Speed(down)}   ↑ {Format.Speed(up)}";

        if (!_publicIpBusy && DateTime.UtcNow >= _publicIpNextAt)
            _ = RefreshPublicIpAsync();
    }

    /// <summary>查询公网出口 IP。失败不抛，把原因塞进 ToolTip。</summary>
    public async Task RefreshPublicIpAsync()
    {
        if (_publicIpBusy || _disposed) return;

        _publicIpBusy = true;
        if (PublicIpText.Length == 0) PublicIpText = "公网 IP 查询中…";

        try
        {
            var (ip, source, error) = await _publicIp.ResolveAsync();
            if (ip is not null)
            {
                PublicIpText = ip;
                PublicIpTip = $"来源 {source}，点击重新查询";
                _publicIpNextAt = DateTime.UtcNow.AddMinutes(10);
            }
            else
            {
                PublicIpText = "公网 IP 未知";
                PublicIpTip = $"{error}，点击重试";
                _publicIpNextAt = DateTime.UtcNow.AddMinutes(2);
            }
        }
        catch (Exception ex)
        {
            PublicIpText = "公网 IP 未知";
            PublicIpTip = $"{ex.Message}，点击重试";
            _publicIpNextAt = DateTime.UtcNow.AddMinutes(2);
        }
        finally
        {
            _publicIpBusy = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _timer.Stop();
        _netTimer.Stop();
        _publicIp.Dispose();

        // 先让作业表把在途任务转为 Paused 并落盘，再关引擎和库；顺序反了会丢掉最后一段进度。
        Lifecycle.Write("vm: dispose registry");
        await _registry.DisposeAsync();
        Lifecycle.Write("vm: dispose engine");
        await _engine.DisposeAsync();
        Lifecycle.Write("vm: dispose store");
        if (_store is IAsyncDisposable disposable) await disposable.DisposeAsync();
        Lifecycle.Write("vm: dispose done");
    }

    private void UpdateCategoryCounts()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["all"] = _all.Count };

        foreach (var item in _all)
        {
            counts[item.Category] = counts.TryGetValue(item.Category, out var n) ? n + 1 : 1;

            var bucket = item.Status == JobStatus.Completed ? "finished" : "unfinished";
            counts[bucket] = counts.TryGetValue(bucket, out var m) ? m + 1 : 1;
        }

        foreach (var category in Categories)
            category.Count = counts.TryGetValue(category.Key, out var value) ? value : 0;
    }

    private bool Matches(JobItemViewModel item) => _selectedCategory?.Key switch
    {
        null or "all" => true,
        "unfinished" => item.Status != JobStatus.Completed,
        "finished" => item.Status == JobStatus.Completed,
        // 这两个分类还没有实现，点不动，进来就是空。
        "grab" or "queue" => false,
        var key => item.Category == key
    };

    /// <summary>
    /// 把 Jobs 对齐到「当前分类下的期望序列」。
    /// 每 300ms 调一次，所以先走快路径：顺序没变就直接返回，避免无谓的集合通知
    /// 把选中行和滚动位置抖掉。
    /// </summary>
    private void SyncVisible()
    {
        var desired = new List<JobItemViewModel>(_all.Count);
        foreach (var item in _all)
            if (Matches(item)) desired.Add(item);

        if (desired.Count == Jobs.Count)
        {
            var same = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (ReferenceEquals(Jobs[i], desired[i])) continue;
                same = false;
                break;
            }

            if (same) return;
        }

        for (var i = Jobs.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(Jobs[i])) Jobs.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var existing = Jobs.IndexOf(desired[i]);
            if (existing == i) continue;

            if (existing > i) Jobs.Move(existing, i);
            else Jobs.Insert(i, desired[i]);
        }
    }

    /// <summary>解析结果按输入文本缓存：InputHint 与按钮文案都会调，不能每次都重扫。</summary>
    private List<ParsedLink> ParsedInput()
    {
        if (string.Equals(_parsedFrom, _urlInput, StringComparison.Ordinal)) return _parsedLinks;

        _parsedFrom = _urlInput;
        _parsedLinks = UrlBatch.ParseDetailed(_urlInput);
        return _parsedLinks;
    }

    /// <summary>只数当前能下的，磁力链这类「认得出但引擎没接」的不计入按钮数量。</summary>
    private int InputCount() => ParsedInput().Count(link => link.Support == LinkSupport.Supported);

    /// <summary>
    /// 落盘前解决重名。文件已存在，或本次会话里已经分配过同名路径，都加序号。
    /// 引擎在 PrepareAsync 内部调用，因此进 store 的路径一定是最终路径。
    /// </summary>
    private string ReservePath(string path)
    {
        lock (_reserved)
        {
            if (!File.Exists(path) && _reserved.Add(path)) return path;

            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory)) directory = SaveDirectory;

            var stem = Path.GetFileNameWithoutExtension(path);
            var extension = Path.GetExtension(path);

            for (var i = 1; i < 1000; i++)
            {
                var candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
                if (File.Exists(candidate)) continue;
                if (_reserved.Add(candidate)) return candidate;
            }

            var fallback = Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
            _reserved.Add(fallback);
            return fallback;
        }
    }

    private void SetBusy(string text)
    {
        _busyStatus = text;
        StatusLine = text;
    }

    private void SetNotice(string text, int seconds = 8)
    {
        _notice = text;
        _noticeUntil = DateTime.UtcNow.AddSeconds(seconds);
        StatusLine = text;
    }

    private static System.Windows.Media.Brush Colored(string category) => FileKind.IconOf(category).Brush;

    private static System.Windows.Media.Brush Gray()
    {
        var brush = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#8A919E"));
        brush.Freeze();
        return brush;
    }

    private bool Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
