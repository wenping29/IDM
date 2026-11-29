using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Idm.Desktop.Utilities;
using Idm.Desktop.ViewModels;
using Microsoft.Win32;

namespace Idm.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();

    /// <summary>已处理过的剪贴板文本。同一段内容不重复弹框，也避免别的程序反复写剪贴板时刷屏。</summary>
    private readonly HashSet<string> _seenClipboard = new(StringComparer.Ordinal);

    private ClipboardWatcher? _clipboard;
    private bool _promptOpen;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _clipboard = new ClipboardWatcher(this);
        _clipboard.TextCopied += OnClipboardText;

        var message = await _vm.InitializeAsync();

        // 只有恢复失败需要打断用户；正常情况状态栏自己会刷新成「空闲 / 活动 N 个」。
        if (message.StartsWith("载入历史任务失败", StringComparison.Ordinal))
        {
            MessageBox.Show(this, message, "IDM 下载器", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _clipboard?.Dispose();
        _clipboard = null;
        base.OnClosed(e);
    }

    /// <summary>
    /// 剪贴板里出现像文件的链接时弹框确认。过滤规则在 DownloadDetector 里：
    /// 普通网页地址一律不打扰，否则这功能一上线就会被关掉。
    /// </summary>
    private async void OnClipboardText(string text)
    {
        if (!_vm.ClipboardWatchEnabled || _promptOpen || _vm.IsBusy) return;

        // 窗口处于激活状态说明用户就在本程序里操作，多半是复制进来准备粘贴到输入框，
        // 再弹一个框只会抢走焦点、把要粘贴的内容塞进对话框。交给用户自己按回车。
        if (IsActive)
        {
            Lifecycle.Write("clipboard: 窗口处于激活状态，跳过提示");
            return;
        }

        // 上限保护：长期运行不该无限攒哈希。
        if (_seenClipboard.Count > 500) _seenClipboard.Clear();
        if (!_seenClipboard.Add(text)) return;

        var candidates = DownloadDetector.Detect(text)
            .Where(c => !_vm.ContainsUrl(c.Url))
            .ToList();

        if (candidates.Count == 0)
        {
            Lifecycle.Write("clipboard: 文本里没有新的下载候选");
            return;
        }

        Lifecycle.Write($"clipboard: 命中 {candidates.Count} 个候选链接");

        var dialog = new ClipboardPromptWindow(candidates) { Owner = this };

        _promptOpen = true;
        try
        {
            if (dialog.ShowDialog() != true) return;

            var selected = dialog.SelectedUrls;
            if (selected.Count == 0) return;

            var (ok, message) = await _vm.AddUrlsAsync(selected, ReadConnections(), ReadRateLimit());
            if (!ok)
                MessageBox.Show(this, message, "IDM 下载器", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Lifecycle.Write($"clipboard: 提示框流程异常 {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            _promptOpen = false;
        }
    }

    private async void OnAddClick(object sender, RoutedEventArgs e) => await AddCurrentUrlAsync();

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _vm.UrlInput = string.Empty;
        UrlBox.Focus();
    }

    /// <summary>
    /// 输入框是多行的：回车提交，Shift+Enter 换行。
    /// 交给人手维护换行的话，批量粘贴后想补一条就得去按 Shift，容易忘。
    /// </summary>
    private void OnUrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;

        e.Handled = true;
        _ = AddCurrentUrlAsync();
    }

    private async Task AddCurrentUrlAsync()
    {
        var (ok, message) = await _vm.AddAsync(ReadConnections(), ReadRateLimit());

        if (ok)
        {
            UrlBox.Focus();
            return;
        }

        MessageBox.Show(this, message, "IDM 下载器", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择保存目录",
            InitialDirectory = Directory.Exists(_vm.SaveDirectory) ? _vm.SaveDirectory : string.Empty
        };

        if (dialog.ShowDialog(this) == true) _vm.SaveDirectory = dialog.FolderName;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) _vm.Cancel(item.Id);
    }

    private async void OnResumeClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;

        var error = await _vm.ResumeAsync(item.Id);
        if (error is not null)
            MessageBox.Show(this, error, "IDM 下载器", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;

        if (!File.Exists(item.FilePath))
        {
            MessageBox.Show(this, $"文件已不在原位置：\n{item.FilePath}", "IDM 下载器",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"")
        {
            UseShellExecute = true
        });
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.UnicodeText)
                     || e.Data.GetDataPresent(DataFormats.Text)
                     || LinkFiles(e.Data).Any()
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var incoming = new List<string>();

        if (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
        {
            var text = e.Data.GetData(DataFormats.UnicodeText) as string
                       ?? e.Data.GetData(DataFormats.Text) as string;

            // 浏览器里多选链接拖过来是「标题 + 一堆 URL」，不再只取最后一条。
            incoming.AddRange(UrlBatch.Parse(text));
        }

        foreach (var file in LinkFiles(e.Data))
        {
            try
            {
                incoming.AddRange(UrlBatch.Parse(File.ReadAllText(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 单个文件读不了不该让整次拖拽失效。
            }
        }

        if (incoming.Count == 0) return;

        // 与输入框里已有的内容合并，去重由解析层负责。
        var merged = UrlBatch.Parse(string.Join('\n', new[] { _vm.UrlInput }.Concat(incoming)));

        _vm.UrlInput = string.Join(Environment.NewLine, merged);
        UrlBox.Focus();
        UrlBox.CaretIndex = UrlBox.Text.Length;
    }

    /// <summary>拖进来的文本类清单文件（一行一个链接）。</summary>
    private static IEnumerable<string> LinkFiles(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop)) yield break;
        if (data.GetData(DataFormats.FileDrop) is not string[] files) yield break;

        foreach (var file in files)
        {
            var extension = Path.GetExtension(file);
            if (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".list", StringComparison.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;

        _closing = true;
        e.Cancel = true;

        // 关闭前给在途任务留时间落盘并转成 Paused，否则下次启动会从头下。
        IsEnabled = false;
        Cursor = Cursors.Wait;
        Lifecycle.Write("closing: begin");

        var shutdown = _vm.DisposeAsync().AsTask();

        // 兜底：引擎在磁盘 IO 上卡住时不能把窗口锁死，超时就先关，让进程退出带走剩余收尾。
        if (await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(8))) != shutdown)
        {
            Lifecycle.Write("closing: dispose 超过 8 秒，直接关窗");
        }
        else
        {
            try
            {
                await shutdown;
                Lifecycle.Write("closing: dispose 完成");
            }
            catch (Exception ex)
            {
                Lifecycle.Write($"closing: dispose 抛异常 {ex.GetType().Name} {ex.Message}");
                LogShutdownError(ex);
            }
        }

        // 不能在这里直接 Close()：WPF 正处在关闭周期里，会抛
        // 「在窗口关闭期间，无法调用 Close」。dispose 若全程同步完成，
        // await 之后的代码还会跑在 Closing 的调用栈上，必踩。
        // 排到消息队列末尾，等本轮关闭流程退回消息循环后再真正关闭。
        Lifecycle.Write("closing: 排队 Close");
        _ = Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Normal);
    }

    private static void LogShutdownError(Exception ex)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "idm-desktop-shutdown.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // 日志写不进去也不能影响退出。
        }
    }

    private int ReadConnections() =>
        ConnBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out var value)
            ? value
            : 8;

    private long ReadRateLimit() =>
        int.TryParse(LimitBox.Text.Trim(), out var kilobytesPerSecond) && kilobytesPerSecond > 0
            ? kilobytesPerSecond * 1024L
            : 0;

    private static JobItemViewModel? ItemOf(object sender) =>
        (sender as FrameworkElement)?.DataContext as JobItemViewModel;
}
