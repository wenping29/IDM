using System.IO;
using System.Windows;
using Fidm.Desktop.ViewModels;
using Microsoft.Win32;

namespace Fidm.Desktop;

/// <summary>
/// 选项。只放运行期能安全改的项：保存目录、连接数、限速、剪贴板监视。
/// 限速是全局令牌桶，所有任务合计共享一个上限；并发任务数在 JobRegistry 构造时固化成
/// SemaphoreSlim，界面上改不了，如实说明而不是给个假开关。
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

    private void OnHalfBandwidthClick(object sender, RoutedEventArgs e) => ApplyBandwidthPercent(0.5);

    private void OnEightyBandwidthClick(object sender, RoutedEventArgs e) => ApplyBandwidthPercent(0.8);

    /// <summary>
    /// 把「带宽 × 百分比」换算成 KB/s 填进限速框，但不直接改 VM：
    /// 用户还能在点确定前手改，两个输入框不会互相打架。
    /// Mbps 按 1024 进制折算（1 Mbps ≈ 128 KB/s），与限速框的单位保持一致。
    /// </summary>
    private void ApplyBandwidthPercent(double percent)
    {
        var text = BandwidthBox.Text.Trim();
        if (!double.TryParse(text, out var mbps) || mbps <= 0)
        {
            BandwidthBox.Focus();
            BandwidthBox.SelectAll();
            return;
        }

        var kb = (long)Math.Round(mbps * 1024 / 8 * percent);
        LimitBox.Text = Math.Max(1, kb).ToString();
    }
}
