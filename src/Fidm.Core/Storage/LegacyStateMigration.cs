namespace Fidm.Core.Storage;

/// <summary>
/// 一次性把改名前的状态库（<c>%LOCALAPPDATA%\IdmSb\state</c>）搬到
/// <c>%LOCALAPPDATA%\FidmSb\state</c>，避免版本升级后所有续传记录凭空消失。
///
/// 只在「新目录不存在或为空」时执行，用复制而不是移动：源库留着，
/// 万一迁移逻辑本身有问题还能回退。失败一律吞掉——丢断点比启动失败可接受。
/// </summary>
public static class LegacyStateMigration
{
    private const string LegacyFolder = "IdmSb";
    private const string CurrentFolder = "FidmSb";

    private static readonly object Gate = new();
    private static bool _done;

    /// <summary>迁移成功返回 true；无旧库、已有新库或自定义目录都返回 false。</summary>
    public static bool TryMigrate(string stateDirectory)
    {
        lock (Gate)
        {
            if (_done) return false;
            _done = true;
        }

        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var current = Path.Combine(local, CurrentFolder, "state");

            // 用户用 --state-dir 指了别处，别把默认库塞进去。
            if (!SamePath(stateDirectory, current)) return false;
            if (Directory.Exists(current) && Directory.GetFileSystemEntries(current).Length > 0) return false;

            var legacy = Path.Combine(local, LegacyFolder, "state");
            if (!Directory.Exists(legacy)) return false;

            CopyDirectory(legacy, current);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);

        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
