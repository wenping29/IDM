using System.Text.Json;
using System.Text.Json.Serialization;
using Fidm.Core.Models;

namespace Fidm.Core.Storage;

/// <summary>
/// JSON 文件持久化：每个任务一个 <c>{id}.json</c>，写临时文件再原子替换。
/// 零依赖、可读、便于调试，适合排查单任务状态；任务上千后请用
/// <see cref="SqliteProgressStore"/>（启动扫描与整份重写的成本都是线性的）。
/// 默认后端已是 SQLite，本类保留用于 <c>--store json</c> 与迁移读取。
/// </summary>
public sealed class JsonProgressStore : IProgressStore
{
    /// <summary>与 <see cref="SqliteProgressStore"/> 共用：迁移时要按同一套枚举/忽略规则反序列化。</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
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

    /// <summary>
    /// 扫描状态目录。单个文件损坏只跳过该任务，不影响整体恢复；
    /// 半成品 <c>.json.tmp</c>（写到一半进程被杀）不匹配 <c>*.json</c>，天然被排除。
    /// </summary>
    public async Task<IReadOnlyList<DownloadJob>> LoadAllAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory)) return Array.Empty<DownloadJob>();

        var jobs = new List<DownloadJob>();

        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await using var stream = File.OpenRead(path);
                var job = await JsonSerializer
                    .DeserializeAsync<DownloadJob>(stream, JsonOptions, ct)
                    .ConfigureAwait(false);

                if (job is null || string.IsNullOrEmpty(job.Id) || string.IsNullOrEmpty(job.Url)) continue;
                if (!string.Equals(Path.GetFileNameWithoutExtension(path), job.Id, StringComparison.OrdinalIgnoreCase))
                    continue;

                jobs.Add(job);
            }
            catch (JsonException)
            {
                // 损坏的快照：跳过，下次提交该 URL 会重新规划和写入。
            }
            catch (IOException)
            {
                // 文件被占用/正在替换：本轮跳过，不影响其它任务。
            }
        }

        return jobs.OrderBy(j => j.CreatedAt).ToList();
    }

    private string PathFor(string id) => Path.Combine(_directory, id + ".json");
}
