using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 剪贴板监听。用 AddClipboardFormatListener 收 WM_CLIPBOARDUPDATE，
/// 而不是定时轮询：轮询既要 constantly 抢剪贴板锁（大段复制时会把系统卡住），
/// 又会在用户没复制东西时做无用功。
/// </summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private string? _lastText;
    private bool _disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    /// <summary>剪贴板文本发生变化。回调在 UI 线程执行。</summary>
    public event Action<string>? TextCopied;

    public ClipboardWatcher(Window window)
    {
        _hwnd = new WindowInteropHelper(window).EnsureHandle();

        if (!AddClipboardFormatListener(_hwnd))
            Lifecycle.Write($"clipboard: AddClipboardFormatListener 失败 err={Marshal.GetLastWin32Error()}");

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(Hook);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_CLIPBOARDUPDATE || _disposed) return IntPtr.Zero;

        var text = ReadText();
        if (string.IsNullOrWhiteSpace(text)) return IntPtr.Zero;

        // 同一段文本重复触发（例如别的程序反复 SetClipboard）不再提示。
        if (string.Equals(text, _lastText, StringComparison.Ordinal)) return IntPtr.Zero;
        _lastText = text;

        try
        {
            TextCopied?.Invoke(text);
        }
        catch (Exception ex)
        {
            Lifecycle.Write($"clipboard: 处理剪贴板失败 {ex.GetType().Name} {ex.Message}");
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 剪贴板经常被别的进程短暂占用，直接读会抛 COMException。
    /// 重试几次比丢事件划算：丢了这次，用户不会再复制一遍。
    /// </summary>
    private static string? ReadText(int attempts = 3)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                return Clipboard.ContainsText() ? Clipboard.GetText() : null;
            }
            catch (COMException)
            {
                Thread.Sleep(40);
            }
            catch (ExternalException)
            {
                Thread.Sleep(40);
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _source?.RemoveHook(Hook);
        RemoveClipboardFormatListener(_hwnd);
        TextCopied = null;
    }
}
