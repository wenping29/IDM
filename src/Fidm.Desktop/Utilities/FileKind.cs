using System.IO;
using System.Windows.Media;

namespace Fidm.Desktop.Utilities;

/// <summary>
/// 文件类型归类。分类栏的筛选和行首图标都从这里取，避免两处规则走偏。
/// 图标用 Segoe MDL2 Assets 的字符，机器上自带，不需要带图片资源。
/// </summary>
internal static class FileKind
{
    public const string Archive = "archive";
    public const string Document = "doc";
    public const string Music = "music";
    public const string Program = "program";
    public const string Video = "video";
    public const string Other = "other";

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".zst", ".cab"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv",
        ".md", ".rtf", ".odt", ".ods", ".epub"
    };

    private static readonly HashSet<string> MusicExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".aac", ".m4a", ".ogg", ".wma", ".ape"
    };

    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".apk", ".dmg", ".pkg", ".deb", ".rpm", ".appx", ".msix", ".iso", ".bin"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".ts", ".m4v", ".mpg", ".mpeg"
    };

    private static readonly Brush ArchiveBrush = Make("#C98A00");
    private static readonly Brush DocumentBrush = Make("#3B7DD8");
    private static readonly Brush MusicBrush = Make("#8B5CF6");
    private static readonly Brush ProgramBrush = Make("#2E8B3D");
    private static readonly Brush VideoBrush = Make("#D9534F");
    private static readonly Brush OtherBrush = Make("#8A919E");

    public static string CategoryOf(string path)
    {
        if (string.IsNullOrEmpty(path)) return Other;

        var extension = Path.GetExtension(path);
        if (extension.Length == 0) return Other;

        if (ArchiveExtensions.Contains(extension)) return Archive;
        if (DocumentExtensions.Contains(extension)) return Document;
        if (MusicExtensions.Contains(extension)) return Music;
        if (ProgramExtensions.Contains(extension)) return Program;
        if (VideoExtensions.Contains(extension)) return Video;
        return Other;
    }

    public static (string Glyph, Brush Brush) IconOf(string category) => category switch
    {
        Archive => ("\uE8B7", ArchiveBrush),
        Document => ("\uE8A5", DocumentBrush),
        Music => ("\uE8D6", MusicBrush),
        Program => ("\uE756", ProgramBrush),
        Video => ("\uE714", VideoBrush),
        _ => ("\uE7C3", OtherBrush)
    };

    private static Brush Make(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
