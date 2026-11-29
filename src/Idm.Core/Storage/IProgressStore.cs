using Idm.Core.Models;

namespace Idm.Core.Storage;

public interface IProgressStore
{
    Task SaveAsync(DownloadJob job, CancellationToken ct = default);

    Task<DownloadJob?> LoadAsync(string id, CancellationToken ct = default);

    Task DeleteAsync(string id, CancellationToken ct = default);
}
