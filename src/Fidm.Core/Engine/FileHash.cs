using System.Buffers;
using System.Security.Cryptography;

namespace Fidm.Core.Engine;

public static class FileHash
{
    /// <summary>
    /// 顺序读取整个文件计算哈希。
    ///
    /// 为什么必须等下载完成后单独算：分段是乱序并行写入的，
    /// 边下边喂 IncrementalHash 会得到错序的摘要。顺序读 1MB 块，
    /// SHA256 单线程约 500MB/s，对 10GB 文件约 20 秒，属于可接受成本。
    /// </summary>
    public static async Task<string> ComputeAsync(
        string path,
        HashAlgorithmName algorithm,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1 << 20,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var hasher = IncrementalHash.CreateHash(algorithm);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);

        try
        {
            var total = stream.Length;
            long processed = 0;
            int read;

            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                processed += read;
                if (total > 0) progress?.Report((double)processed / total);
            }

            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
