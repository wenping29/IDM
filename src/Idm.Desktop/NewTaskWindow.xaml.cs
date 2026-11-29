using System.IO;
using System.Windows;
using System.Windows.Input;
using Idm.Desktop.ViewModels;
using Microsoft.Win32;

namespace Idm.Desktop;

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
                MessageBox.Show(this, message, "IDM 下载器", MessageBoxButton.OK, MessageBoxImage.Information);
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
