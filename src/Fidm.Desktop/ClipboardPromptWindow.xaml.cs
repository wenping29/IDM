using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using Fidm.Desktop.Utilities;

namespace Fidm.Desktop;

/// <summary>
/// 剪贴板命中下载内容时的确认框。列出识别到的链接，默认全选，
/// 用户点「下载选中」才真正入队；「忽略」只是这一次不再打扰。
/// </summary>
public partial class ClipboardPromptWindow : Window
{
    private readonly ObservableCollection<Row> _rows;

    public ClipboardPromptWindow(IReadOnlyList<DownloadCandidate> candidates)
    {
        InitializeComponent();

        _rows = new ObservableCollection<Row>(candidates.Select(c => new Row(c)));
        CandidateList.ItemsSource = _rows;

        SummaryText.Text = candidates.Count == 1
            ? $"剪贴板里的链接看起来是文件：{candidates[0].Host}"
            : $"剪贴板里有 {candidates.Count} 个链接看起来是文件，勾选后加入下载队列。";
    }

    /// <summary>用户勾选并确认的地址。</summary>
    public IReadOnlyList<string> SelectedUrls =>
        _rows.Where(r => r.IsChecked).Select(r => r.Url).ToList();

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.IsChecked = true;
    }

    private void OnSelectNoneClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.IsChecked = false;
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (!_rows.Any(r => r.IsChecked))
        {
            SummaryText.Text = "没有勾选任何链接。";
            return;
        }

        DialogResult = true;
    }

    private void OnIgnoreClick(object sender, RoutedEventArgs e) => DialogResult = false;

    public sealed class Row : INotifyPropertyChanged
    {
        private bool _isChecked = true;

        public Row(DownloadCandidate candidate)
        {
            DisplayName = candidate.DisplayName;
            Url = candidate.Url;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string DisplayName { get; }

        public string Url { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }
    }
}
