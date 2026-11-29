using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using Idm.Core.Jobs;
using Idm.Core.Models;
using Idm.Desktop.Utilities;

namespace Idm.Desktop.ViewModels;

/// <summary>
/// 一行任务卡片。JobRuntime 本身没有变更通知，由 MainViewModel 定时把最新快照灌进来。
/// </summary>
public sealed class JobItemViewModel : INotifyPropertyChanged
{
    private static readonly Brush Blue = Make("#2F6BFF");
    private static readonly Brush Green = Make("#12A150");
    private static readonly Brush Red = Make("#E5484D");
    private static readonly Brush Amber = Make("#E08B00");
    private static readonly Brush Gray = Make("#8A919E");

    private string _fileName = string.Empty;
    private string _url = string.Empty;
    private string _filePath = string.Empty;
    private double _percent;
    private string _percentText = "0%";
    private string _sizeText = string.Empty;
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _stateText = string.Empty;
    private Brush _stateBrush = Gray;
    private string _detail = string.Empty;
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

    public string SizeText
    {
        get => _sizeText;
        private set => Set(ref _sizeText, value, nameof(SizeText));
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

        // 探测完成前 Total 为 0，此时只能相信 Job 上已有的进度。
        var percent = progress.Total > 0 ? progress.Percent : job.Percent;
        if (job.Status == JobStatus.Completed) percent = 100;
        Percent = percent;
        PercentText = $"{percent:F1}%";

        SizeText = progress.Total > 0
            ? $"{Format.Bytes(progress.Downloaded)} / {Format.Bytes(progress.Total)}"
            : Format.Bytes(progress.Downloaded);

        var running = job.Status == JobStatus.Running && progress.BytesPerSecond > 0;
        SpeedText = running ? Format.Speed(progress.BytesPerSecond) : string.Empty;
        EtaText = running && progress.Eta is { } eta ? $"剩余 {Format.Duration(eta)}" : string.Empty;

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

        Detail = job.Error is { Length: > 0 } error ? $"{job.Url}\n{error}" : job.Url;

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
