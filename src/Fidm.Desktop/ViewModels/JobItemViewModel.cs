using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using Fidm.Core.Jobs;
using Fidm.Core.Models;
using Fidm.Desktop.Utilities;

namespace Fidm.Desktop.ViewModels;

/// <summary>
/// 列表里的一行。JobRuntime 本身没有变更通知，由 MainViewModel 定时把最新快照灌进来。
/// </summary>
public sealed class JobItemViewModel : INotifyPropertyChanged
{
    private static readonly Brush Blue = Make("#3574E0");
    private static readonly Brush Green = Make("#2E9E4F");
    private static readonly Brush Red = Make("#D9534F");
    private static readonly Brush Amber = Make("#C98A00");
    private static readonly Brush Gray = Make("#8A919E");

    private string _fileName = string.Empty;
    private string _url = string.Empty;
    private string _filePath = string.Empty;
    private double _percent;
    private string _percentText = string.Empty;
    private string _sizeText = string.Empty;
    private string _totalText = "—";
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _lastTryText = string.Empty;
    private string _stateText = string.Empty;
    private Brush _stateBrush = Gray;
    private string _detail = string.Empty;
    private string _iconGlyph = "\uE7C3";
    private Brush _iconBrush = Gray;
    private string _category = FileKind.Other;
    private bool _showProgress;
    private bool _canCancel;
    private bool _canResume;
    private bool _canOpen;

    public JobItemViewModel(JobRuntime runtime)
    {
        Id = runtime.Job.Id;
        Update(runtime);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }

    public JobStatus Status { get; private set; }

    public string FileName
    {
        get => _fileName;
        private set => Set(ref _fileName, value, nameof(FileName));
    }

    public string Url
    {
        get => _url;
        private set => Set(ref _url, value, nameof(Url));
    }

    public string FilePath
    {
        get => _filePath;
        private set => Set(ref _filePath, value, nameof(FilePath));
    }

    public double Percent
    {
        get => _percent;
        private set => Set(ref _percent, value, nameof(Percent));
    }

    public string PercentText
    {
        get => _percentText;
        private set => Set(ref _percentText, value, nameof(PercentText));
    }

    /// <summary>已下 / 总量，鼠标悬停时看。</summary>
    public string SizeText
    {
        get => _sizeText;
        private set => Set(ref _sizeText, value, nameof(SizeText));
    }

    /// <summary>列表「大小」列：只放文件总大小，与 FIDM 一致。</summary>
    public string TotalText
    {
        get => _totalText;
        private set => Set(ref _totalText, value, nameof(TotalText));
    }

    public string SpeedText
    {
        get => _speedText;
        private set => Set(ref _speedText, value, nameof(SpeedText));
    }

    public string EtaText
    {
        get => _etaText;
        private set => Set(ref _etaText, value, nameof(EtaText));
    }

    /// <summary>最后一次真正发起下载尝试的时间（状态变为下载中 / 失败时打点）。</summary>
    public string LastTryText
    {
        get => _lastTryText;
        private set => Set(ref _lastTryText, value, nameof(LastTryText));
    }

    public string StateText
    {
        get => _stateText;
        private set => Set(ref _stateText, value, nameof(StateText));
    }

    public Brush StateBrush
    {
        get => _stateBrush;
        private set => Set(ref _stateBrush, value, nameof(StateBrush));
    }

    /// <summary>鼠标悬停显示的完整地址与错误原因。</summary>
    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value, nameof(Detail));
    }

    public string IconGlyph
    {
        get => _iconGlyph;
        private set => Set(ref _iconGlyph, value, nameof(IconGlyph));
    }

    public Brush IconBrush
    {
        get => _iconBrush;
        private set => Set(ref _iconBrush, value, nameof(IconBrush));
    }

    public string Category
    {
        get => _category;
        private set => Set(ref _category, value, nameof(Category));
    }

    /// <summary>是否显示名字下方的细进度条与百分比（已完成的就不再刷这两样）。</summary>
    public bool ShowProgress
    {
        get => _showProgress;
        private set => Set(ref _showProgress, value, nameof(ShowProgress));
    }

    public bool CanCancel
    {
        get => _canCancel;
        private set => Set(ref _canCancel, value, nameof(CanCancel));
    }

    public bool CanResume
    {
        get => _canResume;
        private set => Set(ref _canResume, value, nameof(CanResume));
    }

    public bool CanOpen
    {
        get => _canOpen;
        private set => Set(ref _canOpen, value, nameof(CanOpen));
    }

    public void Update(JobRuntime runtime)
    {
        var job = runtime.Job;
        var progress = runtime.Progress;

        FilePath = job.FilePath;
        FileName = string.IsNullOrEmpty(job.FilePath) ? job.Url : Path.GetFileName(job.FilePath);
        Url = job.Url;
        Category = FileKind.CategoryOf(job.FilePath);
        (IconGlyph, IconBrush) = FileKind.IconOf(Category);

        // 探测完成前 Total 为 0，此时只能相信 Job 上已有的进度。
        var percent = progress.Total > 0 ? progress.Percent : job.Percent;
        if (job.Status == JobStatus.Completed) percent = 100;
        Percent = percent;
        PercentText = ShowProgress || job.Status != JobStatus.Completed ? $"{percent:F1}%" : string.Empty;

        var total = Math.Max(progress.Total, job.TotalBytes);
        TotalText = total > 0 ? Format.Bytes(total) : "—";
        SizeText = total > 0
            ? $"{Format.Bytes(progress.Downloaded)} / {Format.Bytes(total)}"
            : Format.Bytes(progress.Downloaded);

        var running = job.Status == JobStatus.Running && progress.BytesPerSecond > 0;
        SpeedText = running ? Format.Speed(progress.BytesPerSecond) : string.Empty;
        EtaText = running && progress.Eta is { } eta ? Format.Duration(eta) : string.Empty;

        // 状态切换时给「最后尝试」打点：只有真正开跑和失败算一次尝试，排队不算。
        if (job.Status != Status)
        {
            // 小文件可能在一个轮询周期内就下完了，没见过 Running 状态，
            // 完成时补一次打点，否则「最后尝试」列会一直空着。
            if (job.Status is JobStatus.Running or JobStatus.Failed ||
                (job.Status is JobStatus.Completed && LastTryText.Length == 0))
            {
                var now = DateTime.Now;
                LastTryText = now.Date == DateTime.Today ? now.ToString("HH:mm:ss") : now.ToString("MM-dd HH:mm");
            }

            Status = job.Status;
        }

        (StateText, StateBrush) = job.Status switch
        {
            JobStatus.Pending => ("排队中", Gray),
            JobStatus.Running => ("下载中", Blue),
            JobStatus.Completed => ("已完成", Green),
            JobStatus.Failed => ("失败", Red),
            JobStatus.Paused => ("已暂停", Amber),
            JobStatus.Canceled => ("已取消", Gray),
            _ => ("未知", Gray)
        };

        ShowProgress = job.Status is JobStatus.Running or JobStatus.Pending or JobStatus.Paused;
        if (job.Status == JobStatus.Completed) PercentText = string.Empty;

        // BT 的「分段数」没有意义，改成「已完成块数 / 总块数 + 当前连接数」，
        // 这是判断「是在下还是没找到节点」的唯一依据。
        var kindLine = job.IsBitTorrent && job.PieceCount > 0
            ? $"BT · {job.PiecesDone}/{job.PieceCount} 块 · 连接 {progress.ActiveConnections}"
            : job.IsBitTorrent ? "BT · 等待元数据" : string.Empty;

        Detail = job.Error is { Length: > 0 } error
            ? $"{job.Url}\n{SizeText}\n{kindLine}\n{error}"
            : $"{job.Url}\n{SizeText}\n{kindLine}".TrimEnd();

        var completed = runtime.Task.IsCompleted;
        CanCancel = !completed && job.Status is JobStatus.Running or JobStatus.Pending;
        CanResume = completed &&
                    job.Status is JobStatus.Pending or JobStatus.Paused or JobStatus.Failed or JobStatus.Canceled;
        CanOpen = job.Status == JobStatus.Completed;
    }

    private bool Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private static Brush Make(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
