using System.IO;
using System.Windows;
using System.Windows.Input;
using Fidm.Desktop.ViewModels;
using Microsoft.Win32;

namespace Fidm.Desktop;

/// <summary>
/// 新建任务对话框。批量能力全部保留：多行粘贴、回车提交、Shift+Enter 换行。
/// 提交逻辑仍走 MainViewModel.AddAsync，所以重名去重、跳过已存在链接的规则与别处一致。
/// </summary>
public partial class NewTaskWindow : Window
{
    private readonly MainViewModel _vm;

    public NewTaskWindow(MainViewModel vm)
    {
        InitializeComponent();

        _vm = vm;
        DataContext = vm;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LimitBox.Text = _vm.RateLimitKb > 0 ? _vm.RateLimitKb.ToString() : string.Empty;

        UrlBox.Focus();
        UrlBox.CaretIndex = UrlBox.Text.Length;
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e) => await SubmitAsync();

    /// <summary>回车提交；Shift+Enter 留给换行。</summary>
    private void OnUrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;

        e.Handled = true;
        _ = SubmitAsync();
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

    /// <summary>
    /// 选本地种子。只往输入框里追加绝对路径，识别与入队仍走 AddAsync，
    /// 这样「种子 + 磁力 + 普通链接混在一批」的处理规则只有一套。
    /// </summary>
    private void OnPickTorrentClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择种子文件",
            Filter = "种子文件 (*.torrent)|*.torrent|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true) return;

        var appended = string.Join(Environment.NewLine, dialog.FileNames);
        UrlBox.Text = string.IsNullOrWhiteSpace(UrlBox.Text)
            ? appended
            : UrlBox.Text.TrimEnd() + Environment.NewLine + appended;

        UrlBox.CaretIndex = UrlBox.Text.Length;
        UrlBox.Focus();
    }

    private async Task SubmitAsync()
    {
        // 空输入也要走一遍 AddAsync：它给出的提示比这里手写的更准确（区分空输入和没有有效链接）。
        _vm.RateLimitKb = long.TryParse(LimitBox.Text.Trim(), out var kb) && kb > 0 ? kb : 0;

        SubmitButton.IsEnabled = false;
        try
        {
            var (ok, message) = await _vm.AddAsync();
            if (!ok)
            {
                MessageBox.Show(this, message, "FIDM", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            DialogResult = true;
        }
        finally
        {
            SubmitButton.IsEnabled = true;
        }
    }
}
