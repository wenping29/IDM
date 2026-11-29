namespace Fidm.Core.Models;

/// <summary>一次进度采样的快照，供 CLI 进度条或 API 轮询使用。</summary>
public readonly record struct DownloadProgress(
    long Downloaded,
    long Total,
    double BytesPerSecond,
    int ActiveConnections)
{
    public double Percent => Total > 0 ? Math.Min(100d, Downloaded * 100d / Total) : 0;

    public TimeSpan? Eta => BytesPerSecond > 1024 && Total > Downloaded
        ? TimeSpan.FromSeconds((Total - Downloaded) / BytesPerSecond)
        : null;
}
