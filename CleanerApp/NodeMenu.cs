using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CleanerEngine;

namespace CleanerApp;

/// <summary>
/// 文件/目录操作的目标：空间分析的树（目录）、文件榜（文件）、矩形树图（两者）共用。
/// 菜单与快捷键永远作用于「光标下那一行/那一块」，由各视图按命中逻辑构造本对象。
/// </summary>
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

/// <summary>右键菜单的动作回调，由宿主视图实现。</summary>
public interface INodeActions
{
    /// <summary>目录＝在分析页内进入；文件＝系统默认程序打开。</summary>
    void OpenNode(NodeTarget t);
    void RenameNode(NodeTarget t);
    /// <summary>删除：走既有隔离流程（确认→隔离区），完成后宿主就地刷新。</summary>
    void DeleteNode(NodeTarget t);
    bool CanGoUp { get; }
    void GoUp();
}

/// <summary>
/// 通用右键上下文菜单（树查看/文件查看/矩形树图共用）＋重命名对话框＋系统属性。
/// 保护口径：黑名单命中、盘符根、（目录）其下包含黑名单目录——三类一律硬拒绝。
/// </summary>
public static class NodeMenu
{
    public static ContextMenu Build(NodeTarget t, INodeActions actions, bool includeUp = false)
    {
        var menu = new ContextMenu();
        if (includeUp && actions.CanGoUp)
        {
            menu.Items.Add(Item("返回上级", (_, _) => actions.GoUp()));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Item(t.IsDir ? "打开（进入）" : "打开", (_, _) => actions.OpenNode(t)));
        menu.Items.Add(Item("在资源管理器中打开", (_, _) => CleanerService.OpenInExplorer(t.FullPath, selectFile: false)));
        menu.Items.Add(Item("在资源管理器中定位", (_, _) => LocateInExplorer(t.FullPath)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("复制完整路径", (_, _) => TryClipboard(t.FullPath)));
        menu.Items.Add(Item("复制文件名", (_, _) => TryClipboard(t.Name)));
        menu.Items.Add(new Separator());
        var rename = Item("重命名", (_, _) => actions.RenameNode(t));
        rename.InputGestureText = "F2";
        menu.Items.Add(rename);
        var delete = Item("删除（送隔离区）", (_, _) => actions.DeleteNode(t));
        delete.InputGestureText = "Del";
        menu.Items.Add(delete);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("属性", (_, _) => ShowProperties(t)));
        return menu;
    }

    private static MenuItem Item(string header, RoutedEventHandler onClick)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += onClick;
        return mi;
    }

    public static void TryClipboard(string text)
    {
        try { Clipboard.SetText(text); } catch { /* 剪贴板被占用时静默失败，不打断操作 */ }
    }

    /// <summary>在资源管理器中定位：打开父目录并选中目标本身（文件、目录都适用）。</summary>
    public static void LocateInExplorer(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (root != null && PathSafety.Normalize(path).Equals(PathSafety.Normalize(root), StringComparison.OrdinalIgnoreCase))
            {
                CleanerService.OpenInExplorer(path, selectFile: false); // 盘符根没有父级可定位，直接打开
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
            reason = "盘符根目录不能改名或删除";
            return true;
        }
        if (isDir)
        {
            foreach (var pre in PathSafety.BlacklistPrefixes)
            {
                if (PathSafety.IsWithin(pre, path))
                {
                    reason = $"该目录包含受保护的系统目录 {pre}";
                    return true;
                }
            }
        }
        reason = "";
        return false;
    }

    /// <summary>新名称合法性校验（重命名对话框与执行前各过一遍）。</summary>
    public static bool ValidateNewName(string newName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(newName)) { error = "名称不能为空。"; return false; }
        if (newName != newName.Trim()) { error = "名称首尾不能有空格。"; return false; }
        if (newName.EndsWith('.')) { error = "名称不能以点结尾。"; return false; }
        if (newName is "." or "..") { error = "名称不合法。"; return false; }
        var bad = newName.IndexOfAny(Path.GetInvalidFileNameChars());
        if (bad >= 0) { error = $"名称包含非法字符「{newName[bad]}」。"; return false; }
        var stem = newName.Split('.')[0];
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) { error = $"「{stem}」是系统保留名，不能用。"; return false; }
        return true;
    }

    // ---------------- 属性 ----------------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);
    private const uint SHOP_FILEPATH = 0x00000002;

    /// <summary>优先调系统属性对话框；调不起来则回落自绘信息框（模型数据/磁盘信息拼版）。</summary>
    public static void ShowProperties(NodeTarget t)
    {
        try
        {
            var hwnd = Application.Current?.MainWindow != null
                ? new WindowInteropHelper(Application.Current.MainWindow).Handle : IntPtr.Zero;
            if (SHObjectProperties(hwnd, SHOP_FILEPATH, t.FullPath, null)) return;
        }
        catch { /* 落到自绘信息框 */ }
        MessageBox.Show(BuildInfoText(t), $"属性 — {t.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static string BuildInfoText(NodeTarget t)
    {
        var lines = new List<string> { $"路径：{t.FullPath}", $"类型：{(t.IsDir ? "文件夹" : "文件")}" };
        if (t.Dir is { } d)
        {
            lines.Add($"大小：{Format.Bytes(d.TotalSize)}");
            lines.Add($"分配：{Format.Bytes(d.TotalAllocated)}");
            lines.Add($"包含：{d.FileCount} 个文件、{d.DirCount} 个文件夹");
            if (d.LastWriteUtc != DateTime.MinValue) lines.Add($"修改时间：{d.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
            if (!string.IsNullOrEmpty(d.Attributes)) lines.Add($"属性：{d.Attributes}");
        }
        else if (t.File is { } f)
        {
            lines.Add($"大小：{Format.Bytes(f.Size)}");
            lines.Add($"分配：{Format.Bytes(f.Allocated)}");
            if (f.LastWriteUtc != DateTime.MinValue) lines.Add($"修改时间：{f.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        }
        else
        {
            try
            {
                var fi = new FileInfo(t.FullPath);
                if (fi.Exists) { lines.Add($"大小：{Format.Bytes(fi.Length)}"); lines.Add($"修改时间：{fi.LastWriteTime:yyyy-MM-dd HH:mm}"); }
            }
            catch { }
        }
        return string.Join("\n", lines);
    }
}

/// <summary>重命名小对话框：输入新名称，校验不过不关窗、就地提示。</summary>
public sealed class RenameDialog : Window
{
    private readonly TextBox _box;
    private readonly TextBlock _error;
    public string NewName => _box.Text;

    public RenameDialog(string currentName, bool isDir)
    {
        Title = "重命名";
        Width = 430;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = isDir ? "文件夹新名称：" : "文件新名称：", Margin = new Thickness(0, 0, 0, 6) });
        _box = new TextBox { Text = currentName };
        panel.Children.Add(_box);
        _error = new TextBlock { Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "确定", MinWidth = 76 };
        ok.Style = (Style)FindResource("PrimaryButton");
        ok.Click += (_, _) =>
        {
            if (!NodeMenu.ValidateNewName(_box.Text, out var err)) { _error.Text = err; _box.Focus(); return; }
            DialogResult = true;
        };
        var cancel = new Button { Content = "取消", MinWidth = 76, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        cancel.Style = (Style)FindResource("PlainButton");
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        Loaded += (_, _) =>
        {
            _box.Focus();
            // 文件默认只选中主名部分（不含扩展名），改名时不易误伤扩展名；文件夹全选
            int stem = isDir ? currentName.Length : currentName.Length - Path.GetExtension(currentName).Length;
            _box.Select(0, Math.Max(0, stem));
        };
    }
}
