namespace CleanerEngine;

/// <summary>空间分析的一条原始记录（遍历或 MFT 两条路线统一成这个形状）。</summary>
public sealed class RawEntry
{
    public string FullPath { get; set; } = "";
    public bool IsDir { get; set; }
    /// <summary>reparse 点（符号链接/junction），来自 MFT $FILE_NAME 属性位
    /// 0x400（v0.3.24.0）；手工构造的条目（自测/遍历回填）默认 false。</summary>
    public bool IsReparse { get; set; }
    public long Size { get; set; }
    public long Allocated { get; set; }
    public DateTime LastWriteUtc { get; set; }
    /// <summary>属性串（WizTree 风格，如 D / DH / DHS）。</summary>
    public string Attributes { get; set; } = "";
}

public enum AnalysisRoute { Mft, Walk }

public sealed class FileNode
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long Size { get; set; }
    public long Allocated { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
}

public sealed class DirNode
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public DirNode? Parent { get; set; }
    public List<DirNode> Children { get; } = new();
    public List<FileNode> Files { get; } = new();
    public long TotalSize { get; set; }
    public long TotalAllocated { get; set; }
    public int FileCount { get; set; }
    public int DirCount { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Attributes { get; set; } = "";
    /// <summary>占父级总大小的百分比（0-100）。</summary>
    public double PercentOfParent { get; set; }

    public IEnumerable<DirNode> AllDirs()
    {
        yield return this;
        foreach (var c in Children) foreach (var d in c.AllDirs()) yield return d;
    }
    public IEnumerable<FileNode> AllFiles()
    {
        foreach (var f in Files) yield return f;
        foreach (var c in Children) foreach (var f in c.AllFiles()) yield return f;
    }
}

public sealed class ExtensionStat
{
    public string Extension { get; set; } = "";
    public string TypeName { get; set; } = "";
    public int FileCount { get; set; }
    public long Size { get; set; }
    public long Allocated { get; set; }
    public double Percent { get; set; }
    public string ColorHex { get; set; } = "#888888";
}

public sealed class AnalysisResult
{
    public required DirNode Root { get; init; }
    public required AnalysisRoute Route { get; init; }
    public required TimeSpan Elapsed { get; init; }
    /// <summary>扫描分段计数摘要（MFT 路线时为 MftScanStats.Summary()），供日志与对账留痕。</summary>
    public string? ScanDiagnostics { get; set; }
    /// <summary>已删文件残留汇总（v0.3.6 残留全景）：仅整盘 MFT 路线分析时有值，
    /// 其余路线/文件夹根为 null（界面整节不出现，不拿空数据充数）。纯只读统计。</summary>
    public DeletedResidueSummary? DeletedResidue { get; set; }
    public List<ExtensionStat> Extensions { get; } = new();
    public List<FileNode> TopFiles { get; } = new();
    public int SkippedDirs { get; set; }
}

/// <summary>把原始记录组装成目录树、扩展名统计与大文件榜（纯逻辑，可测）。</summary>
public static class SpaceAnalyzer
{
    private static readonly string[] Palette =
    {
        "#e6194B", "#3cb44b", "#ffe119", "#4363d8", "#f58231", "#911eb4", "#42d4f4", "#f032e6",
        "#bfef45", "#fabed4", "#469990", "#dcbeff", "#9A6324", "#fffac8", "#800000", "#aaffc3",
        "#808000", "#ffd8b1", "#000075", "#a9a9a9"
    };

    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        [".exe"] = "可执行文件", [".dll"] = "动态链接库", [".sys"] = "系统驱动", [".msi"] = "安装包",
        [".zip"] = "压缩文件", [".rar"] = "压缩文件", [".7z"] = "压缩文件", [".cab"] = "压缩文件", [".iso"] = "光盘映像",
        [".mp4"] = "视频文件", [".mkv"] = "视频文件", [".avi"] = "视频文件", [".mov"] = "视频文件",
        [".mp3"] = "音频文件", [".flac"] = "音频文件", [".wav"] = "音频文件",
        [".jpg"] = "图片文件", [".png"] = "图片文件", [".gif"] = "图片文件", [".bmp"] = "图片文件", [".webp"] = "图片文件",
        [".pdf"] = "PDF 文档", [".doc"] = "Word 文档", [".docx"] = "Word 文档", [".xls"] = "Excel 文档", [".xlsx"] = "Excel 文档",
        [".txt"] = "文本文件", [".log"] = "日志文件", [".json"] = "JSON 数据", [".dat"] = "数据文件",
        [".tmp"] = "临时文件", [".cache"] = "缓存文件", [".db"] = "数据库文件", [".vhd"] = "虚拟磁盘", [".vhdx"] = "虚拟磁盘",
    };

    public static string TypeNameOf(string ext)
        => TypeNames.TryGetValue(ext, out var n) ? n : (string.IsNullOrEmpty(ext) ? "无扩展名" : "其他文件");

    public static DirNode BuildTree(string rootPath, IEnumerable<RawEntry> entries)
    {
        var rootNorm = PathSafety.Normalize(rootPath);
        var root = new DirNode { Name = rootNorm, FullPath = rootNorm };
        var map = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase) { [rootNorm] = root };

        DirNode GetOrCreateDir(string path)
        {
            var p = PathSafety.Normalize(path);
            if (map.TryGetValue(p, out var node)) return node;
            var parentPath = ParentOf(p);
            var parent = parentPath == null ? root : GetOrCreateDir(parentPath);
            node = new DirNode { Name = NameOf(p), FullPath = p, Parent = parent };
            parent.Children.Add(node);
            map[p] = node;
            return node;
        }

        foreach (var e in entries)
        {
            var p = PathSafety.Normalize(e.FullPath);
            if (p.Equals(rootNorm, StringComparison.OrdinalIgnoreCase)) continue;
            if (e.IsDir)
            {
                var d = GetOrCreateDir(p);
                if (e.LastWriteUtc > d.LastWriteUtc) d.LastWriteUtc = e.LastWriteUtc;
                if (!string.IsNullOrEmpty(e.Attributes)) d.Attributes = e.Attributes;
            }
            else
            {
                var parentPath = ParentOf(p) ?? rootNorm;
                var parent = GetOrCreateDir(parentPath);
                parent.Files.Add(new FileNode
                {
                    Name = NameOf(p), FullPath = p, Size = e.Size, Allocated = e.Allocated > 0 ? e.Allocated : e.Size,
                    LastWriteUtc = e.LastWriteUtc
                });
            }
        }
        Accumulate(root);
        return root;
    }

    private static void Accumulate(DirNode node)
    {
        long size = 0, alloc = 0; int files = 0, dirs = 0;
        foreach (var f in node.Files)
        {
            size += f.Size; alloc += f.Allocated; files++;
        }
        foreach (var c in node.Children)
        {
            Accumulate(c);
            size += c.TotalSize; alloc += c.TotalAllocated; files += c.FileCount; dirs += 1 + c.DirCount;
        }
        node.TotalSize = size; node.TotalAllocated = alloc; node.FileCount = files; node.DirCount = dirs;
        // LastWriteUtc 保持目录自身记录的修改时间（与 WizTree 口径一致）：
        // 旧实现取整棵子树的最新文件时间，目录里只要有文件在扫描当下被写，
        // 目录时间就显示成扫描时刻（2026-12-05 实测事故），故不再上卷。
        foreach (var c in node.Children)
            c.PercentOfParent = size > 0 ? c.TotalSize * 100.0 / size : 0;
    }

    /// <summary>
    /// 目录直属文件（不含子目录内文件）的合计。
    /// 口径与 Accumulate 对该目录的统计一致：子目录 PercentOfParent 之和加上
    /// 直属文件合计占本目录 TotalSize 的百分比，应当恰好 100（对平账）。
    /// v0.2.6 曾以此造「本级文件」虚拟节点；v0.2.8 改直展后树里不再有虚拟行，
    /// 账面由每个文件行自身的 Pct 承担，本函数保留为合计口径的单一出处。
    /// </summary>
    public static (int Count, long Size, long Allocated, DateTime LatestUtc) DirectFileTotals(DirNode node)
    {
        long size = 0, alloc = 0;
        var latest = DateTime.MinValue;
        foreach (var f in node.Files)
        {
            size += f.Size; alloc += f.Allocated;
            if (f.LastWriteUtc > latest) latest = f.LastWriteUtc;
        }
        return (node.Files.Count, size, alloc, latest);
    }

    /// <summary>
    /// 文件夹的代表 exe（v0.2.6）：直属文件里体积最大的 exe。文件夹行用它的真图标
    /// 做标识，一眼认出「这是某程序的目录」，不再一排同脸文件夹。只看直属
    /// （不下探子目录，与本级文件口径一致）；直属没有 exe 时返回 null，用普通文件夹图标。
    /// </summary>
    public static FileNode? RepresentativeExe(DirNode node)
    {
        FileNode? best = null;
        foreach (var f in node.Files)
        {
            if (!string.Equals(f.Extension, ".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (best == null || f.Size > best.Size) best = f;
        }
        return best;
    }

    public static List<ExtensionStat> BuildExtensionStats(DirNode root)
    {
        var agg = new Dictionary<string, ExtensionStat>(StringComparer.OrdinalIgnoreCase);
        long grand = 0;
        foreach (var f in root.AllFiles())
        {
            var ext = f.Extension;
            if (!agg.TryGetValue(ext, out var s)) agg[ext] = s = new ExtensionStat { Extension = ext, TypeName = TypeNameOf(ext) };
            s.FileCount++; s.Size += f.Size; s.Allocated += f.Allocated; grand += f.Size;
        }
        var list = agg.Values.OrderByDescending(s => s.Size).ToList();
        for (int i = 0; i < list.Count; i++)
        {
            list[i].Percent = grand > 0 ? list[i].Size * 100.0 / grand : 0;
            list[i].ColorHex = Palette[i % Palette.Length];
        }
        return list;
    }

    public static Dictionary<string, string> ExtensionColorMap(List<ExtensionStat> stats)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in stats) map[s.Extension] = s.ColorHex;
        return map;
    }

    /// <summary>
    /// 整树扩展名字节聚合（v0.3.7.3）：自底向上一遍算出每个目录「子树内各扩展名
    /// 的总字节数」，供占用图按主导扩展名着色时查表。旧实现是每问一个目录就把
    /// 它的整棵子树文件重扫一遍（根级一问≈全树文件枚举），还同步跑在 UI 线程
    /// 上——切页假死的头号根因。改成一遍聚合＋查表后，单目录取色只剩字典查找。
    /// 纯函数、无副作用，可测。
    /// </summary>
    public static Dictionary<DirNode, Dictionary<string, long>> BuildExtensionTotals(DirNode root)
    {
        var totals = new Dictionary<DirNode, Dictionary<string, long>>();
        Accumulate(root);
        return totals;

        Dictionary<string, long> Accumulate(DirNode dir)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in dir.Files)
                map[f.Extension] = map.GetValueOrDefault(f.Extension) + f.Size;
            foreach (var c in dir.Children)
                foreach (var kv in Accumulate(c))
                    map[kv.Key] = map.GetValueOrDefault(kv.Key) + kv.Value;
            totals[dir] = map;
            return map;
        }
    }

    /// <summary>扩展名→字节表里占大头的一个；空表返回 null（调用方走默认色）。</summary>
    public static string? DominantExtension(IReadOnlyDictionary<string, long> totals)
    {
        string? best = null;
        long bestSize = -1;
        foreach (var kv in totals)
            if (kv.Value > bestSize) { bestSize = kv.Value; best = kv.Key; }
        return best;
    }

    internal static string? ParentOf(string normalizedPath)
    {
        var idx = normalizedPath.LastIndexOf('\\');
        if (idx < 0) return null;
        if (idx == 2 && normalizedPath[1] == ':') return normalizedPath[..3]; // 盘符根
        return normalizedPath[..idx];
    }

    internal static string NameOf(string normalizedPath)
    {
        var idx = normalizedPath.LastIndexOf('\\');
        return idx < 0 ? normalizedPath : normalizedPath[(idx + 1)..];
    }
}

/// <summary>普通目录遍历路线（MFT 不可用时的回落）：跳过链接目录，分配大小按簇向上取整。</summary>
public static class DirectoryWalker
{
    /// <summary>遍历收集原始记录。根目录先过最终路径闸（A4，
    /// v0.3.23.0）：旧实现只对子目录查 IsReparse，根从不过闸——用户自选
    /// 的分析根若是 junction 指进 C:\Windows 一类受保护目录，整棵子树
    /// 会被当普通文件夹全量枚举。现口径与 Scanner 目标闸一致：根命中
    /// 黑名单直接拒收；根是链接链时取最终路径复检，解析不了或最终
    /// 路径命中黑名单同样拒收（返回空）；过闸后枚举仍走所选路径。
    /// onSkipped（B13）：目录级跳过（链接子目录/枚举失败）逐个回调——
    /// 旧签名无回传通道，AnalysisResult.SkippedDirs 在遍历路线恒为 0。</summary>
    public static List<RawEntry> Walk(string rootPath, long clusterSize = 4096, CancellationToken ct = default, Action<string>? onDir = null, Action<string>? onSkipped = null)
    {
        var entries = new List<RawEntry>();
        var rootNorm = PathSafety.Normalize(rootPath);
        if (PathSafety.IsBlacklisted(rootNorm, out _)) return entries;
        // 最终路径复检只在 Windows 上有意义（GetFinalPath 的平台实现也
        // 只在 Windows）：拿原始路径查链接链，规范化路径在非 Windows
        // 自测环境里不是真实路径、查属性必失败，不能拿它判根的死活。
        if (OperatingSystem.IsWindows() && (Scanner.IsReparse(rootPath) || Scanner.ChainContainsReparse(rootPath)))
        {
            var final = PathSafety.GetFinalPath(rootPath);
            if (final == null || PathSafety.IsBlacklisted(final, out _)) return entries;
        }
        var stack = new Stack<string>();
        stack.Push(rootPath);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            onDir?.Invoke(dir);
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); } catch { onSkipped?.Invoke(dir); continue; }
            foreach (var f in files)
            {
                try
                {
                    var fi = new FileInfo(f);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var alloc = clusterSize > 0 ? ((fi.Length + clusterSize - 1) / clusterSize) * clusterSize : fi.Length;
                    entries.Add(new RawEntry { FullPath = f, IsDir = false, Size = fi.Length, Allocated = alloc, LastWriteUtc = fi.LastWriteTimeUtc });
                }
                catch { /* 单个文件失败跳过 */ }
            }
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir); } catch { onSkipped?.Invoke(dir); continue; }
            foreach (var sub in subs)
            {
                if (Scanner.IsReparse(sub)) { onSkipped?.Invoke(sub); continue; }
                try
                {
                    var dattrs = new DirectoryInfo(sub).Attributes;
                    entries.Add(new RawEntry { FullPath = sub, IsDir = true, LastWriteUtc = Directory.GetLastWriteTimeUtc(sub), Attributes = AttrString(dattrs, true) });
                }
                catch { }
                stack.Push(sub);
            }
        }
        return entries;
    }

    internal static string AttrString(FileAttributes a, bool isDir)
    {
        var s = isDir ? "D" : "";
        if ((a & FileAttributes.ReadOnly) != 0) s += "R";
        if ((a & FileAttributes.Hidden) != 0) s += "H";
        if ((a & FileAttributes.System) != 0) s += "S";
        if ((a & FileAttributes.Archive) != 0) s += "A";
        return s;
    }
}

/// <summary>Squarified Treemap 布局（纯算法，可测）。</summary>
public static class Treemap
{
    public readonly record struct RectD(double X, double Y, double W, double H);
    public sealed class Item
    {
        public required string Key { get; init; }
        public required long Size { get; init; }
        public RectD Rect { get; set; }
        public object? Tag { get; set; }
        internal double Area { get; set; }
    }

    public static List<Item> Layout(IReadOnlyList<(string Key, long Size, object? Tag)> items, double x, double y, double w, double h)
    {
        var nodes = items.Where(i => i.Size > 0).OrderByDescending(i => i.Size)
            .Select(i => new Item { Key = i.Key, Size = i.Size, Tag = i.Tag }).ToList();
        if (nodes.Count == 0 || w <= 0 || h <= 0) return nodes;
        double total = nodes.Sum(n => (double)n.Size);
        double scale = w * h / total;
        foreach (var n in nodes) n.Area = n.Size * scale;
        Squarify(nodes, x, y, w, h);
        return nodes;
    }

    private static void Squarify(List<Item> nodes, double x, double y, double w, double h)
    {
        if (nodes.Count == 0) return;
        if (nodes.Count == 1) { nodes[0].Rect = new RectD(x, y, w, h); return; }

        // 当前行沿短边方向堆叠：区域宽>=高时，行是竖条（厚度在 x 方向），行内沿 y 排
        bool verticalStrip = w >= h;
        double side = verticalStrip ? h : w; // 行内可用长度
        var row = new List<Item> { nodes[0] };
        int idx = 1;
        while (idx < nodes.Count)
        {
            var candidate = new List<Item>(row) { nodes[idx] };
            if (Worst(candidate, side) <= Worst(row, side)) { row = candidate; idx++; }
            else break;
        }
        double rowArea = row.Sum(n => n.Area);
        double thickness = side > 0 ? rowArea / side : 0;
        double offset = 0;
        foreach (var n in row)
        {
            double len = thickness > 0 ? n.Area / thickness : 0;
            n.Rect = verticalStrip ? new RectD(x, y + offset, thickness, len) : new RectD(x + offset, y, len, thickness);
            offset += len;
        }
        var rest = nodes.Skip(row.Count).ToList();
        if (verticalStrip) Squarify(rest, x + thickness, y, Math.Max(0, w - thickness), h);
        else Squarify(rest, x, y + thickness, w, Math.Max(0, h - thickness));
    }

    /// <summary>行内最差纵横比（越小越方）。</summary>
    private static double Worst(List<Item> row, double side)
    {
        double sum = row.Sum(n => n.Area);
        if (sum <= 0 || side <= 0) return double.MaxValue;
        double thickness = sum / side;
        double worst = 0;
        foreach (var n in row)
        {
            double len = thickness > 0 ? n.Area / thickness : 0;
            if (len <= 0) continue;
            worst = Math.Max(worst, Math.Max(len / thickness, thickness / len));
        }
        return worst;
    }
}
