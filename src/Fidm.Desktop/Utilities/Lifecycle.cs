using System.IO;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 启动与退出流程的落点日志。关窗卡死这类问题在无头环境里没法截图排查，
/// 只能靠时间戳看出到底停在哪个 await 上。
/// </summary>
public static class Lifecycle
{
    private static readonly object Gate = new();

    public static string LogPath { get; } =
        Path.Combine(Path.GetTempPath(), "idm-desktop-lifecycle.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch (IOException)
            {
                // 日志本身写不进去不能影响退出流程。
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
