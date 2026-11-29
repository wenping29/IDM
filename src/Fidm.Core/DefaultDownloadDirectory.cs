namespace Fidm.Core;

/// <summary>
/// 默认下载目录：优先落在「非系统盘的最后一块固定硬盘」的根目录下，避免大文件把系统盘吃满。
/// 按盘符倒序取第一个可用盘——系统装在 D 盘时，E/F 仍会被选中；
/// 没有可用盘（单盘机、全部盘空间不足、无写权限）时退回用户目录下的 Downloads。
/// </summary>
public static class DefaultDownloadDirectory
{
    /// <summary>
    /// 在盘根下建的目录名。刻意不叫 Downloads：用户盘根很可能已有同名目录，
    /// 混进去会让「从列表移除任务」与自己的文件难以区分。
    /// </summary>
    public const string FolderName = "FIDM Downloads";

    /// <summary>
    /// 可用门槛，不是容量建议：低于它的盘多半只剩零头，选它反而更快写满。
    /// </summary>
    private const long MinimumFreeSpace = 1L * 1024 * 1024 * 1024;

    // 每个驱动器枚举 + 建目录都是真实 IO，换成 Lazy 保证一个进程只做一次。
    private static readonly Lazy<string> Cached = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>本进程内稳定的默认目录。首次计算后缓存，重启进程才会重新探测。</summary>
    public static string Resolve() => Cached.Value;

    /// <summary>重新探测一次且不写缓存。供诊断、测试与「恢复默认」使用。</summary>
    public static string Probe()
    {
        foreach (var root in CandidateRoots())
        {
            var path = Path.Combine(root, FolderName);
            if (TryCreateDirectory(path)) return path;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>
    /// 按优先级排出候选盘的根目录。已排除：非固定盘（U 盘/光驱/网络盘）、未就绪盘、
    /// 剩余空间不足的盘、系统盘。顺序为盘符倒序，即「最后一块盘」排在前面。
    /// </summary>
    public static IEnumerable<string> CandidateRoots()
    {
        // 非 Windows 上盘符语义不成立，直接交给调用方回退。
        if (!OperatingSystem.IsWindows()) yield break;

        var systemRoot = SystemVolumeRoot();

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        var roots = drives
            .Where(static drive => drive.DriveType == DriveType.Fixed)
            .Where(IsUsable)
            .Select(static drive => drive.RootDirectory.FullName)
            .Where(root => systemRoot is null
                           || !string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static root => root, StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            yield return root;
        }
    }

    private static bool IsUsable(DriveInfo drive)
    {
        try
        {
            // 未就绪的盘访问 AvailableFreeSpace 会抛 IOException，不能只看 IsReady。
            return drive.IsReady && drive.AvailableFreeSpace >= MinimumFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>系统盘根目录（如 <c>C:\</c>）。取 Windows 目录所在卷，而不是硬编码 C:。</summary>
    private static string? SystemVolumeRoot()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(windows)) return null;

        var root = Path.GetPathRoot(windows);
        return string.IsNullOrEmpty(root) ? null : root;
    }

    private static bool TryCreateDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 权限受限（企业策略、盘根 ACL 改过）或路径过长，换下一个盘。
            return false;
        }
    }
}
