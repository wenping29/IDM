using System.Security.Cryptography;
using System.Text;

namespace Fidm.Core.Engine;

public static class JobIdentity
{
    /// <summary>
    /// 由 URL + 目标路径生成稳定 Id（SHA256 前 16 位十六进制）。
    /// 用稳定 Id 而非随机 Guid，同一任务重复提交才能命中续传记录。
    /// </summary>
    public static string From(string url, string filePath)
    {
        var raw = $"{url.Trim()}\n{Path.GetFullPath(filePath).ToLowerInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
