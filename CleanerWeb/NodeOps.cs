using System.Diagnostics;
using System.Runtime.InteropServices;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>文件/目录操作目标（树/文件榜/树图共用），由 WPF 版 NodeTarget 平移。</summary>
public sealed class NodeTarget
{
    public required string FullPath { get; init; }
    public required string Name { get; init; }
    public required bool IsDir { get; init; }
    public DirNode? Dir { get; init; }
    public FileNode? File { get; init; }

    public static NodeTarget Of(DirNode n) => new() { FullPath = n.FullPath, Name = n.Name, IsDir = true, Dir = n };
    public static NodeTarget Of(FileNode n) => new() { FullPath = n.FullPath, Name = n.Name, IsDir = false, File = n };
}

/// <summary>
/// 节点写操作保护与系统外壳操作：由 WPF 版 NodeMenu 的静态逻辑平移（菜单构建与对话框归前端）。
/// 保护口径不变：黑名单命中、盘符根、（目录）其下包含黑名单目录——三类一律硬拒绝。
/// </summary>
public static class NodeOps
{
    /// <summary>在资源管理器中定位：打开父目录并选中目标本身（文件、目录都适用）。</summary>
    public static void LocateInExplorer(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (root != null && PathSafety.Normalize(path).Equals(PathSafety.Normalize(root), StringComparison.OrdinalIgnoreCase))
            {
                WebCleanerService.OpenInExplorer(path, selectFile: false); // 盘符根没有父级可定位，直接打开
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// 写操作（重命名/删除）保护校验。命中任一条返回 true 并给出原因：
    /// ①路径本身在黑名单内（PathSafety.IsBlacklisted）；②盘符根目录；
    /// ③目录是黑名单目录的祖先（改/删它会连带受保护的系统目录，如 C:\Windows 之于 System32）。
    /// </summary>
    public static bool IsProtected(string path, bool isDir, out string reason)
    {
        if (PathSafety.IsBlacklisted(path, out reason)) return true;
        var root = Path.GetPathRoot(path);
        if (root != null && PathSafety.Normalize(path).Equals(PathSafety.Normalize(root), StringComparison.OrdinalIgnoreCase))
        {
            reason = Loc.T("盘符根目录不能改名或删除", "A drive root cannot be renamed or deleted");
            return true;
        }
        if (isDir)
        {
            foreach (var pre in PathSafety.BlacklistPrefixes)
            {
                if (PathSafety.IsWithin(pre, path))
                {
                    reason = Loc.T($"该目录包含受保护的系统目录 {pre}", $"This folder contains the protected system folder {pre}");
                    return true;
                }
            }
        }
        reason = "";
        return false;
    }

    /// <summary>新名称合法性校验（前端对话框与执行前各过一遍，口径与 WPF 版逐字一致）。</summary>
    public static bool ValidateNewName(string newName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(newName)) { error = Loc.T("名称不能为空。", "The name cannot be empty."); return false; }
        if (newName != newName.Trim()) { error = Loc.T("名称首尾不能有空格。", "The name cannot start or end with a space."); return false; }
        if (newName.EndsWith('.')) { error = Loc.T("名称不能以点结尾。", "The name cannot end with a dot."); return false; }
        if (newName is "." or "..") { error = Loc.T("名称不合法。", "That name is not valid."); return false; }
        var bad = newName.IndexOfAny(Path.GetInvalidFileNameChars());
        if (bad >= 0) { error = Loc.T($"名称包含非法字符「{newName[bad]}」。", $"The name contains the invalid character '{newName[bad]}'."); return false; }
        var stem = newName.Split('.')[0];
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) { error = Loc.T($"「{stem}」是系统保留名，不能用。", $"'{stem}' is a reserved system name and cannot be used."); return false; }
        return true;
    }

    // ---------------- 属性 ----------------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);
    private const uint SHOP_FILEPATH = 0x00000002;

    /// <summary>调系统属性对话框；成功返回 true，调不起来返回 false（前端改走信息面板）。</summary>
    public static bool TryShowSystemProperties(IntPtr hwnd, string path)
    {
        try { return SHObjectProperties(hwnd, SHOP_FILEPATH, path, null); }
        catch { return false; }
    }

    /// <summary>自绘信息面板文本（模型数据拼版），与 WPF 版 BuildInfoText 逐行一致。</summary>
    public static string BuildInfoText(NodeTarget t)
    {
        var lines = new List<string> { Loc.T($"路径：{t.FullPath}", $"Path: {t.FullPath}"), Loc.T($"类型：{(t.IsDir ? "文件夹" : "文件")}", $"Type: {(t.IsDir ? "Folder" : "File")}") };
        if (t.Dir is { } d)
        {
            lines.Add(Loc.T($"大小：{Format.Bytes(d.TotalSize)}", $"Size: {Format.Bytes(d.TotalSize)}"));
            lines.Add(Loc.T($"分配：{Format.Bytes(d.TotalAllocated)}", $"Allocated: {Format.Bytes(d.TotalAllocated)}"));
            lines.Add(Loc.T($"包含：{d.FileCount} 个文件、{d.DirCount} 个文件夹", $"Contains: {d.FileCount} files, {d.DirCount} folders"));
            if (d.LastWriteUtc != DateTime.MinValue) lines.Add(Loc.T($"修改时间：{d.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}", $"Modified: {d.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}"));
            if (!string.IsNullOrEmpty(d.Attributes)) lines.Add(Loc.T($"属性：{d.Attributes}", $"Attributes: {d.Attributes}"));
        }
        else if (t.File is { } f)
        {
            lines.Add(Loc.T($"大小：{Format.Bytes(f.Size)}", $"Size: {Format.Bytes(f.Size)}"));
            lines.Add(Loc.T($"分配：{Format.Bytes(f.Allocated)}", $"Allocated: {Format.Bytes(f.Allocated)}"));
            if (f.LastWriteUtc != DateTime.MinValue) lines.Add(Loc.T($"修改时间：{f.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}", $"Modified: {f.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}"));
        }
        else
        {
            try
            {
                var fi = new FileInfo(t.FullPath);
                if (fi.Exists) { lines.Add(Loc.T($"大小：{Format.Bytes(fi.Length)}", $"Size: {Format.Bytes(fi.Length)}")); lines.Add(Loc.T($"修改时间：{fi.LastWriteTime:yyyy-MM-dd HH:mm}", $"Modified: {fi.LastWriteTime:yyyy-MM-dd HH:mm}")); }
            }
            catch { }
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 文件图标大类，前端据此选 SVG。
    /// v0.2.3 修正：程序类（二进制/脚本）从 "app" 改判新类 "prog"（程序窗口符号）。
    /// 根因：旧 "app" 符号是 2×2 四格，15px 下笔画糊成放射状——大文件榜里 .exe/.dll/
    /// .sys 满屏都是这个「齿轮脸」，与 v0.2.2 修掉的树表星形符号是同一种误读；
    /// 文件榜自此与树表/卡片共用同一套对位图标口径（"app" 四格只留给应用集合类卡片）。
    /// </summary>
    public static string FileIconKind(string extension) => extension.ToLowerInvariant() switch
    {
        ".exe" or ".dll" or ".sys" or ".msi" or ".com" or ".scr" or ".bat" or ".cmd" or ".ps1" => "prog",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" or ".tif" or ".tiff" or ".heic" => "image",
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".m4v" or ".ts" => "video",
        ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a" or ".wma" or ".ape" => "audio",
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".iso" or ".img" or ".cab" => "archive",
        ".txt" or ".md" or ".log" or ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".rtf" or ".csv" or ".json" or ".xml" => "doc",
        _ => "other"
    };

    /// <summary>
    /// 目录图标大类（v0.2.2 修正）：盘根=drive、隐藏=虚线文件夹、其余一律文件夹。
    /// 旧口径把带 S 属性的目录映射成放射状的「system」齿轮符号——MFT 里一级目录
    /// 普遍带 S，树表整列看起来全是同一个星形符号（用户点名），且目录用齿轮本就不对位；
    /// 系统属性的区别交给「属性」列文字表达，图标只分盘/文件夹/隐藏文件夹三类。
    /// </summary>
    public static string DirIconKind(DirNode node)
    {
        if (node.Parent == null) return "drive";
        if (node.Attributes.Contains('H')) return "hidden";
        return "folder";
    }
}
