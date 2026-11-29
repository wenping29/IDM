using Fidm.Core.Models;

namespace Fidm.Core.Storage;

public interface IProgressStore
{
    Task SaveAsync(DownloadJob job, CancellationToken ct = default);

    Task<DownloadJob?> LoadAsync(string id, CancellationToken ct = default);

    /// <summary>枚举全部任务快照，供进程重启后恢复。按创建时间升序（老任务先恢复）。</summary>
    Task<IReadOnlyList<DownloadJob>> LoadAllAsync(CancellationToken ct = default);

    Task DeleteAsync(string id, CancellationToken ct = default);
}
