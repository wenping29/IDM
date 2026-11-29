using System.Windows;
using Microsoft.Win32;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 运行期换肤：只替换调色板字典，控件样式不用重建 —— Theme.xaml 里的颜色全是
/// DynamicResource，换字典即生效。
/// </summary>
public static class ThemeManager
{
    private const string LightSource =
        "pack://application:,,,/Fidm.Desktop;component/Themes/Palette.Light.xaml";
    private const string DarkSource =
        "pack://application:,,,/Fidm.Desktop;component/Themes/Palette.Dark.xaml";

    public static bool IsDark { get; private set; }

    /// <summary>跟随系统：HKCU 的 AppsUseLightTheme 为 0 表示系统用的是深色。</summary>
    public static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");

            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception)
        {
            // 读不到注册表就按浅色来，不值得为此报错。
            return false;
        }
    }

    public static void Apply(bool dark)
    {
        IsDark = dark;

        var app = Application.Current;
        if (app is null) return;

        var merged = app.Resources.MergedDictionaries;
        var palette = new ResourceDictionary
        {
            Source = new Uri(dark ? DarkSource : LightSource, UriKind.Absolute)
        };

        for (var i = 0; i < merged.Count; i++)
        {
            var source = merged[i].Source?.OriginalString;
            if (source is null || !source.Contains("Palette.", StringComparison.OrdinalIgnoreCase)) continue;

            merged[i] = palette;
            return;
        }

        // 字典还没挂上（App.xaml 里漏了），插到最前面，保证后面的样式能解析到颜色。
        merged.Insert(0, palette);
    }
}
