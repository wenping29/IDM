using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Fidm.Desktop.Utilities;
using Fidm.Desktop.ViewModels;
using Microsoft.Win32;

namespace Fidm.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    /// <summary>已处理过的剪贴板文本。同一段内容不重复弹框，也避免别的程序反复写剪贴板时刷屏。</summary>
    private readonly HashSet<string> _seenClipboard = new(StringComparer.Ordinal);

    private ClipboardWatcher? _clipboard;
    private bool _promptOpen;
    private bool _closing;

    public MainWindow()
        : this(new MainViewModel())
    {
    }

    /// <summary>
    /// 允许注入 ViewModel：离屏渲染截图（验证界面）需要把状态库指到临时目录，
    /// 否则会把用户的真实任务列表重新拉起来跑。
    /// </summary>
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();

        _vm = vm;
        DataContext = vm;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        MenuDark.IsChecked = ThemeManager.IsDark;

        _clipboard = new ClipboardWatcher(this);
        _clipboard.TextCopied += OnClipboardText;

        var message = await _vm.InitializeAsync();

        // 只有恢复失败需要打断用户；正常情况状态栏自己会刷新成「空闲 / 活动 N 个」。
        if (message.StartsWith("载入历史任务失败", StringComparison.Ordinal))
        {
            MessageBox.Show(this, message, "FIDM", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _clipboard?.Dispose();
        _clipboard = null;
        base.OnClosed(e);
    }

    // ===================== 菜单与工具栏 =====================

    private void OnNewTaskClick(object sender, RoutedEventArgs e) => ShowNewTask();

    private void ShowNewTask()
    {
        var dialog = new NewTaskWindow(_vm) { Owner = this };
        dialog.ShowDialog();
    }

    private async void OnStartAllClick(object sender, RoutedEventArgs e) => await _vm.StartAllAsync();

    private void OnStopAllClick(object sender, RoutedEventArgs e) => _vm.StopAll();

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _vm.Refresh();

    private async void OnRefreshPublicIpClick(object sender, MouseButtonEventArgs e) =>
        await _vm.RefreshPublicIpAsync();

    private void OnToggleToolbarClick(object sender, RoutedEventArgs e) =>
        ToolbarHost.Visibility = MenuShowToolbar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e) =>
        SidebarPanel.Visibility = MenuShowSidebar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void OnToggleDarkClick(object sender, RoutedEventArgs e) =>
        ThemeManager.Apply(MenuDark.IsChecked == true);

    private void OnOptionsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OptionsWindow(_vm) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnSchedulerClick(object sender, RoutedEventArgs e) =>
        Info("计划任务与时段限速还没有做。\n\n目前可以在「选项」里设全局限速，抓取用命令行 --delay 控制页间间隔。");

    private void OnGrabClick(object sender, RoutedEventArgs e) =>
        Info("界面版站点抓取还没做，现在用命令行：\n\n" +
             "idm --grab https://example.com/data/ -p \"*.tif\" --depth 2\n\n" +
             "先干跑看命中，确认后加 --download 落盘。");

    private void OnTellFriendClick(object sender, RoutedEventArgs e) =>
        Info("把编译好的 Fidm.Desktop.exe 连同 state.db 所在目录发给对方就能用。\n\n" +
             "对方首次运行会在 %LOCALAPPDATA%\\FidmSb\\state 下自建状态库。");

    private void OnAboutClick(object sender, RoutedEventArgs e) =>
        Info($"FIDM 1.0（Free IDM）\n\n{_vm.StatusLine}\n\n" +
             "分段下载引擎 / 断点续传 / 哈希校验 / 站点抓取\n" +
             "与商业软件 Internet Download Manager 无关。");

    private void OnRegisterClick(object sender, RoutedEventArgs e) =>
        Info("自建工具，开源免费，不需要注册。");

    // ===================== 文件位置 =====================

    private void OnOpenDownloadFolderClick(object sender, RoutedEventArgs e) =>
        OpenFolder(_vm.SaveDirectory);

    private void OnOpenStateFolderClick(object sender, RoutedEventArgs e) =>
        OpenFolder(_vm.StateDirectory);

    private void OnOpenLogFolderClick(object sender, RoutedEventArgs e) =>
        OpenFolder(Path.GetTempPath());

    private void OnImportListClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择链接清单",
            Filter = "链接清单 (*.txt;*.csv;*.list)|*.txt;*.csv;*.list|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            _vm.UrlInput = File.ReadAllText(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Info($"读取清单失败：{ex.Message}");
            return;
        }

        ShowNewTask();
    }

    // ===================== 选中行操作 =====================

    private void OnJobSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _vm.SelectedJob = JobList.SelectedItem as JobItemViewModel;

    private void OnJobDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.SelectedJob is not { } item) return;

        if (item.CanOpen) OpenFile(item);
        else if (item.CanResume) _ = _vm.ResumeAsync(item.Id);
    }

    private async void OnResumeSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems().Where(item => item.CanResume).ToList();
        if (items.Count == 0)
        {
            Info("先选中一个已暂停或失败的任务。");
            return;
        }

        foreach (var item in items) await _vm.ResumeAsync(item.Id);
    }

    private void OnCancelSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems().Where(item => item.CanCancel).ToList();
        if (items.Count == 0)
        {
            Info("先选中一个正在下载或排队中的任务。");
            return;
        }

        foreach (var item in items) _vm.Cancel(item.Id);
    }

    private async void OnRemoveSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) return;

        var active = items.Count(item => item.CanCancel);
        var question = active > 0
            ? $"选中的 {items.Count} 条里有 {active} 条还在下载，这些会跳过。\n\n其余记录将从列表删除（磁盘文件保留），继续？"
            : $"从列表删除这 {items.Count} 条记录？\n\n只删记录，磁盘上的文件保留。";

        if (Confirm(question) != MessageBoxResult.OK) return;

        var removed = await _vm.RemoveAsync(items);
        _vm.Refresh();
        if (removed < items.Count) Info($"已移除 {removed} 条，{items.Count - removed} 条因仍在下载被跳过。");
    }

    private async void OnRemoveFinishedClick(object sender, RoutedEventArgs e)
    {
        var removed = await _vm.RemoveFinishedAsync();
        if (removed == 0) Info("没有已完成或已结束的记录。");
    }

    private async void OnRemoveAllClick(object sender, RoutedEventArgs e)
    {
        var (removed, skipped) = await _vm.RemoveAllAsync();

        if (removed == 0 && skipped == 0)
        {
            Info("列表已经是空的。");
            return;
        }

        if (skipped > 0)
            Info($"已移除 {removed} 条记录；{skipped} 条仍在下载，未删除。");
    }

    private void OnOpenSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedJob is { } item) OpenFile(item);
    }

    private void OnLocateSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedJob is not { } item) return;

        if (!File.Exists(item.FilePath))
        {
            Info($"文件已不在原位置：\n{item.FilePath}");
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"")
        {
            UseShellExecute = true
        });
    }

    // ===================== 剪贴板 =====================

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

            var (ok, message) = await _vm.AddUrlsAsync(selected);
            if (!ok) Info(message);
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

    // ===================== 拖放 =====================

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
        ShowNewTask();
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

    // ===================== 布局细节 =====================

    /// <summary>
    /// 「描述」列吃掉剩余宽度。GridView 的列宽不支持星号，只能在尺寸变化时算一次；
    /// 加阈值判断，避免列宽变化又触发一轮布局形成抖动。
    /// </summary>
    private void OnJobListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double fixedWidths = 300 + 74 + 72 + 76 + 80 + 80;
        var available = JobList.ActualWidth - fixedWidths - 24;
        var width = Math.Max(140, available);

        if (Math.Abs(DescriptionColumn.Width - width) < 4) return;
        DescriptionColumn.Width = width;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.N && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            ShowNewTask();
            return;
        }

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            _vm.Refresh();
        }
    }

    // ===================== 收尾 =====================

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

    // ===================== 小工具 =====================

    private List<JobItemViewModel> SelectedItems() =>
        JobList.SelectedItems.Cast<JobItemViewModel>().ToList();

    private static void OpenFile(JobItemViewModel item)
    {
        if (!File.Exists(item.FilePath))
        {
            MessageBox.Show($"文件已不在原位置：\n{item.FilePath}", "FIDM",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
    }

    private void OpenFolder(string path)
    {
        if (!Directory.Exists(path))
        {
            Info($"目录不存在：\n{path}");
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void Info(string message) =>
        MessageBox.Show(this, message, "FIDM", MessageBoxButton.OK, MessageBoxImage.Information);

    private MessageBoxResult Confirm(string message) =>
        MessageBox.Show(this, message, "FIDM", MessageBoxButton.OKCancel, MessageBoxImage.Question);
}
