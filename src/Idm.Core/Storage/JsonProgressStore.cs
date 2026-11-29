using System.Text.Json;
using System.Text.Json.Serialization;
using Idm.Core.Models;

namespace Idm.Core.Storage;

/// <summary>
/// JSON 文件持久化：每个任务一个 <c>{id}.json</c>，写临时文件再原子替换。
/// 骨架阶段刻意不引入 SQLite —— 零依赖、可读、便于调试。
/// 任务数上千后换成 SQLite（Microsoft.Data.Sqlite）只需替换本类实现。
/// </summary>
public sealed class JsonProgressStore : IProgressStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _directory;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    public JsonProgressStore(string stateDirectory)
    {
        _directory = stateDirectory;
        Directory.CreateDirectory(_directory);
    }

    public async Task SaveAsync(DownloadJob job, CancellationToken ct = default)
    {
        byte[] payload;

        // 在锁内做快照：序列化期间 worker 仍在改 Segment.End / Done，
        // 直接序列化活动对象会抛 "Collection was modified" 或写出撕裂状态。
        lock (job.Segments)
        {
            var snapshot = new DownloadJob
            {
                Id = job.Id,
                Url = job.Url,
                FilePath = job.FilePath,
                TotalBytes = job.TotalBytes,
                SupportsRange = job.SupportsRange,
                ETag = job.ETag,
                LastModified = job.LastModified,
                Status = job.Status,
                ExpectedHash = job.ExpectedHash,
                ActualHash = job.ActualHash,
                HashVerified = job.HashVerified,
                HashError = job.HashError,
                CreatedAt = job.CreatedAt,
                Error = job.Error,
                Segments = job.Segments
                    .Select(s => new Segment { Start = s.Start, End = s.End, Done = s.Done, State = s.State })
                    .ToList()
            };
            payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        }

        var path = PathFor(job.Id);
        var temp = path + ".tmp";

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllBytesAsync(temp, payload, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<DownloadJob?> LoadAsync(string id, CancellationToken ct = default)
    {
        var path = PathFor(id);
        if (!File.Exists(path)) return null;

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer
                .DeserializeAsync<DownloadJob>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            // 状态文件损坏时按「无记录」处理，从头下载，而不是让整个任务失败。
            return null;
        }
    }

    public Task DeleteAsync(string id, CancellationToken ct = default)
    {
        var path = PathFor(id);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    private string PathFor(string id) => Path.Combine(_directory, id + ".json");
}
