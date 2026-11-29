using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using Idm.Core;
using Idm.Core.Engine;
using Idm.Core.Jobs;
using Idm.Core.Models;
using Idm.Core.Storage;
using Idm.Desktop.Utilities;

namespace Idm.Desktop.ViewModels;

/// <summary>
/// 桌面端主视图模型。直接驱动 JobRegistry（与 HTTP API 同一套调度），
/// 进度靠定时轮询而不是事件订阅 —— JobRuntime 只存最新快照，没有变更通知。
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly IdmOptions _options;
    private readonly IProgressStore _store;
    private readonly DownloadEngine _engine;
    private readonly JobRegistry _registry;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, JobItemViewModel> _index = new(StringComparer.Ordinal);
    private readonly string _storeDescription;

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
    private int _lastCount = -1;
    private bool _disposed;

    // 输入框每敲一个字符都要算链接数量，粘贴几百条时重复正则会卡，缓存上一次结果。
    private string _parsedFrom = "\u0000";
    private int _parsedCount;

    public MainViewModel(IdmOptions? options = null)
    {
        _options = options ?? new IdmOptions();
        _store = ProgressStoreFactory.Create(_options);
        _engine = new DownloadEngine(_options, _store);
        _registry = new JobRegistry(_engine, _store, _options);
        _storeDescription = ProgressStoreFactory.Describe(_store, _options);
        _saveDirectory = _options.DownloadDirectory;

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _timer.Tick += (_, _) => Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<JobItemViewModel> Jobs { get; } = new();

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

    public string StatusLine
    {
        get => _statusLine;
        private set => Set(ref _statusLine, value, nameof(StatusLine));
    }

    /// <summary>输入框下方那行小字：告诉用户这次会下几个。</summary>
    public string InputHint => InputCount() switch
    {
        0 => "每行一个链接，可一次粘贴多个；Shift+Enter 换行",
        1 => "1 个链接",
        var n => $"已识别 {n} 个链接，会一起加入队列"
    };

    public string AddButtonText => InputCount() > 1 ? $"下载 {InputCount()} 个" : "开始下载";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value, nameof(IsBusy))) OnPropertyChanged(nameof(CanAdd));
        }
    }

    public bool CanAdd => !_isBusy;

    public bool HasJobs => Jobs.Count > 0;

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

    /// <summary>
    /// 一次提交输入框里的全部链接。
    /// </summary>
    public async Task<(bool Ok, string Message)> AddAsync(int connections, long limitBytesPerSecond)
    {
        var urls = UrlBatch.Parse(UrlInput);

        if (urls.Count == 0)
        {
            return string.IsNullOrWhiteSpace(UrlInput)
                ? (false, "请先粘贴下载链接，每行一个")
                : (false, "没有识别到有效的 http / https 链接");
        }

        var (ok, message) = await AddUrlsAsync(urls, connections, limitBytesPerSecond);
        if (ok) UrlInput = string.Empty;
        return (ok, message);
    }

    /// <summary>
    /// 直接提交一批地址（剪贴板提示框走这里，不经过输入框）。
    /// 逐条解析（每条要探一次响应头拿真实文件名），单条失败不影响其余，最后汇总数量。
    /// </summary>
    public async Task<(bool Ok, string Message)> AddUrlsAsync(
        IReadOnlyList<string> source,
        int connections,
        long limitBytesPerSecond)
    {
        var urls = source as List<string> ?? source.ToList();

        if (urls.Count == 0) return (false, "没有识别到有效的 http / https 链接");

        if (string.IsNullOrWhiteSpace(SaveDirectory)) return (false, "请选择保存目录");

        var truncated = urls.Count > UrlBatch.MaxCount;
        if (truncated) urls = urls.Take(UrlBatch.MaxCount).ToList();

        IsBusy = true;
        try
        {
            Directory.CreateDirectory(SaveDirectory);

            // 落盘目录交给引擎决定文件名，这里只提供目录。
            _options.DownloadDirectory = SaveDirectory;
            _options.MaxConnections = Math.Clamp(connections, 1, 32);
            _options.MaxBytesPerSecond = Math.Max(0, limitBytesPerSecond);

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

    public bool Cancel(string id) => _registry.Cancel(id);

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

    public void Refresh()
    {
        var runtimes = _registry.All().ToList();
        var alive = new HashSet<string>(runtimes.Select(r => r.Job.Id), StringComparer.Ordinal);

        for (var i = Jobs.Count - 1; i >= 0; i--)
        {
            if (alive.Contains(Jobs[i].Id)) continue;
            _index.Remove(Jobs[i].Id);
            Jobs.RemoveAt(i);
        }

        for (var i = 0; i < runtimes.Count; i++)
        {
            var runtime = runtimes[i];

            if (_index.TryGetValue(runtime.Job.Id, out var item))
            {
                item.Update(runtime);
                continue;
            }

            item = new JobItemViewModel(runtime);
            _index[runtime.Job.Id] = item;
            Jobs.Insert(Math.Min(i, Jobs.Count), item);
        }

        if (Jobs.Count != _lastCount)
        {
            _lastCount = Jobs.Count;
            OnPropertyChanged(nameof(HasJobs));
        }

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

        var running = runtimes.Count(r => !r.Task.IsCompleted);
        var speed = runtimes.Where(r => !r.Task.IsCompleted).Sum(r => r.Progress.BytesPerSecond);

        StatusLine = running > 0
            ? $"活动 {running} 个   ·   总速度 {Format.Speed(speed)}   ·   共 {runtimes.Count} 个任务   ·   {_storeDescription}"
            : $"空闲   ·   共 {runtimes.Count} 个任务   ·   {_storeDescription}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _timer.Stop();

        // 先让作业表把在途任务转为 Paused 并落盘，再关引擎和库；顺序反了会丢掉最后一段进度。
        Lifecycle.Write("vm: dispose registry");
        await _registry.DisposeAsync();
        Lifecycle.Write("vm: dispose engine");
        await _engine.DisposeAsync();
        Lifecycle.Write("vm: dispose store");
        if (_store is IAsyncDisposable disposable) await disposable.DisposeAsync();
        Lifecycle.Write("vm: dispose done");
    }

    private int InputCount()
    {
        if (string.Equals(_parsedFrom, _urlInput, StringComparison.Ordinal)) return _parsedCount;

        _parsedFrom = _urlInput;
        _parsedCount = UrlBatch.Parse(_urlInput).Count;
        return _parsedCount;
    }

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
