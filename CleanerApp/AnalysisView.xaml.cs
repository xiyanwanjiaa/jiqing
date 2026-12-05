using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;
using CleanerEngine;
using Microsoft.Win32;

namespace CleanerApp;

public sealed class FileRow
{
    public required FileNode Node { get; init; }
    public ImageSource Icon => NodeIcons.ForFile(Node.Extension);
    public string SizeText => Format.Bytes(Node.Size);
    public string AllocText => Format.Bytes(Node.Allocated);
    public string FullPath => Node.FullPath;
    public string TimeText => Node.LastWriteUtc == DateTime.MinValue ? "" : Node.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    // 表头排序按原始数值走（SortMemberPath），不按格式化字符串排
    public long SizeVal => Node.Size;
    public long AllocVal => Node.Allocated;
    public DateTime TimeVal => Node.LastWriteUtc;
    public string PathVal => Node.FullPath;
}

/// <summary>
/// 扩展名配色的视图层重映射：引擎给的原始色板（SpaceAnalyzer.Palette）过于艳丽，
/// 这里按统计顺序（大小降序）套一层与产品色板同气质的和谐色系，扩展名统计色块与
/// Treemap 共用同一份映射，保证两处同色。引擎本身不改。
/// </summary>
public static class ExtPalette
{
    private static readonly string[] Colors =
    {
        "#00A8A8", "#5B8DEF", "#9B7EDE", "#E56B9F", "#EF8354", "#E9B949", "#7FB069", "#4ECDC4",
        "#6C8EBF", "#D95D8F", "#A3B18A", "#2A9D8F", "#7F6FD3", "#C96F4A", "#5DA9C4", "#B56576",
        "#84A98C", "#E4A33C", "#778DA9", "#A9A9A9"
    };
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);

    public static void Reset(IReadOnlyList<ExtensionStat> stats)
    {
        Map.Clear();
        for (int i = 0; i < stats.Count; i++) Map[stats[i].Extension] = Colors[i % Colors.Length];
    }

    public static string For(string extension, string fallback)
        => Map.TryGetValue(extension, out var c) ? c : fallback;
}

public sealed class ExtRow
{
    public required ExtensionStat Stat { get; init; }
    public Brush Brush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(ExtPalette.For(Stat.Extension, Stat.ColorHex)));
    public string Extension => string.IsNullOrEmpty(Stat.Extension) ? "(无)" : Stat.Extension;
    public string TypeName => Stat.TypeName;
    public string PercentText => $"{Stat.Percent:F1}";
    public string SizeText => Format.Bytes(Stat.Size);
    public string CountText => Stat.FileCount.ToString();
}

public partial class AnalysisView : UserControl, INodeActions
{
    private CancellationTokenSource? _cts;
    private AnalysisResult? _result;
    private DirNode? _driveRoot;
    private DirNode? _current;
    private Dictionary<string, string> _extColors = new(StringComparer.OrdinalIgnoreCase);
    private List<Treemap.Item> _treemapItems = new();
    private string _drive = "";

    // 树排序状态（层级内排序）：默认大小降序，与旧行为一致
    private enum TreeSortKey { Name, Percent, Size, Alloc, Count, Time }
    private TreeSortKey _treeSort = TreeSortKey.Size;
    private bool _treeSortDesc = true;

    // 三视图联动选中状态
    private string? _selectedPath;
    private bool _syncingSelection;
    private bool _rebuildingTree;
    private readonly Dictionary<DirNode, string> _dominantCache = new();

    // InitializeComponent 期间 XAML 给控件赋初始值（如 BigOnlyBox 的 IsChecked="True"）会同步触发
    // 事件处理，而此时文档顺序靠后的控件（ExtGrid/FileGrid 等）尚未生成、字段仍为 null。
    // 此标志为真期间所有事件处理一律不执行业务逻辑，从根上断掉这条初始化顺序地雷。
    private bool _initializing = true;

    public AnalysisView()
    {
        InitializeComponent();
        _initializing = false;
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady) continue;
            DriveBox.Items.Add(d.Name);
        }
        var sys = System.IO.Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        DriveBox.SelectedItem = DriveBox.Items.Contains(sys) ? sys : (DriveBox.Items.Count > 0 ? DriveBox.Items[0] : null);
        UpdateHeaderArrows();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (DriveBox.SelectedItem is not string drive) { MessageBox.Show("先选一个盘符。"); return; }
        _drive = drive;
        ScanBtn.IsEnabled = false;
        CancelBtn.Visibility = Visibility.Visible;
        RouteText.Text = "扫描中……";
        _cts = new CancellationTokenSource();
        try
        {
            var outcome = await CleanerService.AnalyzeAsync(drive, _cts.Token);
            _result = outcome.Result;
            _driveRoot = _result.Root;
            _current = _driveRoot;
            _dominantCache.Clear();
            _selectedPath = null;
            ExtPalette.Reset(_result.Extensions);
            _extColors = _result.Extensions.ToDictionary(
                s => s.Extension, s => ExtPalette.For(s.Extension, s.ColorHex), StringComparer.OrdinalIgnoreCase);
            UpdateTotalsText();
            RouteText.Text = $"{outcome.RouteNote} · 耗时 {_result.Elapsed.TotalSeconds:F2} 秒";
            ExtGrid.ItemsSource = _result.Extensions.Select(s => new ExtRow { Stat = s }).ToList();
            RefreshFileGrid(null);
            SetCurrent(_driveRoot);
        }
        catch (OperationCanceledException) { RouteText.Text = "已取消"; }
        catch (Exception ex) { RouteText.Text = $"扫描失败：{ex.Message}"; }
        finally { ScanBtn.IsEnabled = true; CancelBtn.Visibility = Visibility.Collapsed; }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void UpdateTotalsText()
    {
        if (_drive.Length == 0) return;
        try
        {
            var di = new DriveInfo(_drive);
            TotalsText.Text = $"{_drive} 总量 {Format.Bytes(di.TotalSize)} · 已用 {Format.Bytes(di.TotalSize - di.AvailableFreeSpace)} · 可用 {Format.Bytes(di.AvailableFreeSpace)}";
        }
        catch { }
    }

    // ---------------- 树查看 ----------------

    private void SetCurrent(DirNode node)
    {
        _current = node;
        CrumbText.Text = node.FullPath;
        MapCrumb.Text = node.FullPath;
        RenderTree(expanded: null, selectPath: node.FullPath);
        RenderTreemap();
    }

    /// <summary>重建树（根 = _current）。expanded/selectPath 用于排序切换与模型变更后保留现场。</summary>
    private void RenderTree(HashSet<DirNode>? expanded, string? selectPath)
    {
        if (_current == null) return;
        _rebuildingTree = true;
        try
        {
            FolderTree.Items.Clear();
            var rootItem = CreateTreeItem(_current, isRoot: true);
            FolderTree.Items.Add(rootItem);
            rootItem.IsExpanded = true;
            Materialize(rootItem, _current);
            if (expanded != null) RestoreExpanded(rootItem, expanded);
            if (selectPath != null) SelectTreeItem(selectPath, scroll: false);
            else rootItem.IsSelected = true;
        }
        finally { _rebuildingTree = false; }
    }

    private void RebuildTreePreserving()
    {
        if (_current == null) return;
        var expanded = new HashSet<DirNode>();
        CollectExpanded(FolderTree.Items, expanded);
        var sel = SelectedTreeNode?.FullPath ?? _selectedPath;
        RenderTree(expanded, sel);
        RenderTreemap();
    }

    private static void CollectExpanded(ItemCollection items, HashSet<DirNode> set)
    {
        foreach (var obj in items)
        {
            if (obj is TreeViewItem it && it.Tag is DirNode n && it.IsExpanded)
            {
                set.Add(n);
                CollectExpanded(it.Items, set);
            }
        }
    }

    private void RestoreExpanded(TreeViewItem item, HashSet<DirNode> set)
    {
        foreach (var obj in item.Items)
        {
            if (obj is TreeViewItem child && child.Tag is DirNode cn && set.Contains(cn))
            {
                child.IsExpanded = true; // 触发 Expanded → Materialize
                Materialize(child, cn);
                RestoreExpanded(child, set);
            }
        }
    }

    private TreeViewItem CreateTreeItem(DirNode node, bool isRoot = false)
    {
        var item = new TreeViewItem { Tag = node, Header = BuildHeader(node, isRoot) };
        if (node.Children.Count > 0) item.Items.Add(new TreeViewItem { Header = "…" });
        return item;
    }

    private static readonly FontFamily NumFont = new("Consolas, Microsoft YaHei UI");

    private static Grid BuildHeader(DirNode node, bool isRoot = false)
    {
        // 列宽与表头 XAML 严格一致；总宽 890，加上展开箭头区由外层滚动区 MinWidth 兜底——列永不压缩、数字永不粘连
        var grid = new Grid();
        int[] widths = { 270, 110, 105, 105, 120, 135, 45 };
        foreach (var w in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        void Add(UIElement el, int col) { Grid.SetColumn(el, col); grid.Children.Add(el); }
        var namePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        namePanel.Children.Add(new Image { Source = NodeIcons.ForDir(node), Width = 17, Height = 17, Margin = new Thickness(0, 0, 6, 0) });
        namePanel.Children.Add(new TextBlock { Text = node.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        Add(namePanel, 0);
        // 根行（当前下钻点）占其所在目录的 100%；子行是占父级百分比
        double pct = isRoot ? 100.0 : node.PercentOfParent;
        var pctGrid = new Grid { Margin = new Thickness(2, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        pctGrid.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = pct, Height = 12, VerticalAlignment = VerticalAlignment.Center });
        pctGrid.Children.Add(new TextBlock { Text = $"{pct:F1}%", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        Add(pctGrid, 1);
        Add(new TextBlock { Text = Format.Bytes(node.TotalSize), FontFamily = NumFont, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, 2);
        Add(new TextBlock { Text = Format.Bytes(node.TotalAllocated), FontFamily = NumFont, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, 3);
        Add(new TextBlock { Text = $"{node.FileCount} / {node.DirCount}", FontFamily = NumFont, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, 4);
        Add(new TextBlock { Text = node.LastWriteUtc == DateTime.MinValue ? "" : node.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), FontFamily = NumFont, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, 5);
        Add(new TextBlock { Text = node.Attributes, VerticalAlignment = VerticalAlignment.Center }, 6);
        return grid;
    }

    private void Materialize(TreeViewItem item, DirNode node)
    {
        if (item.Items.Count == 1 && item.Items[0] is TreeViewItem ph && ph.Tag == null)
        {
            item.Items.Clear();
            foreach (var child in SortDirs(node.Children))
                item.Items.Add(CreateTreeItem(child));
        }
    }

    private void FolderTree_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem item && item.Tag is DirNode node)
            Materialize(item, node);
    }

    private DirNode? SelectedTreeNode => (FolderTree.SelectedItem as TreeViewItem)?.Tag as DirNode;

    // ---------------- 树排序（表头点击，层级内生效） ----------------

    private IEnumerable<DirNode> SortDirs(IEnumerable<DirNode> dirs)
    {
        return (_treeSort, _treeSortDesc) switch
        {
            (TreeSortKey.Name, false) => dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            (TreeSortKey.Name, true) => dirs.OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase),
            (TreeSortKey.Percent, false) => dirs.OrderBy(d => d.PercentOfParent),
            (TreeSortKey.Percent, true) => dirs.OrderByDescending(d => d.PercentOfParent),
            (TreeSortKey.Size, false) => dirs.OrderBy(d => d.TotalSize),
            (TreeSortKey.Size, true) => dirs.OrderByDescending(d => d.TotalSize),
            (TreeSortKey.Alloc, false) => dirs.OrderBy(d => d.TotalAllocated),
            (TreeSortKey.Alloc, true) => dirs.OrderByDescending(d => d.TotalAllocated),
            (TreeSortKey.Count, false) => dirs.OrderBy(d => d.FileCount + d.DirCount),
            (TreeSortKey.Count, true) => dirs.OrderByDescending(d => d.FileCount + d.DirCount),
            (TreeSortKey.Time, false) => dirs.OrderBy(d => d.LastWriteUtc),
            _ => dirs.OrderByDescending(d => d.LastWriteUtc),
        };
    }

    private void TreeHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if (_result == null) return;
        if (sender is not Border b || b.Tag is not string tag) return;
        if (!Enum.TryParse<TreeSortKey>(tag, out var key)) return;
        if (key == _treeSort) _treeSortDesc = !_treeSortDesc;
        else { _treeSort = key; _treeSortDesc = key != TreeSortKey.Name; }
        UpdateHeaderArrows();
        RebuildTreePreserving();
    }

    private void UpdateHeaderArrows()
    {
        string Arrow(TreeSortKey k) => _treeSort == k ? (_treeSortDesc ? " ▼" : " ▲") : "";
        HdrName.Text = "文件夹" + Arrow(TreeSortKey.Name);
        HdrPercent.Text = "父级百分比" + Arrow(TreeSortKey.Percent);
        HdrSize.Text = "大小" + Arrow(TreeSortKey.Size);
        HdrAlloc.Text = "分配" + Arrow(TreeSortKey.Alloc);
        HdrCount.Text = "项目（文件/文件夹）" + Arrow(TreeSortKey.Count);
        HdrTime.Text = "修改时间" + Arrow(TreeSortKey.Time);
    }

    // ---------------- 树：命中、双击、右键、键盘 ----------------

    /// <summary>沿视觉树找光标正下方的 TreeViewItem（v0.1.3 的命中逻辑，右键/双击共用）。</summary>
    private static TreeViewItem? FindTreeItem(DependencyObject? src, out bool onToggle)
    {
        onToggle = false;
        DependencyObject? cur = src;
        while (cur != null)
        {
            if (cur is ToggleButton) onToggle = true;
            if (cur is TreeViewItem tvi) return tvi;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void FolderTree_PreviewDblClick(object sender, MouseButtonEventArgs e)
    {
        if (_result == null) return;
        var item = FindTreeItem(e.OriginalSource as DependencyObject, out bool onToggle);
        if (onToggle) return; // 展开箭头：交给单击展开，不下钻
        if (item?.Tag is DirNode node)
        {
            e.Handled = true;
            SetCurrent(node);
        }
    }

    private void FolderTree_PreviewRightDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindTreeItem(e.OriginalSource as DependencyObject, out _);
        if (item?.Tag is DirNode node)
        {
            item.IsSelected = true;
            item.Focus();
            FolderTree.ContextMenu = NodeMenu.Build(NodeTarget.Of(node), this);
        }
        else FolderTree.ContextMenu = null;
    }

    private void FolderTree_KeyDown(object sender, KeyEventArgs e)
    {
        var node = SelectedTreeNode;
        if (node == null) return;
        if (e.Key == Key.Enter) { SetCurrent(node); e.Handled = true; }
        else if (e.Key == Key.F2) { RenameNode(NodeTarget.Of(node)); e.Handled = true; }
        else if (e.Key == Key.Delete) { DeleteNode(NodeTarget.Of(node)); e.Handled = true; }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            NodeMenu.TryClipboard(node.FullPath);
            e.Handled = true;
        }
    }

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_rebuildingTree || _syncingSelection) return;
        if (e.NewValue is TreeViewItem item && item.Tag is DirNode node)
            SyncSelection(node.FullPath, isDir: true, fromTree: true);
    }

    private bool SelectTreeItem(string path, bool scroll)
    {
        return SelectTreeItemIn(FolderTree.Items, path, scroll);
    }

    private static bool SelectTreeItemIn(ItemCollection items, string path, bool scroll)
    {
        foreach (var obj in items)
        {
            if (obj is not TreeViewItem item) continue;
            if (item.Tag is DirNode n && string.Equals(n.FullPath, path, StringComparison.OrdinalIgnoreCase))
            {
                item.IsSelected = true;
                if (scroll) item.BringIntoView();
                return true;
            }
            if (item.Items.Count > 0 && SelectTreeItemIn(item.Items, path, scroll)) return true;
        }
        return false;
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.Parent != null) SetCurrent(_current.Parent);
        else if (_current != null && _driveRoot != null && _current != _driveRoot) SetCurrent(_driveRoot);
    }

    private void LocateTree_Click(object sender, RoutedEventArgs e)
    {
        var node = SelectedTreeNode ?? _current;
        if (node != null) CleanerService.OpenInExplorer(node.FullPath, selectFile: false);
    }

    private void SendTreeToClean_Click(object sender, RoutedEventArgs e)
    {
        var node = SelectedTreeNode ?? _current;
        if (node == null) return;
        SendToClean(node.FullPath, isDir: true);
    }

    // ---------------- 文件查看 ----------------

    private void RefreshFileGrid(string? extFilter)
    {
        if (_result == null) return;
        // 保留用户在表头点出的排序（SortDescriptions 记在视图上，换 ItemsSource 前先摘下来再装回去）
        var sorts = new List<SortDescription>();
        if (FileGrid.ItemsSource != null)
        {
            try { sorts = CollectionViewSource.GetDefaultView(FileGrid.ItemsSource).SortDescriptions.ToList(); }
            catch { sorts = new List<SortDescription>(); }
        }
        long threshold = (BigOnlyBox.IsChecked == true) ? AppState.Settings.BigFileThresholdMB * 1024 * 1024 : 0;
        var files = _result.TopFiles.Where(f => f.Size >= threshold);
        if (extFilter != null) files = files.Where(f => string.Equals(f.Extension, extFilter, StringComparison.OrdinalIgnoreCase));
        var rows = files.Select(f => new FileRow { Node = f }).ToList();
        FileGrid.ItemsSource = rows;
        if (sorts.Count > 0)
        {
            var view = CollectionViewSource.GetDefaultView(rows);
            foreach (var s in sorts) view.SortDescriptions.Add(s);
        }
        FileViewNote.Text = $"共 {rows.Count} 个文件（全盘最大的 1000 个之内）" + (extFilter != null ? $"，已按扩展名 {extFilter} 过滤（点扩展名统计可过滤，点空白行取消）" : "");
    }

    private void FileFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return; // XAML 赋 IsChecked 初值触发：ExtGrid 尚未生成，直接跳过（v0.1.1 启动崩溃点）
        RefreshFileGrid((ExtGrid?.SelectedItem as ExtRow)?.Stat.Extension);
    }

    private void ExtGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        RefreshFileGrid((ExtGrid?.SelectedItem as ExtRow)?.Stat.Extension);
    }

    private void ExtGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_initializing) return;
        // 点在行外空白处 = 取消扩展名过滤（FileViewNote 里承诺过的交互）；点在滚动条上不算
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur != null)
        {
            if (cur is DataGridRow) return;
            if (cur is ScrollBar) return;
            cur = VisualTreeHelper.GetParent(cur);
        }
        if (ExtGrid.SelectedItem != null) ExtGrid.SelectedItem = null;
    }

    private FileRow? SelectedFileRow => FileGrid.SelectedItem as FileRow;

    private void FileGrid_PreviewRightDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur != null && cur is not DataGridRow) cur = VisualTreeHelper.GetParent(cur);
        if (cur is DataGridRow row && row.DataContext is FileRow fr)
        {
            row.IsSelected = true;
            FileGrid.ContextMenu = NodeMenu.Build(NodeTarget.Of(fr.Node), this);
        }
        else FileGrid.ContextMenu = null;
    }

    private void FileGrid_KeyDown(object sender, KeyEventArgs e)
    {
        var row = SelectedFileRow;
        if (row == null) return;
        var target = NodeTarget.Of(row.Node);
        if (e.Key == Key.Enter) { OpenNode(target); e.Handled = true; }
        else if (e.Key == Key.F2) { RenameNode(target); e.Handled = true; }
        else if (e.Key == Key.Delete) { DeleteNode(target); e.Handled = true; }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            NodeMenu.TryClipboard(row.FullPath);
            e.Handled = true;
        }
    }

    private void FileGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (FileGrid.SelectedItem is FileRow row) SyncSelection(row.FullPath, isDir: false, fromTree: false);
    }

    private void LocateFile_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedFileRow is { } row) CleanerService.OpenInExplorer(row.FullPath, selectFile: true);
    }

    private void SendFileToClean_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedFileRow is { } row) SendToClean(row.FullPath, isDir: false);
    }

    // ---------------- 三视图选中联动 ----------------

    private void SyncSelection(string path, bool isDir, bool fromTree)
    {
        if (_syncingSelection) return;
        _syncingSelection = true;
        try
        {
            _selectedPath = path;
            if (isDir)
            {
                if (!fromTree) SelectTreeItem(path, scroll: false);
            }
            else if (FileGrid.ItemsSource is List<FileRow> rows)
            {
                var row = rows.FirstOrDefault(r => string.Equals(r.FullPath, path, StringComparison.OrdinalIgnoreCase));
                if (row != null && !ReferenceEquals(FileGrid.SelectedItem, row))
                {
                    FileGrid.SelectedItem = row;
                    FileGrid.ScrollIntoView(row);
                }
            }
            RenderTreemap();
        }
        finally { _syncingSelection = false; }
    }

    // ---------------- INodeActions：打开 / 重命名 / 删除 ----------------

    public bool CanGoUp => _current?.Parent != null;
    public void GoUp() => Up_Click(this, new RoutedEventArgs());

    public void OpenNode(NodeTarget t)
    {
        if (t.IsDir && t.Dir != null) { SetCurrent(t.Dir); return; }
        try { Process.Start(new ProcessStartInfo(t.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show($"打开失败：{ex.Message}", "空间分析"); }
    }

    public void RenameNode(NodeTarget t)
    {
        if (NodeMenu.IsProtected(t.FullPath, t.IsDir, out var reason))
        {
            MessageBox.Show($"不能重命名：{reason}", "空间分析");
            return;
        }
        bool exists = t.IsDir ? Directory.Exists(t.FullPath) : File.Exists(t.FullPath);
        if (!exists)
        {
            MessageBox.Show("该项已不存在（可能已被其它程序移动或删除），已从列表中同步移除。", "空间分析");
            RemoveFromModel(t);
            RefreshAfterModelChange();
            return;
        }
        var dlg = new RenameDialog(t.Name, t.IsDir) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        var newName = dlg.NewName;
        if (string.Equals(newName, t.Name, StringComparison.Ordinal)) return;
        var parentPath = Path.GetDirectoryName(t.FullPath);
        if (parentPath == null) return;
        var newPath = Path.Combine(parentPath, newName);
        if (File.Exists(newPath) || Directory.Exists(newPath))
        {
            MessageBox.Show($"重命名失败：同目录下已存在「{newName}」。", "空间分析");
            return;
        }
        if (PathSafety.IsBlacklisted(newPath, out var r2))
        {
            MessageBox.Show($"不能改成这个名字：{r2}", "空间分析");
            return;
        }
        try
        {
            if (t.IsDir) Directory.Move(t.FullPath, newPath);
            else File.Move(t.FullPath, newPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"重命名失败：{ex.Message}", "空间分析");
            return;
        }
        if (t.Dir != null) RenameDirInModel(t.Dir, newName, newPath);
        else if (t.File != null) { t.File.Name = newName; t.File.FullPath = PathSafety.Normalize(newPath); }
        AppState.History.Append(new HistoryStore.Record
        {
            Kind = "rename",
            Summary = $"空间分析重命名：{t.FullPath} → {newName}",
            TimeUtc = DateTime.UtcNow
        });
        _selectedPath = PathSafety.Normalize(newPath);
        RefreshAfterModelChange();
    }

    private static void RenameDirInModel(DirNode dir, string newName, string newPath)
    {
        var oldPath = dir.FullPath;
        var np = PathSafety.Normalize(newPath);
        dir.Name = newName;
        dir.FullPath = np;
        foreach (var d in dir.AllDirs())
        {
            if (ReferenceEquals(d, dir)) continue;
            d.FullPath = np + d.FullPath[oldPath.Length..];
        }
        foreach (var f in dir.AllFiles())
            f.FullPath = np + f.FullPath[oldPath.Length..];
    }

    public void DeleteNode(NodeTarget t)
    {
        if (NodeMenu.IsProtected(t.FullPath, t.IsDir, out var reason))
        {
            MessageBox.Show($"不能删除：{reason}", "空间分析");
            return;
        }
        bool exists = t.IsDir ? Directory.Exists(t.FullPath) : File.Exists(t.FullPath);
        if (!exists)
        {
            MessageBox.Show("该项已不存在（可能已被其它程序删除），已从列表中同步移除。", "空间分析");
            RemoveFromModel(t);
            RefreshAfterModelChange();
            return;
        }
        List<FileHit> hits;
        SkipStats skips;
        if (t.IsDir) (hits, skips) = Scanner.CollectTreeFiles(t.FullPath);
        else
        {
            var fi = new FileInfo(t.FullPath);
            hits = new List<FileHit> { new() { Path = t.FullPath, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc } };
            skips = new SkipStats();
        }
        if (hits.Count == 0)
        {
            MessageBox.Show("该目标下没有可删除的文件（可能全是空目录，或文件都被年龄/黑名单等规则跳过了）。", "空间分析");
            return;
        }
        long total = hits.Sum(h => h.Size);
        var msg = $"将把 {hits.Count} 个文件（{Format.Bytes(total)}）移入隔离区：\n{t.FullPath}\n\n隔离区保留 {AppState.Settings.RetentionDays} 天，期间可在「隔离区」页还原。";
        var skipParts = new List<string>();
        if (skips.ReparseSkipped > 0) skipParts.Add($"链接 {skips.ReparseSkipped}");
        if (skips.Blacklisted > 0) skipParts.Add($"黑名单 {skips.Blacklisted}");
        if (skips.InUseOrDenied > 0) skipParts.Add($"占用/无权限 {skips.InUseOrDenied}");
        if (skipParts.Count > 0) msg += $"\n\n注：扫描时已跳过 {string.Join("、", skipParts)}，这些不会被删除。";
        if (MessageBox.Show(msg, "确认删除（送隔离区）", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        var batch = AppState.Quarantine.CreateBatch("空间分析手动删除");
        var outcome = AppState.Quarantine.MoveIn(batch, hits.Select(h => (h.Path, "manual.analysis", "空间分析手动删除")));
        if (outcome.Moved == 0)
        {
            try { AppState.Quarantine.Purge(batch); } catch { }
            MessageBox.Show("删除失败：\n" + string.Join("\n", outcome.Errors.Take(5)), "空间分析");
            return;
        }
        // 以「原路径是否还存在」判定实际移走的文件（比解析错误字符串可靠）
        var moved = hits.Where(h => !File.Exists(h.Path)).Select(h => h.Path).ToList();
        if (t.IsDir) TryDeleteEmptyDirs(t.FullPath);
        RemoveFilesFromModel(moved);
        if (t.IsDir && t.Dir != null)
        {
            if (!Directory.Exists(t.FullPath)) RemoveDirFromModel(t.Dir);
            else PruneEmptyModelDirs(t.Dir);
        }
        AppState.History.Append(new HistoryStore.Record
        {
            Kind = "clean",
            Summary = $"空间分析手动删除：{t.FullPath}（{moved.Count} 个文件，{Format.Bytes(moved.Sum(p => hits.First(h => h.Path == p).Size))}，已进隔离区）",
            Bytes = total,
            BatchId = batch.BatchId,
            TimeUtc = DateTime.UtcNow
        });
        RefreshAfterModelChange();
        if (outcome.Failed > 0)
            MessageBox.Show($"已移入隔离区 {outcome.Moved} 个文件，{outcome.Failed} 个失败（多为占用中）：\n" + string.Join("\n", outcome.Errors.Take(5)), "空间分析");
    }

    /// <summary>自底向上删除已空的目录骨架（联接点不碰、非空不删、逐个 try）。</summary>
    private static void TryDeleteEmptyDirs(string root)
    {
        try
        {
            var subs = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .OrderByDescending(s => s.Length).ToList();
            foreach (var d in subs)
            {
                try
                {
                    if (Scanner.IsReparse(d)) continue;
                    if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
                }
                catch { }
            }
            try
            {
                if (!Scanner.IsReparse(root) && !Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
            }
            catch { }
        }
        catch { }
    }

    // ---------------- 模型同步（删除/改名后父链重算与派生数据刷新） ----------------

    private static string? ParentPathOf(string normalizedPath)
    {
        var idx = normalizedPath.LastIndexOf('\\');
        if (idx < 0) return null;
        if (idx == 2 && normalizedPath[1] == ':') return normalizedPath[..3];
        return normalizedPath[..idx];
    }

    private Dictionary<string, DirNode> DirLookup()
    {
        var map = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase);
        if (_result != null)
            foreach (var d in _result.Root.AllDirs()) map[d.FullPath] = d;
        return map;
    }

    private void RemoveFilesFromModel(List<string> paths)
    {
        if (_result == null || paths.Count == 0) return;
        var lookup = DirLookup();
        var touched = new HashSet<DirNode>();
        foreach (var p in paths)
        {
            var np = PathSafety.Normalize(p);
            var parentPath = ParentPathOf(np);
            if (parentPath == null || !lookup.TryGetValue(parentPath, out var parent)) continue;
            var file = parent.Files.FirstOrDefault(f => string.Equals(f.FullPath, np, StringComparison.OrdinalIgnoreCase));
            if (file != null) { parent.Files.Remove(file); touched.Add(parent); }
        }
        foreach (var d in touched) FixUpChain(d);
    }

    private void RemoveDirFromModel(DirNode dir)
    {
        var parent = dir.Parent;
        if (parent == null) return;
        parent.Children.Remove(dir);
        FixUpChain(parent);
    }

    private void PruneEmptyModelDirs(DirNode dir)
    {
        foreach (var child in dir.Children.ToList())
        {
            PruneEmptyModelDirs(child);
            if (child.Files.Count == 0 && child.Children.Count == 0 && !Directory.Exists(child.FullPath))
            {
                dir.Children.Remove(child);
                FixUpChain(dir);
            }
        }
    }

    private void RemoveFromModel(NodeTarget t)
    {
        if (t.Dir != null) RemoveDirFromModel(t.Dir);
        else if (t.File != null) RemoveFilesFromModel(new List<string> { t.FullPath });
    }

    /// <summary>从 node 起沿父链逐级重算总量/计数/修改时间，并刷新每一级子项的父级百分比。</summary>
    private static void FixUpChain(DirNode? node)
    {
        while (node != null)
        {
            long size = 0, alloc = 0;
            int files = 0, dirs = 0;
            foreach (var f in node.Files)
            {
                size += f.Size; alloc += f.Allocated; files++;
            }
            foreach (var c in node.Children)
            {
                size += c.TotalSize; alloc += c.TotalAllocated; files += c.FileCount; dirs += 1 + c.DirCount;
            }
            node.TotalSize = size; node.TotalAllocated = alloc; node.FileCount = files; node.DirCount = dirs;
            // LastWriteUtc 是目录自身的修改时间，重算总量时保持不动（与引擎 Accumulate 同口径）。
            foreach (var c in node.Children)
                c.PercentOfParent = size > 0 ? c.TotalSize * 100.0 / size : 0;
            node = node.Parent;
        }
    }

    private bool IsInTree(DirNode node)
    {
        var top = node;
        while (top.Parent != null)
        {
            if (!top.Parent.Children.Contains(top)) return false;
            top = top.Parent;
        }
        return _driveRoot != null && ReferenceEquals(top, _driveRoot);
    }

    private void RefreshAfterModelChange()
    {
        if (_result == null) return;
        _dominantCache.Clear();
        _result.Extensions.Clear();
        _result.Extensions.AddRange(SpaceAnalyzer.BuildExtensionStats(_result.Root));
        _result.TopFiles.Clear();
        _result.TopFiles.AddRange(_result.Root.AllFiles().OrderByDescending(f => f.Size).Take(1000));
        ExtPalette.Reset(_result.Extensions);
        _extColors = _result.Extensions.ToDictionary(
            s => s.Extension, s => ExtPalette.For(s.Extension, s.ColorHex), StringComparer.OrdinalIgnoreCase);
        ExtGrid.ItemsSource = _result.Extensions.Select(s => new ExtRow { Stat = s }).ToList();
        if (_current != null && !IsInTree(_current)) _current = _driveRoot;
        if (_current != null) { CrumbText.Text = _current.FullPath; MapCrumb.Text = _current.FullPath; }
        RefreshFileGrid((ExtGrid.SelectedItem as ExtRow)?.Stat.Extension);
        RebuildTreePreserving();
        UpdateTotalsText();
    }

    // ---------------- 送去清理（跳首页卡片确认，与清理同一条隔离流程） ----------------

    private void SendToClean(string path, bool isDir)
    {
        if (PathSafety.IsBlacklisted(path, out var reason))
        {
            MessageBox.Show($"该路径在黑名单内，不能清理：{reason}", "空间分析");
            return;
        }
        List<FileHit> hits;
        if (isDir)
        {
            var (files, _) = Scanner.CollectTreeFiles(path);
            hits = files;
        }
        else
        {
            if (!File.Exists(path))
            {
                MessageBox.Show("该文件已不存在（可能已被其它程序删除），重新扫描后列表会更新。", "空间分析");
                return;
            }
            var fi = new FileInfo(path);
            hits = new List<FileHit> { new() { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc } };
        }
        if (hits.Count == 0) { MessageBox.Show("该目标下没有可清理的文件。", "空间分析"); return; }
        var rule = new CleanRule
        {
            Id = "manual.analysis", Name = "手动选择（来自空间分析）", Group = "手动清理", Tier = Tier.Two,
            DefaultChecked = true, Description = "在空间分析里手动挑出的文件/目录，照常走确认与隔离流程。",
            Cost = "请确认这些文件确实不再需要。"
        };
        var item = new ItemScanResult { Rule = rule };
        item.Files.AddRange(hits);
        AppState.LastScan.Insert(0, item);
        (Window.GetWindow(this) as MainWindow)?.ShowHome();
    }

    // ---------------- Treemap ----------------

    /// <summary>超出展示上限的零碎项聚合块（只展示，不可下钻）。</summary>
    private sealed class AggregateTag
    {
        public required int Count { get; init; }
    }

    private string DominantColor(DirNode dir)
    {
        if (_dominantCache.TryGetValue(dir, out var cached)) return cached;
        var best = dir.AllFiles().GroupBy(f => f.Extension)
            .OrderByDescending(g => g.Sum(f => f.Size)).FirstOrDefault();
        string result = best != null && _extColors.TryGetValue(best.Key, out var c) ? c : "#a9a9a9";
        _dominantCache[dir] = result;
        return result;
    }

    private double PctOfCurrent(long size)
        => _current != null && _current.TotalSize > 0 ? size * 100.0 / _current.TotalSize : 0;

    private void RenderTreemap()
    {
        TreemapCanvas.Children.Clear();
        _treemapItems = new List<Treemap.Item>();
        if (_current == null) { HoverText.Text = ""; return; }
        double w = TreemapCanvas.ActualWidth, h = TreemapCanvas.ActualHeight;
        if (w < 10 || h < 10) return;

        var merged = new List<(string Key, long Size, object? Tag)>();
        foreach (var c in _current.Children) merged.Add((c.FullPath, c.TotalSize, c));
        foreach (var f in _current.Files) merged.Add((f.FullPath, f.Size, f));
        merged.Sort((a, b) => b.Size.CompareTo(a.Size));
        var inputs = merged.Take(80).ToList();
        var rest = merged.Skip(80).ToList();
        if (rest.Count > 0)
            inputs.Add(($"其他 {rest.Count} 项", rest.Sum(x => x.Size), new AggregateTag { Count = rest.Count }));

        _treemapItems = Treemap.Layout(inputs, 0, 0, w, h);
        foreach (var item in _treemapItems)
        {
            string colorHex;
            string label;
            bool isAggregate = item.Tag is AggregateTag;
            if (item.Tag is DirNode dn) { colorHex = DominantColor(dn); label = dn.Name; }
            else if (item.Tag is FileNode fn) { colorHex = _extColors.TryGetValue(fn.Extension, out var c) ? c : "#a9a9a9"; label = fn.Name; }
            else if (isAggregate) { colorHex = "#6E7B8B"; label = item.Key; }
            else continue;
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex));
            bool selected = !isAggregate && _selectedPath != null &&
                            string.Equals(item.Key, _selectedPath, StringComparison.OrdinalIgnoreCase);
            var rect = new Rectangle
            {
                Width = Math.Max(1, item.Rect.W - 1), Height = Math.Max(1, item.Rect.H - 1),
                Fill = brush,
                Stroke = selected ? new SolidColorBrush(Color.FromRgb(0x00, 0xE5, 0xCC)) : new SolidColorBrush(Colors.White),
                StrokeThickness = selected ? 2 : 0.5,
                ToolTip = $"{item.Key}\n{Format.Bytes(item.Size)} · {PctOfCurrent(item.Size):F1}%"
            };
            Canvas.SetLeft(rect, item.Rect.X); Canvas.SetTop(rect, item.Rect.Y);
            TreemapCanvas.Children.Add(rect);
            if (item.Rect.W > 46 && item.Rect.H > 16)
            {
                var c = brush.Color;
                var labelFg = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) > 150 ? Colors.Black : Colors.White;
                var tb = new TextBlock { Text = label, FontSize = 10, Foreground = new SolidColorBrush(labelFg), TextTrimming = TextTrimming.CharacterEllipsis, Width = item.Rect.W - 4, IsHitTestVisible = false };
                Canvas.SetLeft(tb, item.Rect.X + 2); Canvas.SetTop(tb, item.Rect.Y + 1);
                TreemapCanvas.Children.Add(tb);
            }
        }
    }

    private Treemap.Item? HitTestMap(Point p)
    {
        Treemap.Item? best = null;
        foreach (var item in _treemapItems)
        {
            var r = item.Rect;
            if (p.X >= r.X && p.X <= r.X + r.W && p.Y >= r.Y && p.Y <= r.Y + r.H)
                if (best == null || item.Size < best.Size) best = item;
        }
        return best;
    }

    private void Treemap_MouseMove(object sender, MouseEventArgs e)
    {
        var item = HitTestMap(e.GetPosition(TreemapCanvas));
        HoverText.Text = item == null ? "" : $"{item.Key} · {Format.Bytes(item.Size)} · {PctOfCurrent(item.Size):F1}%";
    }

    private Treemap.Item? _mapDownItem;

    private void Treemap_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _mapDownItem = HitTestMap(e.GetPosition(TreemapCanvas));
    }

    private void Treemap_Click(object sender, MouseButtonEventArgs e)
    {
        // 按下与抬起必须命中同一色块才算一次点击（防拖入误触）
        var item = HitTestMap(e.GetPosition(TreemapCanvas));
        var down = _mapDownItem;
        _mapDownItem = null;
        if (item == null || down == null || !ReferenceEquals(item, down)) return;
        if (item.Tag is DirNode dn) SetCurrent(dn); // 单击目录块 = 放大该文件夹为根
        else if (item.Tag is FileNode fn) SyncSelection(fn.FullPath, isDir: false, fromTree: false);
        else if (item.Tag is AggregateTag ag) HoverText.Text = $"其他 {ag.Count} 项合计 · {Format.Bytes(item.Size)} · {PctOfCurrent(item.Size):F1}%（太零碎，未逐项画出）";
    }

    private void Treemap_RightDown(object sender, MouseButtonEventArgs e)
    {
        var item = HitTestMap(e.GetPosition(TreemapCanvas));
        if (item?.Tag is DirNode dn)
        {
            SyncSelection(dn.FullPath, isDir: true, fromTree: false);
            TreemapCanvas.ContextMenu = NodeMenu.Build(NodeTarget.Of(dn), this, includeUp: true);
        }
        else if (item?.Tag is FileNode fn)
        {
            SyncSelection(fn.FullPath, isDir: false, fromTree: false);
            TreemapCanvas.ContextMenu = NodeMenu.Build(NodeTarget.Of(fn), this, includeUp: true);
        }
        else if (item?.Tag is AggregateTag)
        {
            TreemapCanvas.ContextMenu = null;
        }
        else
        {
            // 空白处右键 = 返回上级（WizTree 式）
            TreemapCanvas.ContextMenu = null;
            if (CanGoUp) { GoUp(); e.Handled = true; }
        }
    }

    private void Treemap_SizeChanged(object sender, SizeChangedEventArgs e) => RenderTreemap();

    // ---------------- 导出 ----------------

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var dlg = new SaveFileDialog { Filter = "文本报告|*.txt", FileName = $"space-report-{DateTime.Now:yyyyMMdd-HHmm}.txt" };
        if (dlg.ShowDialog() != true) return;
        var lines = new List<string>
        {
            $"空间分析报告 · {_drive} · {DateTime.Now:yyyy-MM-dd HH:mm}",
            $"路线：{RouteText.Text}",
            $"总量占用（文件字节）：{Format.Bytes(_result.Root.TotalSize)}，文件 {_result.Root.FileCount} 个，目录 {_result.Root.DirCount} 个",
            "", "== Top 目录 =="
        };
        foreach (var d in _result.Root.AllDirs().OrderByDescending(d => d.TotalSize).Take(50))
            lines.Add($"{Format.Bytes(d.TotalSize),12}  {d.FullPath}");
        lines.Add(""); lines.Add("== Top 文件 ==");
        foreach (var f in _result.TopFiles.Take(100))
            lines.Add($"{Format.Bytes(f.Size),12}  {f.FullPath}");
        lines.Add(""); lines.Add("== 扩展名统计 ==");
        foreach (var s in _result.Extensions)
            lines.Add($"{s.Extension,-10} {s.TypeName}  {Format.Bytes(s.Size)}  {s.FileCount} 个");
        File.WriteAllLines(dlg.FileName, lines);
        MessageBox.Show($"报告已导出：{dlg.FileName}", "空间分析");
    }
}
