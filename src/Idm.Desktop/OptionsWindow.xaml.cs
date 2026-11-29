using System.IO;
using System.Windows;
using Idm.Desktop.ViewModels;
using Microsoft.Win32;

namespace Idm.Desktop;

/// <summary>
/// 选项。只放运行期能安全改的项：保存目录、连接数、限速、剪贴板监视。
/// 并发任务数在 JobRegistry 构造时就固化成 SemaphoreSlim，界面上改不了，如实说明而不是给个假开关。
/// </summary>
public partial class OptionsWindow : Window
{
    private readonly MainViewModel _vm;

    public OptionsWindow(MainViewModel vm)
    {
        InitializeComponent();

        _vm = vm;
        DataContext = vm;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        LimitBox.Text = _vm.RateLimitKb > 0 ? _vm.RateLimitKb.ToString() : string.Empty;

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择默认保存目录",
            InitialDirectory = Directory.Exists(_vm.SaveDirectory) ? _vm.SaveDirectory : string.Empty
        };

        if (dialog.ShowDialog(this) == true) _vm.SaveDirectory = dialog.FolderName;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        _vm.RateLimitKb = long.TryParse(LimitBox.Text.Trim(), out var kb) && kb > 0 ? kb : 0;
        DialogResult = true;
    }
}
