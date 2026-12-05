using System.Windows;
using System.Windows.Media;
using CleanerEngine;

namespace CleanerApp;

/// <summary>
/// 树查看/文件榜单的内置图标映射：全部取 App 资源里的共享 DrawingImage（Icons.xaml），
/// 按节点类型与扩展名大类选图——不调系统图标接口，几十万项也零额外开销。
/// </summary>
public static class NodeIcons
{
    private static readonly Dictionary<string, ImageSource> Cache = new();

    private static ImageSource Get(string key)
    {
        if (!Cache.TryGetValue(key, out var src))
        {
            src = (ImageSource)Application.Current.Resources[key];
            Cache[key] = src;
        }
        return src;
    }

    /// <summary>品牌标记（矢量版，应用内展示用；exe 的 ICO 不动）。</summary>
    public static ImageSource Brand => Get("IconBrand");
    public static ImageSource Chat => Get("IconChat");
    public static ImageSource Music => Get("IconMusic");
    public static ImageSource Drive => Get("IconDrive");
    public static ImageSource Folder => Get("IconFolder");
    public static ImageSource FolderSystem => Get("IconFolderSystem");
    public static ImageSource FolderHidden => Get("IconFolderHidden");

    public static ImageSource ForDir(DirNode node)
    {
        if (node.Parent == null) return Drive;
        if (node.Attributes.Contains('S')) return FolderSystem;
        if (node.Attributes.Contains('H')) return FolderHidden;
        return Folder;
    }

    public static ImageSource ForFile(string extension) => extension.ToLowerInvariant() switch
    {
        ".exe" or ".dll" or ".sys" or ".msi" or ".com" or ".scr" or ".bat" or ".cmd" or ".ps1" => Get("IconFileApp"),
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" or ".tif" or ".tiff" or ".heic" => Get("IconFileImage"),
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".m4v" or ".ts" => Get("IconFileVideo"),
        ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a" or ".wma" or ".ape" => Get("IconFileAudio"),
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".iso" or ".img" or ".cab" => Get("IconFileArchive"),
        ".txt" or ".md" or ".log" or ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".rtf" or ".csv" or ".json" or ".xml" => Get("IconFileDoc"),
        _ => Get("IconFileOther")
    };
}
