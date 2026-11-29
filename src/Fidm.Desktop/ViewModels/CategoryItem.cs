using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Fidm.Desktop.ViewModels;

/// <summary>
/// 左栏的一个分类。Key 与 MainViewModel 里的筛选逻辑一一对应；
/// 只有「站点抓取方案」「队列」暂时没有实现，置灰不可点。
/// </summary>
public sealed class CategoryItem : INotifyPropertyChanged
{
    private int _count;

    public CategoryItem(string key, string title, string glyph, Brush brush, double indent,
        bool selectable = true)
    {
        Key = key;
        Title = title;
        Glyph = glyph;
        Brush = brush;
        IndentMargin = new Thickness(indent, 0, 0, 0);
        IsSelectable = selectable;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }

    public string Title { get; }

    public string Glyph { get; }

    public Brush Brush { get; }

    /// <summary>缩进：一级 8，二级 26。用缩进而不是真的 TreeView，省掉展开/折叠的状态管理。</summary>
    public Thickness IndentMargin { get; }

    public bool IsSelectable { get; }

    public int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText)));
        }
    }

    public string CountText => _count > 0 ? _count.ToString() : string.Empty;
}
