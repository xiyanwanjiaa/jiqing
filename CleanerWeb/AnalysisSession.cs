using System.Diagnostics;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 扩展名配色的视图层重映射：与 WPF 版 ExtPalette 逐字一致（引擎原始色板过于艳丽，
/// 这里按统计顺序套和谐色系，扩展名统计与 Treemap 共用同一份映射）。引擎本身不改。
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

/// <summary>
/// 空间分析会话：持有扫描结果树与当前下钻点，承接 WPF 版 AnalysisView 的全部模型逻辑
/// （排序、派生数据重算、改名/删除后的父链修复、送去清理、导出、Treemap 数据）。
/// 对话框与消息框归前端，这里只返回结构化结果（ok/error/message），文案与 WPF 版逐字一致。
/// </summary>
public sealed class AnalysisSession
{
    public AnalysisResult? Result { get; private set; }
    public DirNode? DriveRoot { get; private set; }
    public DirNode? Current { get; private set; }
    public string Drive { get; private set; } = "";
    public string RouteNote { get; private set; } = "";

    private enum TreeSortKey { Name, Percent, Size, Alloc, Count, Time }
    private TreeSortKey _sort = TreeSortKey.Size;
    private bool _sortDesc = true;
    public string SortKey => _sort.ToString().ToLowerInvariant();
    public bool SortDesc => _sortDesc;

    private Dictionary<string, string> _extColors = new(StringComparer.OrdinalIgnoreCase);
    // 主导扩展名聚合缓存（v0.3.7.3）：整树一遍自底向上算好（引擎
    // BuildExtensionTotals），占用图取色只查表。旧版是「每问一个目录就
    // AllFiles() 重扫整棵子树」的惰性缓存，根级首问≈全树文件枚举、还跑在
    // UI 线程上——切页假死的头号根因，现已废除。
    private Dictionary<DirNode, Dictionary<string, long>>? _extTotals;
    private Dictionary<string, DirNode>? _dirLookup;

    public bool HasResult => Result != null;

    public async Task StartAsync(string drive, CancellationToken ct)
    {
        Drive = drive;
        var outcome = await WebCleanerService.AnalyzeAsync(drive, ct);
        Result = outcome.Result;
        RouteNote = Loc.T($"{outcome.RouteNote} · 耗时 {Result.Elapsed.TotalSeconds:F2} 秒", $"{outcome.RouteNote} · took {Result.Elapsed.TotalSeconds:F2}s");
        DriveRoot = Result.Root;
        Current = DriveRoot;
        _extTotals = null;
        _dirLookup = null;
        ExtPalette.Reset(Result.Extensions);
        _extColors = Result.Extensions.ToDictionary(
            s => s.Extension, s => ExtPalette.For(s.Extension, s.ColorHex), StringComparer.OrdinalIgnoreCase);
        // 缓存预热（v0.3.7.3）：分析刚跑完的这一刻在后台续体上把目录索引与
        // 扩展名聚合各建一遍（都是单遍线性活），进空间分析页时直接查表，
        // 不再让页面激活路径现付整树枚举的钱。
        _dirLookup = Result.Root.AllDirs().ToDictionary(d => d.FullPath, StringComparer.OrdinalIgnoreCase);
        _extTotals = SpaceAnalyzer.BuildExtensionTotals(Result.Root);
        TrySaveSnapshot();
    }

    // ---------------- 分析快照与空间对比（v0.2.5） ----------------

    private AnalysisSnapshotStore? _snapStore;
    private AnalysisSnapshotStore SnapshotStore
        => _snapStore ??= new AnalysisSnapshotStore(Path.Combine(WebState.DataDir, "analysis-snapshots"));

    /// <summary>本次分析落盘的快照；存失败为 null（对比区整体不出现）。</summary>
    public AnalysisSnapshot? CurrentSnapshot { get; private set; }
    /// <summary>同一盘上一份快照；第一次分析时为 null。</summary>
    public AnalysisSnapshot? PreviousSnapshot { get; private set; }

    /// <summary>
    /// 分析完成时存一份快照、并取出上一份待对比。快照只是对比功能的燃料：
    /// 存/取失败一律记日志后静默降级（CurrentSnapshot 留 null），绝不拖累分析。
    /// 只在这一刻落盘，没有任何常驻/后台动作。
    /// </summary>
    private void TrySaveSnapshot()
    {
        CurrentSnapshot = null;
        PreviousSnapshot = null;
        if (Result == null) return;
        try
        {
            var store = SnapshotStore;
            var snap = AnalysisSnapshotBuilder.Build(Result, Drive, DateTime.UtcNow);
            store.Save(snap);
            CurrentSnapshot = snap;
            PreviousSnapshot = store.Previous(Drive, snap.TimeUtc);
        }
        catch (Exception ex)
        {
            StartupLog.LogException("分析快照保存失败（本次无对比）", ex);
            CurrentSnapshot = null;
            PreviousSnapshot = null;
        }
    }

    private static string RouteName(string route) => route == "Mft" ? Loc.T("直读 MFT", "direct MFT read") : Loc.T("目录遍历", "folder walk");
    private static string LocalTimeText(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>对比区数据：没有上一份时只回 HasCurrent/HasPrev 标志，前端据此给「下次起可对比」的明说。</summary>
    public CompareDto BuildCompare()
    {
        var dto = new CompareDto();
        if (CurrentSnapshot == null) return dto;
        dto.HasCurrent = true;
        dto.NewTimeText = LocalTimeText(CurrentSnapshot.TimeUtc);
        if (PreviousSnapshot == null) return dto;
        dto.HasPrev = true;
        dto.OldTimeText = LocalTimeText(PreviousSnapshot.TimeUtc);
        var cmp = SnapshotDiff.Compare(PreviousSnapshot, CurrentSnapshot);
        if (cmp.RouteChanged)
            dto.RouteNote = Loc.T($"注：两次扫描方式不同（上次{RouteName(PreviousSnapshot.Route)}、这次{RouteName(CurrentSnapshot.Route)}），个别系统目录的数字可能对不齐，看个大势就行。", $"Note: the two scans used different methods (previous: {RouteName(PreviousSnapshot.Route)}, this time: {RouteName(CurrentSnapshot.Route)}), so a few system folders may not line up exactly — read the overall trend.");
        if (cmp.CaliberChanged)
            dto.RouteNote = (dto.RouteNote == null ? "" : dto.RouteNote + " ")
                + Loc.T("注：两次扫描的统计口径版本不同（上次那份是旧口径或口径不明），数字对不齐不代表真的涨了，这期对比仅供参考，下次起就同口径了。", "Note: the two scans used different counting calibers (the older one used a legacy or unknown caliber). Numbers not lining up does not mean things really grew — treat this comparison as reference only; from next time both sides share one caliber.");
        dto.DirTotal = cmp.Dirs.Count;
        dto.FileTotal = cmp.Files.Count;
        dto.Dirs = cmp.Dirs.Take(40).Select(ToCompareEntry).ToList();
        dto.Files = cmp.Files.Take(40).Select(ToCompareEntry).ToList();
        return dto;
    }

    // ---------------- 残留全景（v0.3.6，已删文件残留只读统计） ----------------

    /// <summary>残留区数据：没有汇总（非整盘 MFT 路线）时 HasData=false，前端整节不出现。</summary>
    public ResidueDto BuildResidue()
    {
        var dto = new ResidueDto();
        var s = Result?.DeletedResidue;
        if (s == null) return dto;
        dto.HasData = true;
        dto.TotalEntries = s.TotalEntries;
        dto.FileCount = s.FileCount;
        dto.DirCount = s.DirCount;
        dto.KnownSizeText = Format.Bytes(s.KnownSizeBytes);
        dto.UnknownSizeCount = s.UnknownSizeCount;
        dto.Dirs = s.TopDirs.Select(d => new ResidueDirDto
        {
            Path = d.DirPath,
            FileCount = d.FileCount,
            SizeText = Format.Bytes(d.KnownSizeBytes)
        }).ToList();
        return dto;
    }

    // ---------------- 下载文件夹盘点（v0.3.28.3，竞品吸收 A2） ----------------

    private DownloadsDto? _downloadsCache;
    private AnalysisResult? _downloadsCacheFor;

    /// <summary>
    /// 下载盘点数据：下载目录按系统已知文件夹登记定位（WebCleanerService.
    /// ResolveDownloadsDir，用户挪过盘按登记走）。数据优先复用本次分析
    /// 结果的树（下载目录在分析根之内时，MFT/遍历的成果直接拿来分组，
    /// 零额外 IO）；不在树里（分析的是别的盘/文件夹）才单独遍历下载
    /// 文件夹——走的还是引擎 DirectoryWalker 这条既有遍历通道，不另起
    /// 一套扫描。分组口径全在引擎 DownloadsCensus（纯逻辑，与
    /// archives.forgotten 同口径合并）。纯只读：不给任何删除入口。
    /// 结果按分析结果实例缓存，切换/重跑分析后自然失效。
    /// </summary>
    public DownloadsDto BuildDownloads()
    {
        if (_downloadsCache != null && ReferenceEquals(_downloadsCacheFor, Result))
            return _downloadsCache;
        var dto = BuildDownloadsCore();
        _downloadsCache = dto;
        _downloadsCacheFor = Result;
        return dto;
    }

    private DownloadsDto BuildDownloadsCore()
    {
        var dto = new DownloadsDto();
        string downloads;
        try { downloads = WebCleanerService.ResolveDownloadsDir(); }
        catch { return dto; }
        if (downloads.Length == 0 || !Directory.Exists(downloads)) return dto;
        dto.Path = downloads;

        List<FileNode> files;
        var node = Result != null ? FindDir(downloads) : null;
        if (node != null)
        {
            files = node.AllFiles().ToList();
            dto.Source = "tree";
        }
        else
        {
            List<RawEntry> raw;
            try { raw = DirectoryWalker.Walk(downloads); }
            catch { return dto; }
            files = SpaceAnalyzer.BuildTree(downloads, raw).AllFiles().ToList();
            dto.Source = "walk";
        }
        if (files.Count == 0) return dto;

        var census = DownloadsCensus.Build(files, DateTime.UtcNow);
        dto.HasData = true;
        dto.TotalFiles = census.TotalFiles;
        dto.TotalSizeText = Format.Bytes(census.TotalSize);
        dto.Groups = census.Groups.Select(g => new DownloadsGroupDto
        {
            Kind = g.Kind switch
            {
                DownloadFileKind.Documents => "documents",
                DownloadFileKind.Images => "images",
                DownloadFileKind.Videos => "videos",
                DownloadFileKind.Audio => "audio",
                DownloadFileKind.Archives => "archives",
                DownloadFileKind.Installers => "installers",
                _ => "other"
            },
            KindLabel = g.Kind switch
            {
                DownloadFileKind.Documents => Loc.T("文档", "Documents"),
                DownloadFileKind.Images => Loc.T("图片", "Images"),
                DownloadFileKind.Videos => Loc.T("视频", "Videos"),
                DownloadFileKind.Audio => Loc.T("音频", "Audio"),
                DownloadFileKind.Archives => Loc.T("压缩包", "Archives"),
                DownloadFileKind.Installers => Loc.T("安装包", "Installers"),
                _ => Loc.T("其他", "Other")
            },
            Band = g.Band switch
            {
                DownloadAgeBand.Recent => "recent",
                DownloadAgeBand.Months => "months",
                _ => "halfYear"
            },
            BandLabel = g.Band switch
            {
                DownloadAgeBand.Recent => Loc.T("近 30 天", "Last 30 days"),
                DownloadAgeBand.Months => Loc.T("30 天到半年", "30 days to 6 months"),
                _ => Loc.T("半年以上", "Over 6 months")
            },
            Count = g.Count,
            Size = g.Size,
            SizeText = Format.Bytes(g.Size),
            TopFiles = g.TopFiles.Select(DownloadsFileDtoOf).ToList()
        }).ToList();
        dto.OldInstallerCount = census.OldInstallerCount;
        dto.OldInstallerSizeText = Format.Bytes(census.OldInstallerSize);
        dto.OldInstallers = census.OldInstallers.Select(DownloadsFileDtoOf).ToList();
        dto.ForgottenCount = census.ForgottenCount;
        dto.ForgottenSizeText = Format.Bytes(census.ForgottenSize);
        return dto;
    }

    private static DownloadsFileDto DownloadsFileDtoOf(FileNode f) => new()
    {
        Name = f.Name,
        Path = f.FullPath,
        Ext = f.Extension,
        Icon = NodeOps.FileIconKind(f.Extension),
        Size = f.Size,
        SizeText = Format.Bytes(f.Size),
        DateText = f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd")
    };

    // ---------------- 空间对账单（v0.3.8，B1） ----------------

    /// <summary>
    /// 对账单数据：只对整盘分析成立（自定义文件夹根没有「盘已用」可对）。
    /// 组装在引擎 LedgerLogic；这里负责把各路实测喂齐：容量/可用走探活缓存、
    /// 卷影已用走 WMI 按卷读、系统文件与顶层目录从分析树取、已删残留用
    /// 本次分析的旁路汇总。任一路读不到都如实降级（引擎据此不下结论），
    /// 不许拿旧数或 0 冒充。
    /// </summary>
    public LedgerDto BuildLedger()
    {
        var dto = new LedgerDto();
        if (Result == null || !IsDriveRoot) return dto;
        var root = Result.Root;
        var inp = new LedgerInputs
        {
            ScanAllocatedBytes = root.TotalAllocated,
            IsMftRoute = Result.Route == AnalysisRoute.Mft
        };
        var facts = DriveProbeHub.Facts(Path.GetPathRoot(Drive) ?? Drive);
        if (facts is { HasFacts: true } && facts.Facts.IsReady && facts.Facts.TotalBytes > 0)
        {
            inp.HasCapacity = true;
            inp.CapacityBytes = facts.Facts.TotalBytes;
            inp.FreeBytes = facts.Facts.FreeBytes;
        }
        DriveProbeHub.RequestRefresh();
        foreach (var c in root.Children)
        {
            inp.TopDirs.Add((c.Name, c.FullPath, c.TotalAllocated));
            if (string.Equals(c.Name, LedgerLogic.SviDirName, StringComparison.OrdinalIgnoreCase))
                inp.SviScanBytes = c.TotalAllocated;
        }
        foreach (var f in root.Files) inp.RootFiles.Add((f.Name, f.Allocated));
        // 卷影实测只对系统盘有把握按卷映射；分析的盘就按盘符取，取不到留 null 回落扫描口径。
        inp.SviRealBytes = SystemSpace.ShadowUsedBytesForDrive(Path.GetPathRoot(Drive) ?? Drive);
        if (Result.DeletedResidue is { } dr)
        {
            inp.HasDeletedData = true;
            inp.DeletedKnownBytes = dr.KnownSizeBytes;
            inp.DeletedUnknownCount = dr.UnknownSizeCount;
        }
        var r = LedgerLogic.Build(inp);
        dto.HasData = true;
        dto.HasCapacity = r.HasCapacity;
        dto.DriveText = Drive;
        dto.CapacityText = r.HasCapacity ? Format.Bytes(inp.CapacityBytes) : "";
        dto.UsedText = r.HasCapacity ? Format.Bytes(r.UsedBytes) : "";
        dto.FreeText = r.HasCapacity ? Format.Bytes(inp.FreeBytes) : "";
        dto.ExplainedText = Format.Bytes(r.ExplainedBytes);
        dto.DiffText = r.HasCapacity ? (r.DiffBytes >= 0 ? "" : "−") + Format.Bytes(Math.Abs(r.DiffBytes)) : "";
        dto.DiffVerdict = r.DiffVerdict switch
        {
            LedgerDiffVerdict.Balanced => "balanced",
            LedgerDiffVerdict.Minor => "minor",
            LedgerDiffVerdict.Large => "large",
            _ => "unknown"
        };
        dto.DiffNote = r.DiffVerdict switch
        {
            LedgerDiffVerdict.Balanced => Loc.T("差额很小，账对得上。剩下的零头是 NTFS 元数据（主文件表、日志等，普通扫描看不见）、簇对齐和扫描期间文件增减，属于正常范围。",
                "The difference is tiny — the books balance. The remainder is NTFS metadata (master file table, journals — invisible to a normal scan), cluster alignment and files changing during the scan. All normal."),
            LedgerDiffVerdict.Minor => Loc.T("差额不大，一般是 NTFS 元数据（主文件表、日志）、系统保留区和扫描期间文件增减叠加的。先按上面的大头逐项看，真要较真可以管理员身份重跑一次分析（直读 MFT 的口径更贴）。",
                "The difference is small — usually NTFS metadata (master file table, journals), system reserved areas and files changing during the scan combined. Work through the big items above first; if you want it exact, re-run the analysis as administrator (the direct-MFT caliber fits better)."),
            LedgerDiffVerdict.Large => Loc.T("差额偏大，常见原因：这次是目录遍历路线（系统目录没权限、没算进去，管理员身份重跑分析走直读 MFT 会贴得多）；或者有程序正占着已删除的文件不放（重启后会释放）；也可能卷影存储刚涨过。逐项核对上面的大头，再管理员重跑一次分析对账。",
                "The difference is large. Common causes: this scan used the folder-walk route (system folders without permission were left out — re-running as administrator with direct MFT reads fits much better); a program may be holding deleted files open (released after a restart); or shadow copy storage just grew. Check the big items above one by one, then re-run the analysis as administrator to reconcile."),
            _ => Loc.T("这次没读到盘的容量与可用空间（设备可能未就绪），只给出扫描侧的拆解，不下差额结论。",
                "Drive capacity and free space could not be read this time (the device may not be ready), so only the scan-side breakdown is shown, with no verdict on the difference.")
        };
        dto.Lines = r.Lines.Select(l => new LedgerLineDto
        {
            Kind = l.Kind switch
            {
                LedgerLineKind.Dir => "dir",
                LedgerLineKind.OtherDirs => "otherDirs",
                LedgerLineKind.Svi => "svi",
                LedgerLineKind.Hiberfil => "hiberfil",
                LedgerLineKind.Pagefile => "pagefile",
                LedgerLineKind.Swapfile => "swapfile",
                LedgerLineKind.RootOtherFiles => "rootOther",
                _ => "deletedRef"
            },
            Label = l.Label,
            Bytes = l.Bytes,
            SizeText = Format.Bytes(l.Bytes),
            What = l.What,
            Verdict = l.Verdict,
            IsReference = l.IsReference
        }).ToList();
        return dto;
    }

    // ---------------- 回涨榜（v0.3.8，B2） ----------------

    /// <summary>
    /// 回涨榜数据：基线 = 上一份快照，对比与原因判定在引擎 RegrowthAnalyzer。
    /// 两份快照之间有过真实清理时，基线口径升级为「上次清理之后」并带上
    /// 当时释放量——用户问的从来不是「谁变大了」，是「我清完怎么又满了」。
    /// </summary>
    public RegrowthDto BuildRegrowth()
    {
        var dto = new RegrowthDto();
        if (CurrentSnapshot == null || PreviousSnapshot == null) return dto;
        var cmp = SnapshotDiff.Compare(PreviousSnapshot, CurrentSnapshot);
        var report = RegrowthAnalyzer.Build(cmp);
        dto.HasData = true;
        if (cmp.CaliberChanged)
            dto.Note = Loc.T("注：两次扫描的统计口径版本不同，这期回涨数字仅供参考，下次起就同口径了。", "Note: the two scans used different counting calibers, so this regrowth comparison is reference only; from next time both sides share one caliber.");
        dto.OldTimeText = LocalTimeText(PreviousSnapshot.TimeUtc);
        dto.NewTimeText = LocalTimeText(CurrentSnapshot.TimeUtc);
        dto.TotalGrewText = Format.Bytes(report.TotalGrewBytes);
        dto.HibernateRestored = report.HibernateRestored;
        var marker = CleanMarkers.LatestBetween(PreviousSnapshot.TimeUtc, CurrentSnapshot.TimeUtc);
        if (marker != null)
        {
            dto.BaselineText = Loc.T("上次清理之后", "Since the last cleanup");
            dto.FreedText = Format.Bytes(marker.FreedBytes);
        }
        else dto.BaselineText = Loc.T("与上次分析对比", "Compared with the previous analysis");
        dto.Items = report.Items.Select(i =>
        {
            var (label, advice) = RegrowthCauseClassifier.Describe(i.Cause);
            var name = Path.GetFileName(i.Path.TrimEnd('\\'));
            return new RegrowthItemDto
            {
                Path = i.Path,
                Name = name.Length > 0 ? name : i.Path,
                Delta = i.Delta,
                DeltaText = "+" + Format.Bytes(i.Delta),
                Cause = i.Cause switch
                {
                    RegrowthCause.HibernateRestored => "hibernate",
                    RegrowthCause.WindowsUpdate => "update",
                    RegrowthCause.ShadowCopyGrowth => "shadow",
                    RegrowthCause.ChatRewrite => "chat",
                    RegrowthCause.CacheRebuild => "cache",
                    RegrowthCause.GameRecording => "recording",
                    RegrowthCause.DownloadTransit => "transit",
                    _ => "other"
                },
                CauseLabel = label,
                Advice = advice
            };
        }).ToList();
        return dto;
    }

    /// <summary>
    /// 缓存文件内容预览（v0.3.6）：只认当前分析结果里真实存在、且文件名是
    /// 缩略图/图标缓存数据库的文件——路径与类型双重核验后才读盘抠图，
    /// 防的是界面层拿任意路径来借道读文件。读入上限 256 MB（缓存库再大
    /// 也不整读），抠图逻辑在引擎 CachePreview。
    /// </summary>
    public (List<string> Images, string Note) CachePreview(string path)
    {
        var f = FindFile(path);
        if (f == null) return (new(), "该文件已不在当前分析结果里，重新分析后再预览。");
        if (!CleanerEngine.CachePreview.IsPreviewableCacheFile(f.Name))
            return (new(), "只有缩略图/图标缓存文件（thumbcache/iconcache 的 .db）能预览里面的图片。");
        byte[] data;
        try
        {
            var info = new FileInfo(f.FullPath);
            if (!info.Exists) return (new(), "文件已不存在。");
            if (info.Length > 256L * 1024 * 1024) return (new(), "这个缓存文件超过 256 MB，不做预览。");
            data = File.ReadAllBytes(f.FullPath);
        }
        catch (Exception ex) { return (new(), HumanError.Wrap("读取失败", ex)); }
        var images = CleanerEngine.CachePreview.ExtractImages(data)
            .Select(im => $"data:{im.Mime};base64,{Convert.ToBase64String(im.Bytes)}")
            .ToList();
        return images.Count > 0
            ? (images, $"从这个缓存文件里找到 {images.Count} 张图（按存放顺序，最多显示 {CleanerEngine.CachePreview.MaxImages} 张）：")
            : (new(), "这个缓存文件里没找到能预览的图片（可能已被系统清空，或格式不是常见的 JPEG/PNG/BMP）。");
    }

    private static CompareEntryDto ToCompareEntry(SnapChange c)
    {
        var name = Path.GetFileName(c.Path.TrimEnd('\\'));
        return new CompareEntryDto
        {
            Path = c.Path,
            Name = name.Length > 0 ? name : c.Path,
            OldText = c.OldSize.HasValue ? Format.Bytes(c.OldSize.Value) : "—",
            NewText = c.NewSize.HasValue ? Format.Bytes(c.NewSize.Value) : "—",
            DeltaText = (c.Delta >= 0 ? "+" : "−") + Format.Bytes(Math.Abs(c.Delta)),
            Delta = c.Delta,
            Kind = c.Kind.ToString().ToLowerInvariant()
        };
    }

    // ---------------- 树数据 ----------------

    public DirDto DirDtoOf(DirNode node, bool isRoot = false) => new()
    {
        Name = node.Name,
        Path = node.FullPath,
        Pct = isRoot ? 100.0 : node.PercentOfParent,
        SizeText = Format.Bytes(node.TotalSize),
        TotalSize = node.TotalSize,
        AllocText = Format.Bytes(node.TotalAllocated),
        TotalAllocated = node.TotalAllocated,
        FileCount = node.FileCount,
        DirCount = node.DirCount,
        CountText = $"{node.FileCount} / {node.DirCount}",
        TimeText = node.LastWriteUtc == DateTime.MinValue ? "" : node.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
        TimeVal = node.LastWriteUtc.Ticks,
        Attrs = node.Attributes,
        // 只有散文件、没有子目录的目录也要能展开（v0.2.8：展开时前端把直属
        // 文件行与子目录行同列混排，不再经 v0.2.6 的「本级文件」虚拟节点）
        HasChildren = node.Children.Count > 0 || node.Files.Count > 0,
        Icon = NodeOps.DirIconKind(node),
        RepExePath = SpaceAnalyzer.RepresentativeExe(node)?.FullPath
    };

    private IEnumerable<DirNode> SortDirs(IEnumerable<DirNode> dirs)
    {
        return (_sort, _sortDesc) switch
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

    /// <summary>点表头排序：同键翻转、新键默认降序（名称升序），与 WPF 版一致。返回新排序状态。</summary>
    public (string Key, bool Desc) ClickSort(string key)
    {
        if (!Enum.TryParse<TreeSortKey>(key, ignoreCase: true, out var k)) return (SortKey, SortDesc);
        if (k == _sort) _sortDesc = !_sortDesc;
        else { _sort = k; _sortDesc = k != TreeSortKey.Name; }
        return (SortKey, SortDesc);
    }

    /// <summary>
    /// 子目录行（只回目录）。直属文件不再经虚拟节点进树（v0.2.8 改直展）：
    /// 前端展开目录时另走 LocalFilesOf 拿直属文件清单，在渲染层按当前排序键
    /// 与子目录行同列混排——文件行 Pct 与目录行同一分母（本目录 TotalSize），
    /// 子目录% ＋ 各文件% 恰好 100，账面照旧对平。
    /// </summary>
    public List<DirDto> ChildrenDtos(DirNode node)
        => SortDirs(node.Children).Select(c => DirDtoOf(c)).ToList();

    private static FileDto FileDtoOf(FileNode f, double pct) => new()
    {
        Name = f.Name,
        Path = f.FullPath,
        SizeText = Format.Bytes(f.Size),
        Size = f.Size,
        AllocText = Format.Bytes(f.Allocated),
        Allocated = f.Allocated,
        TimeText = f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
        TimeVal = f.LastWriteUtc.Ticks,
        Ext = f.Extension,
        Icon = NodeOps.FileIconKind(f.Extension),
        Pct = pct,
        TypeName = Loc.FileTypeName(SpaceAnalyzer.TypeNameOf(f.Extension))
    };

    /// <summary>某目录的直属文件清单（v0.2.8 树内直展的数据来源）：按大小降序，
    /// Pct 以本目录总量为分母——与同级目录行同一分母，前端混排后可对平账。</summary>
    /// <summary>F34（v0.3.8.1）：支持「按大小排序后前 limit 个＋总数」——旧口径直属
    /// 文件全量回传（单目录几万个文件时桥接一次搬整表 JSON，前端实际只展前
    /// FILE_LIMIT 个）。limit&lt;=0 = 全量（前端点「显示全部」时才拉）。</summary>
    public (List<FileDto> Items, int Total) LocalFilesOf(DirNode node, int limit = 0)
    {
        var sorted = node.Files.OrderByDescending(f => f.Size);
        var taken = limit > 0 ? sorted.Take(limit) : sorted;
        return (taken.Select(f => FileDtoOf(f, node.TotalSize > 0 ? f.Size * 100.0 / node.TotalSize : 0)).ToList(),
                node.Files.Count);
    }

    public DirNode? FindDir(string path)
    {
        if (Result == null) return null;
        _dirLookup ??= Result.Root.AllDirs().ToDictionary(d => d.FullPath, StringComparer.OrdinalIgnoreCase);
        return _dirLookup.TryGetValue(PathSafety.Normalize(path), out var n) ? n : null;
    }

    public FileNode? FindFile(string path)
    {
        var np = PathSafety.Normalize(path);
        var parentPath = ParentPathOf(np);
        if (parentPath == null) return null;
        var parent = FindDir(parentPath);
        return parent?.Files.FirstOrDefault(f => string.Equals(f.FullPath, np, StringComparison.OrdinalIgnoreCase));
    }

    public NodeTarget? TargetOf(string path, bool isDir)
    {
        if (isDir) { var d = FindDir(path); return d == null ? null : NodeTarget.Of(d); }
        var f = FindFile(path);
        return f == null
            ? new NodeTarget { FullPath = PathSafety.Normalize(path), Name = Path.GetFileName(path), IsDir = false }
            : NodeTarget.Of(f);
    }

    public bool SetCurrent(string path)
    {
        var node = FindDir(path);
        if (node == null) return false;
        Current = node;
        return true;
    }

    /// <summary>返回上级：有父级回父级；在盘根下钻点则回盘根（与 WPF 版 Up_Click 一致）。</summary>
    public bool GoUp()
    {
        if (Current?.Parent != null) { Current = Current.Parent; return true; }
        if (Current != null && DriveRoot != null && Current != DriveRoot) { Current = DriveRoot; return true; }
        return false;
    }

    public bool CanGoUp => Current?.Parent != null || (Current != null && DriveRoot != null && Current != DriveRoot);

    // ---------------- 文件榜 / 扩展名统计 ----------------

    public (List<FileDto> Rows, string Note) Files(bool bigOnly, string? extFilter)
    {
        if (Result == null) return (new(), "");
        long threshold = bigOnly ? WebState.Settings.BigFileThresholdMB * 1024 * 1024 : 0;
        var files = Result.TopFiles.Where(f => f.Size >= threshold);
        if (extFilter != null) files = files.Where(f => string.Equals(f.Extension, extFilter, StringComparison.OrdinalIgnoreCase));
        var rows = files.Select(f => FileDtoOf(f, 0)).ToList();
        var note = $"共 {rows.Count} 个文件（{(IsDriveRoot ? "全盘" : "本次分析")}最大的 1000 个之内）" +
                   (extFilter != null ? $"，已按扩展名 {(extFilter.Length == 0 ? "(无)" : extFilter)} 过滤（点扩展名统计可过滤，再点同一行取消）" : "");
        return (rows, note);
    }

    public List<ExtDto> ExtStats()
    {
        if (Result == null) return new();
        return Result.Extensions.Select(s => new ExtDto
        {
            Ext = string.IsNullOrEmpty(s.Extension) ? "(无)" : s.Extension,
            ExtKey = s.Extension,
            TypeName = Loc.FileTypeName(s.TypeName),
            Count = s.FileCount,
            SizeText = Format.Bytes(s.Size),
            Size = s.Size,
            PercentText = $"{s.Percent:F1}",
            Percent = s.Percent,
            Color = ExtPalette.For(s.Extension, s.ColorHex)
        }).ToList();
    }

    // ---------------- Treemap ----------------

    private sealed class AggregateTag { public required int Count { get; init; } }

    private Dictionary<DirNode, Dictionary<string, long>> ExtTotals
        => _extTotals ??= Result == null
            ? new Dictionary<DirNode, Dictionary<string, long>>()
            : SpaceAnalyzer.BuildExtensionTotals(Result.Root);

    private string DominantColor(DirNode dir)
    {
        if (!ExtTotals.TryGetValue(dir, out var totals) || totals.Count == 0) return "#a9a9a9";
        var best = SpaceAnalyzer.DominantExtension(totals);
        return best != null && _extColors.TryGetValue(best, out var c) ? c : "#a9a9a9";
    }

    private double PctOfCurrent(long size)
        => Current != null && Current.TotalSize > 0 ? size * 100.0 / Current.TotalSize : 0;

    public List<TreemapItemDto> Treemap(double w, double h, string? selectedPath)
    {
        var output = new List<TreemapItemDto>();
        if (Current == null || w < 10 || h < 10) return output;
        var merged = new List<(string Key, long Size, object? Tag)>();
        foreach (var c in Current.Children) merged.Add((c.FullPath, c.TotalSize, c));
        foreach (var f in Current.Files) merged.Add((f.FullPath, f.Size, f));
        merged.Sort((a, b) => b.Size.CompareTo(a.Size));
        var inputs = merged.Take(80).ToList();
        var rest = merged.Skip(80).ToList();
        if (rest.Count > 0)
            inputs.Add(($"其他 {rest.Count} 项", rest.Sum(x => x.Size), new AggregateTag { Count = rest.Count }));

        foreach (var item in CleanerEngine.Treemap.Layout(inputs, 0, 0, w, h))
        {
            string colorHex, label;
            bool isDir = false, isAggregate = item.Tag is AggregateTag;
            if (item.Tag is DirNode dn) { colorHex = DominantColor(dn); label = dn.Name; isDir = true; }
            else if (item.Tag is FileNode fn) { colorHex = _extColors.TryGetValue(fn.Extension, out var c) ? c : "#a9a9a9"; label = fn.Name; }
            else if (isAggregate) { colorHex = "#6E7B8B"; label = item.Key; }
            else continue;
            output.Add(new TreemapItemDto
            {
                Key = item.Key,
                Label = label,
                Size = item.Size,
                SizeText = Format.Bytes(item.Size),
                Pct = PctOfCurrent(item.Size),
                Color = colorHex,
                IsDir = isDir,
                IsAggregate = isAggregate,
                Selected = !isAggregate && selectedPath != null &&
                           string.Equals(item.Key, selectedPath, StringComparison.OrdinalIgnoreCase),
                X = item.Rect.X, Y = item.Rect.Y, W = item.Rect.W, H = item.Rect.H
            });
        }
        return output;
    }

    // ---------------- 打开 ----------------

    public (bool Ok, string? Error) OpenNode(NodeTarget t)
    {
        if (t.IsDir && t.Dir != null) { Current = t.Dir; return (true, null); }
        try { Process.Start(new ProcessStartInfo(t.FullPath) { UseShellExecute = true }); return (true, null); }
        catch (Exception ex) { return (false, HumanError.Wrap("打开失败", ex)); }
    }

    // ---------------- 重命名 ----------------

    public sealed record OpResult(bool Ok, string? Error = null, string? NewPath = null, bool RemovedFromModel = false);

    public OpResult Rename(string path, bool isDir, string newName)
    {
        var t = TargetOf(path, isDir);
        if (t == null) return new OpResult(false, "该项已不在当前分析结果里，重新扫描后列表会更新。");
        if (NodeOps.IsProtected(t.FullPath, t.IsDir, out var reason))
            return new OpResult(false, $"不能重命名：{reason}");
        bool exists = t.IsDir ? Directory.Exists(t.FullPath) : File.Exists(t.FullPath);
        if (!exists)
        {
            RemoveFromModel(t);
            RefreshDerived();
            return new OpResult(false, "该项已不存在（可能已被其它程序移动或删除），已从列表中同步移除。", RemovedFromModel: true);
        }
        if (!NodeOps.ValidateNewName(newName, out var verr)) return new OpResult(false, verr);
        if (string.Equals(newName, t.Name, StringComparison.Ordinal)) return new OpResult(true, NewPath: t.FullPath);
        var parentPath = Path.GetDirectoryName(t.FullPath);
        if (parentPath == null) return new OpResult(false, "无法确定父目录。");
        var newPath = Path.Combine(parentPath, newName);
        if (File.Exists(newPath) || Directory.Exists(newPath))
            return new OpResult(false, $"重命名失败：同目录下已存在「{newName}」。");
        if (PathSafety.IsBlacklisted(newPath, out var r2))
            return new OpResult(false, $"不能改成这个名字：{r2}");
        try
        {
            if (t.IsDir) Directory.Move(t.FullPath, newPath);
            else File.Move(t.FullPath, newPath);
        }
        catch (Exception ex) { return new OpResult(false, HumanError.Wrap("重命名失败", ex)); }
        if (t.Dir != null) RenameDirInModel(t.Dir, newName, newPath);
        else if (t.File != null) { t.File.Name = newName; t.File.FullPath = PathSafety.Normalize(newPath); }
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "rename",
            Summary = $"空间分析重命名：{t.FullPath} → {newName}"
        });
        RefreshDerived();
        return new OpResult(true, NewPath: PathSafety.Normalize(newPath));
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

    // ---------------- 删除（两段：预览 → 确认执行） ----------------

    public sealed class PendingDelete
    {
        public required NodeTarget Target { get; init; }
        public required List<FileHit> Hits { get; init; }
        public required SkipStats Skips { get; init; }
        public required long Total { get; init; }
    }

    private PendingDelete? _pending;
    private string? _pendingToken;

    public sealed record DeletePreviewResult(bool Ok, string? Error = null, bool RemovedFromModel = false,
        string? Token = null, int Count = 0, long Total = 0, string Message = "");

    public DeletePreviewResult DeletePreview(string path, bool isDir)
    {
        var t = TargetOf(path, isDir);
        if (t == null) return new DeletePreviewResult(false, "该项已不在当前分析结果里，重新扫描后列表会更新。");
        if (NodeOps.IsProtected(t.FullPath, t.IsDir, out var reason))
            return new DeletePreviewResult(false, $"不能删除：{reason}");
        bool exists = t.IsDir ? Directory.Exists(t.FullPath) : File.Exists(t.FullPath);
        if (!exists)
        {
            RemoveFromModel(t);
            RefreshDerived();
            return new DeletePreviewResult(false, "该项已不存在（可能已被其它程序删除），已从列表中同步移除。", RemovedFromModel: true);
        }
        List<FileHit> hits;
        SkipStats skips;
        if (t.IsDir) (hits, skips) = Scanner.CollectTreeFiles(t.FullPath);
        else
        {
            // F1：文件本身是符号链接时，移走的会是它指向的真身——先解析最终
            // 路径复检，指向黑名单或解析不了的一律拒绝（目录目标已由 CollectTreeFiles 过闸）。
            if (Scanner.IsReparse(t.FullPath))
            {
                var final = PathSafety.GetFinalPath(t.FullPath);
                if (final == null || PathSafety.IsBlacklisted(final, out _))
                    return new DeletePreviewResult(false, "该文件是一个链接，其实际指向无法确认或命中黑名单保护，已拒绝删除。");
            }
            var fi = new FileInfo(t.FullPath);
            hits = new List<FileHit> { new() { Path = t.FullPath, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc } };
            skips = new SkipStats();
        }
        if (hits.Count == 0)
            return new DeletePreviewResult(false, Loc.T("该目标下没有可删除的文件（可能全是空目录，或文件都被年龄/黑名单等规则跳过了）。", "There are no deletable files under this target (it may be all empty folders, or every file was skipped by age/blacklist rules)."));
        long total = hits.Sum(h => h.Size);
        var msg = Loc.T($"将把 {hits.Count} 个文件（{Format.Bytes(total)}）移入极.后悔箱：\n{t.FullPath}\n\n极.后悔箱保留 {WebState.Settings.RetentionDays} 天，期间可在「极.后悔箱」页还原。", $"{hits.Count} file(s) ({Format.Bytes(total)}) will be moved to Ji Regret Box:\n{t.FullPath}\n\nJi Regret Box keeps them for {WebState.Settings.RetentionDays} days; you can restore them on the Ji Regret Box page.");
        var skipParts = new List<string>();
        if (skips.ReparseSkipped > 0) skipParts.Add(Loc.T($"链接 {skips.ReparseSkipped}", $"links {skips.ReparseSkipped}"));
        if (skips.Blacklisted > 0) skipParts.Add(Loc.T($"黑名单 {skips.Blacklisted}", $"blacklisted {skips.Blacklisted}"));
        if (skips.InUseOrDenied > 0) skipParts.Add(Loc.T($"占用/无权限 {skips.InUseOrDenied}", $"in use / no permission {skips.InUseOrDenied}"));
        if (skipParts.Count > 0) msg += Loc.T($"\n\n注：扫描时已跳过 {string.Join("、", skipParts)}，这些不会被删除。", $"\n\nNote: the scan skipped {string.Join(", ", skipParts)} — those will not be deleted.");
        _pending = new PendingDelete { Target = t, Hits = hits, Skips = skips, Total = total };
        _pendingToken = Guid.NewGuid().ToString("N");
        return new DeletePreviewResult(true, Token: _pendingToken, Count: hits.Count, Total: total, Message: msg);
    }

    public sealed record DeleteCommitResult(bool Ok, string? Error = null, int Moved = 0, int Failed = 0, List<string>? Errors = null);

    public DeleteCommitResult DeleteCommit(string token)
    {
        if (_pending == null || token != _pendingToken)
            return new DeleteCommitResult(false, Loc.T("删除确认已失效，请重新操作。", "This delete confirmation has expired — please start over."));
        var pending = _pending;
        _pending = null; _pendingToken = null;
        var t = pending.Target;
        var hits = pending.Hits;
        var batch = WebState.Quarantine.CreateBatch(Loc.T("空间分析手动删除", "Manual delete from Space analysis"));
        var outcome = WebState.Quarantine.MoveIn(batch, hits.Select(h => (h.Path, "manual.analysis", Loc.T("空间分析手动删除", "Manual delete from Space analysis"))));
        if (outcome.Moved == 0)
        {
            try { WebState.Quarantine.Purge(batch); } catch { }
            // 失败呈现与清理报告同口径（v0.2.0.4）：只给归类后的人话，原文只进日志
            StartupLog.RawCleanErrors(outcome.Errors);
            return new DeleteCommitResult(false, Loc.T("删除失败：", "Delete failed: ") + CleanErrorClassifier.Summarize(outcome.Errors));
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
        var sizeByPath = hits.ToDictionary(h => h.Path, h => h.Size, StringComparer.OrdinalIgnoreCase);
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "clean",
            Summary = $"空间分析手动删除：{t.FullPath}（{moved.Count} 个文件，{Format.Bytes(moved.Sum(p => sizeByPath.GetValueOrDefault(p)))}，已进极.后悔箱）",
            Bytes = pending.Total,
            BatchId = batch.BatchId
        });
        RefreshDerived();
        if (outcome.Errors.Count > 0) StartupLog.RawCleanErrors(outcome.Errors);
        return new DeleteCommitResult(true, Moved: outcome.Moved, Failed: outcome.Failed,
            Errors: outcome.Errors.Count == 0 ? new List<string>() : new List<string> { CleanErrorClassifier.Summarize(outcome.Errors) });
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

    // ---------------- 送去清理 ----------------

    public OpResult SendToClean(string path, bool isDir)
    {
        if (PathSafety.IsBlacklisted(path, out var reason))
            return new OpResult(false, $"该路径在黑名单内，不能清理：{reason}");
        List<FileHit> hits;
        if (isDir)
        {
            var (files, _) = Scanner.CollectTreeFiles(path);
            hits = files;
        }
        else
        {
            if (!File.Exists(path))
                return new OpResult(false, "该文件已不存在（可能已被其它程序删除），重新扫描后列表会更新。");
            var fi = new FileInfo(path);
            hits = new List<FileHit> { new() { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc } };
        }
        if (hits.Count == 0) return new OpResult(false, "该目标下没有可清理的文件。");
        var rule = new CleanRule
        {
            Id = "manual.analysis", Name = Loc.T("手动选择（来自空间分析）", "Manually selected (from Space analysis)"), Group = Loc.T("手动清理", "Manual"), Tier = Tier.Two,
            DefaultChecked = true, Description = Loc.T("在空间分析里手动挑出的文件/目录，照常走确认流程、先进极.后悔箱。", "Files/folders you picked by hand in Space analysis; they go through the usual confirmation flow and land in the Ji Regret Box first."),
            Cost = Loc.T("请确认这些文件确实不再需要。", "Please make sure these files are really no longer needed.")
        };
        var item = new ItemScanResult { Rule = rule };
        item.Files.AddRange(hits);
        // F18（v0.3.8.1）：先清掉上一次的同 Id 送清项——旧口径只 Insert 不清旧，
        // 历次送清以同一个 ruleId 叠在 LastScan 里，clean.execute 按 ruleId 集合
        // 匹配会把历次的全捞出来一并执行（用户这次只挑了 A，上次的 B 也跟着清）。
        // 与 AiService.SendUserFilesToClean 的 RemoveAll 口径对齐。
        WebState.LastScan.RemoveAll(i => i.Rule.Id == "manual.analysis");
        WebState.LastScan.Insert(0, item);
        return new OpResult(true);
    }

    // ---------------- 导出（AI 可读报告，v0.2.3 升级，取代旧纯文本报告） ----------------

    /// <summary>
    /// 导出一份给 AI 看的 Markdown 占用报告：用户离线导出后丢给任意 AI（网页版
    /// ChatGPT/DeepSeek 等，不需要 API Key）就能分析。报告头自带现成的中文提问
    /// 模板（含「游戏装在 C 盘」的典型场景：请 AI 把游戏本体与真垃圾分开说）；
    /// 正文是结构化数据：磁盘概况、Top 文件夹（含占比）、Top 大文件
    /// （路径/大小/修改时间）、扩展名 Top 统计、口径注记。
    /// redact=true 时路径里的 Windows 用户名统一换成占位符（引擎 RedactUserPaths）。
    /// </summary>
    public void ExportTo(string fileName, bool redact)
    {
        if (Result == null) return;
        File.WriteAllText(fileName, BuildAiReport(redact));
    }

    /// <summary>当前分析根是否为整盘根（C:\ 形态）。自定义文件夹根（v0.3.2）时报告与榜单文案换口径。</summary>
    private bool IsDriveRoot
    {
        get
        {
            var root = Path.GetPathRoot(PathSafety.Normalize(Drive));
            return root != null && string.Equals(PathSafety.Normalize(Drive).TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
    }

    public string BuildAiReport(bool redact)
    {
        var r = Result!;
        var root = r.Root;
        // 容量走探活缓存（v0.3.7.8；.7.7 是同步直读＋try 包裹）：分析完
        // 盘被拔掉/掉线时导出报告不许跟着死、更不许垫付冷探活——缓存
        // 有结算用结算，没有就按「没读到」出报告，概况行自动省略容量
        // 数字；同时后台补一轮探活，下次导出多半就有数了。
        bool driveOk = false;
        long total = 0, free = 0;
        var facts = DriveProbeHub.Facts(Path.GetPathRoot(Drive) ?? Drive);
        if (facts is { HasFacts: true } && facts.Facts.IsReady && facts.Facts.TotalBytes > 0)
        {
            total = facts.Facts.TotalBytes; free = facts.Facts.FreeBytes; driveOk = true;
        }
        DriveProbeHub.RequestRefresh();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Loc.T("# 我的电脑磁盘占用报告（请 AI 帮我分析）", "# My computer disk usage report (please analyze it for me, AI)"));
        sb.AppendLine();
        sb.AppendLine(IsDriveRoot
            ? Loc.T("这是我的 C 盘占用报告，请帮我分析空间被什么占了、哪些能安全清理。要求：", "This is my C: drive usage report. Please analyze what is taking up the space and what can be cleaned safely. Requirements:")
            : Loc.T("这是我电脑上一个文件夹的占用报告，请帮我分析空间被什么占了、哪些能安全清理。要求：", "This is a folder usage report from my computer. Please analyze what is taking up the space and what can be cleaned safely. Requirements:"));
        sb.AppendLine(Loc.T("1. 先说清空间主要被哪几类东西占了，占比多少；", "1. First explain which kinds of things take up most of the space and their shares;"));
        sb.AppendLine(Loc.T("2. 再把东西分成三档给我：「能安全清理」「先问清楚再动」「绝对不要手删」，每一档说明原因和正确的清理方式；", "2. Then sort everything into three tiers for me: 'Safe to clean', 'Ask me first', 'Never delete by hand' — for each tier explain why and give the correct way to clean;"));
        sb.AppendLine(Loc.T("3. 我的游戏可能装在 C 盘，单个游戏几十上百 GB 很常见：如果看到游戏文件夹，请把「游戏本体」和真垃圾分开说——游戏本体我会通过游戏平台（如 Steam）卸载或迁移到其他盘，不用手删，也别把游戏本体算进「可清理」里。", "3. My games may be installed on C: and a single game taking tens or hundreds of GB is normal: if you see game folders, separate 'the game itself' from real junk — I uninstall or move games through the platform (e.g. Steam), never by hand, and do not count game installs as cleanable."));
        sb.AppendLine();
        sb.AppendLine(Loc.T("（以下为报告正文，由清理工具「极清」导出。大小口径为文件实际字节数，不是磁盘分配大小。）", "(The report below was exported by the cleanup tool JiQing. Sizes are actual file bytes, not allocated disk space.)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T("## 磁盘概况", "## Disk overview"));
        if (IsDriveRoot) sb.AppendLine(Loc.T($"- 分析的盘：{Drive}", $"- Drive analyzed: {Drive}"));
        else
        {
            sb.AppendLine(Loc.T($"- 分析的文件夹：{Drive}", $"- Folder analyzed: {Drive}"));
            sb.AppendLine(Loc.T($"- 所在盘：{Path.GetPathRoot(PathSafety.Normalize(Drive))}（下面的容量数字是这块盘的）", $"- On drive: {Path.GetPathRoot(PathSafety.Normalize(Drive))} (the capacity numbers below are for this drive)"));
        }
        if (driveOk)
        {
            sb.AppendLine(Loc.T($"- 磁盘总容量：{Format.Bytes(total)}；已用：{Format.Bytes(total - free)}；可用：{Format.Bytes(free)}", $"- Total capacity: {Format.Bytes(total)}; used: {Format.Bytes(total - free)}; free: {Format.Bytes(free)}"));
        }
        sb.AppendLine(Loc.T($"- 本次扫描统计：共 {root.FileCount} 个文件、{root.DirCount} 个文件夹，文件合计 {Format.Bytes(root.TotalSize)}", $"- This scan counted {root.FileCount} files and {root.DirCount} folders, totaling {Format.Bytes(root.TotalSize)}"));
        sb.AppendLine(Loc.T($"- 扫描方式：{(r.Route == AnalysisRoute.Mft ? "直读 NTFS MFT（精确）" : "目录遍历（回落方式，个别系统目录可能无权限、未计入）")}；耗时 {r.Elapsed.TotalSeconds:F1} 秒", $"- Scan method: {(r.Route == AnalysisRoute.Mft ? "direct NTFS MFT read (exact)" : "folder walk (fallback; some system folders may lack permission and be left out)")}; took {r.Elapsed.TotalSeconds:F1}s"));
        sb.AppendLine(Loc.T($"- 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm}", $"- Exported at: {DateTime.Now:yyyy-MM-dd HH:mm}"));
        if (redact) sb.AppendLine(Loc.T("- 隐私处理：路径中的 Windows 用户名已替换为 <用户>。", "- Privacy: the Windows user name in paths was replaced with <user>."));
        sb.AppendLine();
        sb.AppendLine(Loc.T("## 占用最大的文件夹（Top 30，按大小排序）", "## Largest folders (Top 30, by size)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T("| 文件夹 | 大小 | 占扫描总量 % |", "| Folder | Size | % of scanned total |"));
        sb.AppendLine("|---|---|---|");
        foreach (var d in root.AllDirs().Where(d => !ReferenceEquals(d, root)).OrderByDescending(d => d.TotalSize).Take(30))
        {
            double pct = root.TotalSize > 0 ? d.TotalSize * 100.0 / root.TotalSize : 0;
            sb.AppendLine($"| {d.FullPath} | {Format.Bytes(d.TotalSize)} | {pct:F1} |");
        }
        sb.AppendLine();
        sb.AppendLine(Loc.T("## 最大的文件（Top 50）", "## Largest files (Top 50)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T("| 文件 | 大小 | 修改时间 |", "| File | Size | Modified |"));
        sb.AppendLine("|---|---|---|");
        foreach (var f in r.TopFiles.Take(50))
        {
            var t = f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            sb.AppendLine($"| {f.FullPath} | {Format.Bytes(f.Size)} | {t} |");
        }
        // 身份识别附注（v0.3.16.0）：Top 50 里命中浏览器 File System 无名
        // 占用的逐个附身份卡——光给路径和大小，用户判断不了这是什么；
        // 站点归属/文件头格式/成因/正规清理口一并写清（口径同 DescribeBrowserFile）。
        var identities = new List<(FileNode File, BrowserIdentity Id)>();
        foreach (var f in r.TopFiles.Take(50))
        {
            var id = DescribeBrowserFile(f.FullPath);
            if (id != null) identities.Add((f, id));
        }
        if (identities.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("## 浏览器网页应用暂存（身份识别）", "## Browser web-app staging (identified)"));
            sb.AppendLine();
            sb.AppendLine(Loc.T("下面这些大文件位于浏览器的 File System 暂存区，没有文件名。极清已逐个做了身份识别（只读文件头与归属库，未改动任何文件）：", "The large files below sit in a browser's File System staging area and have no file names. JiQing identified each of them (read-only header and origins-store inspection; nothing was modified):"));
            foreach (var (f, id) in identities)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T($"### {f.FullPath}（{Format.Bytes(f.Size)}）", $"### {f.FullPath} ({Format.Bytes(f.Size)})"));
                foreach (var line in BrowserIdentityLines(id)) sb.AppendLine(line);
            }
        }
        sb.AppendLine();
        sb.AppendLine(Loc.T("## 按扩展名统计（Top 20）", "## By extension (Top 20)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T("| 扩展名 | 类型 | 总大小 | 占比 % | 文件数 |", "| Extension | Type | Total size | Share % | Files |"));
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var s in r.Extensions.Take(20))
            sb.AppendLine($"| {(string.IsNullOrEmpty(s.Extension) ? Loc.T("(无)", "(none)") : s.Extension)} | {Loc.FileTypeName(s.TypeName)} | {Format.Bytes(s.Size)} | {s.Percent:F1} | {s.FileCount} |");
        AppendResidueSection(sb);
        AppendCompareSection(sb);
        var text = sb.ToString();
        return redact ? SystemSpaceLogic.RedactUserPaths(text) : text;
    }

    /// <summary>
    /// 报告附已删残留摘要（v0.3.6）：有汇总才附。口径先说清：这是 NTFS 主
    /// 文件表里还没被复用的已删记录盘点，大小只统计记录里留有数字的部分，
    /// 未知部分单独报数——请 AI 解读时不许把已知部分当总量，更不许据此
    /// 建议任何针对残留的操作（系统会自行复用这些记录）。
    /// </summary>
    private void AppendResidueSection(System.Text.StringBuilder sb)
    {
        var s = Result?.DeletedResidue;
        if (s == null) return;
        sb.AppendLine();
        sb.AppendLine(Loc.T("## 已删文件残留（NTFS 记录盘点，只读统计）", "## Deleted-file residue (NTFS record census, read-only)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T($"- 残留条目：共 {s.TotalEntries} 条（文件 {s.FileCount}、文件夹 {s.DirCount}）", $"- Residue entries: {s.TotalEntries} in total ({s.FileCount} files, {s.DirCount} folders)"));
        sb.AppendLine(Loc.T($"- 其中记录里留有大小的合计：{Format.Bytes(s.KnownSizeBytes)}；另有 {s.UnknownSizeCount} 个文件大小未知，不在合计内", $"- Entries whose records still carry a size total {Format.Bytes(s.KnownSizeBytes)}; another {s.UnknownSizeCount} files have unknown sizes and are not in that total"));
        sb.AppendLine(Loc.T("- 说明：文件删除后，NTFS 主文件表里的记录不会立刻消失，名字与大小还留着，直到被新文件复用——上面就是这批残留的盘点。它们占的记录空间由系统自行复用，不需要、也没有提供任何处理入口。", "- Note: after a file is deleted, its record in the NTFS master file table does not vanish at once — the name and size stay until a new file reuses the record. The census above counts that residue. The record space is reused by the system on its own; no action is needed and none is offered."));
        if (s.TopDirs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("| 所在文件夹 | 已删文件数 | 已知大小合计 |", "| Folder | Deleted files | Known size total |"));
            sb.AppendLine("|---|---|---|");
            foreach (var d in s.TopDirs)
                sb.AppendLine($"| {d.DirPath} | {d.FileCount} | {Format.Bytes(d.KnownSizeBytes)} |");
        }
    }

    /// <summary>
    /// 报告尾附对比摘要（v0.2.5）：有上一份快照才附——涨得最多的文件夹/文件
    /// 各 Top 10、缩得最多的文件夹 Top 5，两份快照日期写明；两次路线不同时
    /// 注记一句。路径照常走 BuildAiReport 末尾的统一脱敏，不在这里单独处理。
    /// </summary>
    private void AppendCompareSection(System.Text.StringBuilder sb)
    {
        if (PreviousSnapshot == null || CurrentSnapshot == null) return;
        var cmp = SnapshotDiff.Compare(PreviousSnapshot, CurrentSnapshot);
        sb.AppendLine();
        sb.AppendLine(Loc.T($"## 与上次分析对比（{LocalTimeText(PreviousSnapshot.TimeUtc)} → {LocalTimeText(CurrentSnapshot.TimeUtc)}）", $"## Compared with the previous analysis ({LocalTimeText(PreviousSnapshot.TimeUtc)} → {LocalTimeText(CurrentSnapshot.TimeUtc)})"));
        sb.AppendLine();
        if (cmp.RouteChanged)
            sb.AppendLine(Loc.T($"（注：两次扫描方式不同，上次是{RouteName(PreviousSnapshot.Route)}、这次是{RouteName(CurrentSnapshot.Route)}，个别系统目录的数字可能有出入。）", $"(Note: the two scans used different methods — previous: {RouteName(PreviousSnapshot.Route)}, this time: {RouteName(CurrentSnapshot.Route)} — so a few system folders may differ slightly.)"));
        if (cmp.CaliberChanged)
            sb.AppendLine(Loc.T("（注：两次扫描的统计口径版本不同，这期对比仅供参考，数字对不齐不代表真的涨了。）", "(Note: the two scans used different counting calibers; treat this comparison as reference only — mismatched numbers do not mean things really grew.)"));
        sb.AppendLine(Loc.T("请结合这段对比帮我看看：这段时间什么在变大、涨势是否正常。", "Please use this comparison to tell me: what has been growing lately, and is the growth normal?"));
        var grewDirs = cmp.Dirs.Where(c => c.Delta > 0).Take(10).ToList();
        if (grewDirs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("### 涨得最多的文件夹（Top 10）", "### Fastest-growing folders (Top 10)"));
            sb.AppendLine();
            sb.AppendLine(Loc.T("| 文件夹 | 上次 | 这次 | 变化 |", "| Folder | Before | Now | Change |"));
            sb.AppendLine("|---|---|---|---|");
            foreach (var c in grewDirs)
                sb.AppendLine($"| {c.Path} | {(c.OldSize.HasValue ? Format.Bytes(c.OldSize.Value) : Loc.T("（无）", "(none)"))} | {Format.Bytes(c.NewSize ?? 0)} | +{Format.Bytes(c.Delta)} |");
        }
        var grewFiles = cmp.Files.Where(c => c.Delta > 0).Take(10).ToList();
        if (grewFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("### 涨得最多的文件（Top 10）", "### Fastest-growing files (Top 10)"));
            sb.AppendLine();
            sb.AppendLine(Loc.T("| 文件 | 上次 | 这次 | 变化 |", "| File | Before | Now | Change |"));
            sb.AppendLine("|---|---|---|---|");
            foreach (var c in grewFiles)
                sb.AppendLine($"| {c.Path} | {(c.OldSize.HasValue ? Format.Bytes(c.OldSize.Value) : Loc.T("（上次没上榜）", "(not ranked last time)"))} | {Format.Bytes(c.NewSize ?? 0)} | +{Format.Bytes(c.Delta)} |");
        }
        var shrankDirs = cmp.Dirs.Where(c => c.Delta < 0).OrderBy(c => c.Delta).Take(5).ToList();
        if (shrankDirs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Loc.T("### 缩得最多的文件夹（Top 5）", "### Fastest-shrinking folders (Top 5)"));
            sb.AppendLine();
            sb.AppendLine(Loc.T("| 文件夹 | 上次 | 这次 | 变化 |", "| Folder | Before | Now | Change |"));
            sb.AppendLine("|---|---|---|---|");
            foreach (var c in shrankDirs)
                sb.AppendLine($"| {c.Path} | {Format.Bytes(c.OldSize ?? 0)} | {(c.NewSize.HasValue ? Format.Bytes(c.NewSize.Value) : Loc.T("（已消失）", "(gone)"))} | −{Format.Bytes(Math.Abs(c.Delta))} |");
        }
        if (grewDirs.Count == 0 && grewFiles.Count == 0 && shrankDirs.Count == 0)
            sb.AppendLine(Loc.T("（两次之间，文件夹和大文件都没有大小变化。）", "(Between the two scans, no folder or large file changed size.)"));
    }

    // ---------------- 单项导出给 AI（v0.3.2） ----------------

    /// <summary>
    /// 单项报告落盘：分析树/大文件榜/直展文件行右键「导出给 AI 分析」——全盘
    /// 离线报告的单项版，给看不懂的单个文件/文件夹生成一份小报告，用户拿去
    /// 喂自己的 AI（不需要 Key；内置「问 AI」是另一条要 Key 的直问路）。
    /// 模板头与全盘报告同一套问法（三档要求＋游戏口径），正文只写这一项与
    /// 它的上下文；脱敏与全盘共用同一开关、同一 RedactUserPaths 收尾。
    /// </summary>
    public void ExportItemTo(string fileName, string path, bool isDir, bool redact)
    {
        if (Result == null) return;
        File.WriteAllText(fileName, BuildItemReport(path, isDir, redact));
    }

    public string BuildItemReport(string path, bool isDir, bool redact)
    {
        var r = Result!;
        var np = PathSafety.Normalize(path);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Loc.T("# 我的电脑磁盘占用报告（请 AI 帮我分析）", "# My computer disk usage report (please analyze it for me, AI)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T("这是我电脑上单个文件/文件夹的占用报告，请帮我分析它是什么、占这么多空间是否正常、能不能安全清理。要求：", "This is a usage report for a single file/folder on my computer. Please analyze what it is, whether its size is normal, and whether it can be cleaned safely. Requirements:"));
        sb.AppendLine(Loc.T("1. 先说清空间主要被哪几类东西占了，占比多少；", "1. First explain which kinds of things take up most of the space and their shares;"));
        sb.AppendLine(Loc.T("2. 再把东西分成三档给我：「能安全清理」「先问清楚再动」「绝对不要手删」，每一档说明原因和正确的清理方式；", "2. Then sort everything into three tiers for me: 'Safe to clean', 'Ask me first', 'Never delete by hand' — for each tier explain why and give the correct way to clean;"));
        sb.AppendLine(Loc.T("3. 我的游戏可能装在 C 盘，单个游戏几十上百 GB 很常见：如果看到游戏文件夹，请把「游戏本体」和真垃圾分开说——游戏本体我会通过游戏平台（如 Steam）卸载或迁移到其他盘，不用手删，也别把游戏本体算进「可清理」里。", "3. My games may be installed on C: and a single game taking tens or hundreds of GB is normal: if you see game folders, separate 'the game itself' from real junk — I uninstall or move games through the platform (e.g. Steam), never by hand, and do not count game installs as cleanable."));
        sb.AppendLine();
        sb.AppendLine(Loc.T("（以下为报告正文，由清理工具「极清」导出。大小口径为文件实际字节数，不是磁盘分配大小。）", "(The report below was exported by the cleanup tool JiQing. Sizes are actual file bytes, not allocated disk space.)"));
        sb.AppendLine();
        sb.AppendLine(Loc.T($"- 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm}；扫描方式：{(r.Route == AnalysisRoute.Mft ? "直读 NTFS MFT（精确）" : "目录遍历")}", $"- Exported at: {DateTime.Now:yyyy-MM-dd HH:mm}; scan method: {(r.Route == AnalysisRoute.Mft ? "direct NTFS MFT read (exact)" : "folder walk")}"));
        if (redact) sb.AppendLine(Loc.T("- 隐私处理：路径中的 Windows 用户名已替换为 <用户>。", "- Privacy: the Windows user name in paths was replaced with <user>."));
        sb.AppendLine();

        if (!isDir)
        {
            var f = FindFile(np) ?? throw new Exception(Loc.T("该文件已不在当前分析结果里，重新分析后再导出。", "This file is no longer in the current analysis result — re-analyze, then export."));
            var parent = FindDir(ParentPathOf(np) ?? Drive);
            sb.AppendLine(Loc.T("## 这一项（文件）", "## This item (file)"));
            sb.AppendLine();
            sb.AppendLine(Loc.T($"- 名称：{f.Name}", $"- Name: {f.Name}"));
            sb.AppendLine(Loc.T($"- 路径：{f.FullPath}", $"- Path: {f.FullPath}"));
            sb.AppendLine(Loc.T($"- 大小：{Format.Bytes(f.Size)}（分配 {Format.Bytes(f.Allocated)}）", $"- Size: {Format.Bytes(f.Size)} (allocated {Format.Bytes(f.Allocated)})"));
            sb.AppendLine(Loc.T($"- 类型：{(string.IsNullOrEmpty(f.Extension) ? "(无扩展名)" : f.Extension)}（{SpaceAnalyzer.TypeNameOf(f.Extension)}）", $"- Type: {(string.IsNullOrEmpty(f.Extension) ? "(no extension)" : f.Extension)} ({Loc.FileTypeName(SpaceAnalyzer.TypeNameOf(f.Extension))})"));
            sb.AppendLine(Loc.T($"- 修改时间：{(f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}", $"- Modified: {(f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}"));
            // 身份识别附注（v0.3.16.0）：命中浏览器 File System 无名占用时附身份卡。
            var browserId = DescribeBrowserFile(f.FullPath);
            if (browserId != null)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("## 身份识别（浏览器网页应用暂存）", "## Identity (browser web-app staging)"));
                sb.AppendLine();
                foreach (var line in BrowserIdentityLines(browserId)) sb.AppendLine(line);
            }
            if (parent != null)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("## 它所在的目录", "## Its containing folder"));
                sb.AppendLine();
                sb.AppendLine(Loc.T($"- 目录：{parent.FullPath}", $"- Folder: {parent.FullPath}"));
                sb.AppendLine(Loc.T($"- 目录总大小：{Format.Bytes(parent.TotalSize)}，共 {parent.FileCount} 个文件、{parent.DirCount} 个子文件夹", $"- Folder total: {Format.Bytes(parent.TotalSize)}, with {parent.FileCount} files and {parent.DirCount} subfolders"));
                double pct = parent.TotalSize > 0 ? f.Size * 100.0 / parent.TotalSize : 0;
                sb.AppendLine(Loc.T($"- 这个文件占该目录的 {pct:F1}%", $"- This file is {pct:F1}% of that folder"));
                var siblings = parent.Files.OrderByDescending(x => x.Size).Take(10).ToList();
                if (siblings.Count > 1)
                {
                    sb.AppendLine();
                    sb.AppendLine(Loc.T("### 同目录最大的文件（Top 10）", "### Largest files in the same folder (Top 10)"));
                    sb.AppendLine();
                    sb.AppendLine(Loc.T("| 文件 | 大小 |", "| File | Size |"));
                    sb.AppendLine("|---|---|");
                    foreach (var s in siblings)
                        sb.AppendLine($"| {s.Name} | {Format.Bytes(s.Size)} |");
                }
            }
        }
        else
        {
            var node = FindDir(np) ?? throw new Exception(Loc.T("该文件夹已不在当前分析结果里，重新分析后再导出。", "This folder is no longer in the current analysis result — re-analyze, then export."));
            sb.AppendLine(Loc.T("## 这一项（文件夹）", "## This item (folder)"));
            sb.AppendLine();
            sb.AppendLine(Loc.T($"- 路径：{node.FullPath}", $"- Path: {node.FullPath}"));
            sb.AppendLine(Loc.T($"- 总大小：{Format.Bytes(node.TotalSize)}（分配 {Format.Bytes(node.TotalAllocated)}）", $"- Total size: {Format.Bytes(node.TotalSize)} (allocated {Format.Bytes(node.TotalAllocated)})"));
            sb.AppendLine(Loc.T($"- 内容：{node.FileCount} 个文件、{node.DirCount} 个子文件夹", $"- Contents: {node.FileCount} files, {node.DirCount} subfolders"));
            sb.AppendLine(Loc.T($"- 修改时间：{(node.LastWriteUtc == DateTime.MinValue ? "" : node.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}", $"- Modified: {(node.LastWriteUtc == DateTime.MinValue ? "" : node.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}"));
            sb.AppendLine(ReferenceEquals(node, DriveRoot)
                ? Loc.T("- 它就是本次分析的根目录。", "- It is the root of this analysis.")
                : Loc.T($"- 占父目录的 {node.PercentOfParent:F1}%", $"- It is {node.PercentOfParent:F1}% of its parent folder"));
            sb.AppendLine();
            sb.AppendLine(Loc.T("## 子树概况", "## Subtree overview"));
            var kids = node.Children.OrderByDescending(c => c.TotalSize).Take(15).ToList();
            if (kids.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("### 一级子文件夹（Top 15，按大小）", "### Direct subfolders (Top 15, by size)"));
                sb.AppendLine();
                sb.AppendLine(Loc.T("| 文件夹 | 大小 | 占这一项 % |", "| Folder | Size | % of this item |"));
                sb.AppendLine("|---|---|---|");
                foreach (var c in kids)
                {
                    double pct = node.TotalSize > 0 ? c.TotalSize * 100.0 / node.TotalSize : 0;
                    sb.AppendLine($"| {c.Name} | {Format.Bytes(c.TotalSize)} | {pct:F1} |");
                }
            }
            var direct = SpaceAnalyzer.DirectFileTotals(node);
            if (direct.Count > 0)
            {
                double dpct = node.TotalSize > 0 ? direct.Size * 100.0 / node.TotalSize : 0;
                sb.AppendLine();
                sb.AppendLine(Loc.T($"- 直属文件（不在子文件夹里的）：{direct.Count} 个，共 {Format.Bytes(direct.Size)}，占这一项的 {dpct:F1}%", $"- Direct files (not in subfolders): {direct.Count}, totaling {Format.Bytes(direct.Size)}, {dpct:F1}% of this item"));
            }
            var topFiles = node.AllFiles().OrderByDescending(x => x.Size).Take(20).ToList();
            if (topFiles.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("### 最大的文件（Top 20，含子文件夹内）", "### Largest files (Top 20, including in subfolders)"));
                sb.AppendLine();
                sb.AppendLine(Loc.T("| 文件 | 大小 | 修改时间 |", "| File | Size | Modified |"));
                sb.AppendLine("|---|---|---|");
                foreach (var f in topFiles)
                {
                    var t = f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    sb.AppendLine($"| {f.FullPath} | {Format.Bytes(f.Size)} | {t} |");
                }
            }
            var extAgg = node.AllFiles().GroupBy(x => x.Extension)
                .Select(g => (Ext: g.Key, Count: g.Count(), Size: g.Sum(x => x.Size)))
                .OrderByDescending(x => x.Size).Take(10).ToList();
            if (extAgg.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("### 扩展名构成（Top 10）", "### Extension breakdown (Top 10)"));
                sb.AppendLine();
                sb.AppendLine(Loc.T("| 扩展名 | 类型 | 总大小 | 文件数 |", "| Extension | Type | Total size | Files |"));
                sb.AppendLine("|---|---|---|---|");
                foreach (var e in extAgg)
                    sb.AppendLine($"| {(string.IsNullOrEmpty(e.Ext) ? Loc.T("(无)", "(none)") : e.Ext)} | {Loc.FileTypeName(SpaceAnalyzer.TypeNameOf(e.Ext))} | {Format.Bytes(e.Size)} | {e.Count} |");
            }
        }
        var text = sb.ToString();
        return redact ? SystemSpaceLogic.RedactUserPaths(text) : text;
    }

    // ---------------- 模型同步（删除/改名后父链重算与派生数据刷新） ----------------

    private static string? ParentPathOf(string normalizedPath)
    {
        var idx = normalizedPath.LastIndexOf('\\');
        if (idx < 0) return null;
        if (idx == 2 && normalizedPath[1] == ':') return normalizedPath[..3];
        return normalizedPath[..idx];
    }

    private void RemoveFilesFromModel(List<string> paths)
    {
        if (Result == null || paths.Count == 0) return;
        var lookup = Result.Root.AllDirs().ToDictionary(d => d.FullPath, StringComparer.OrdinalIgnoreCase);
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
            // LastWriteUtc 是目录自身的修改时间（扫描时从其 MFT 记录取得），重算总量时保持不动，
            // 不再取子树最新文件时间（旧口径会让目录时间漂移成最近一次内容变更/扫描时刻）。
            foreach (var c in node.Children)
                c.PercentOfParent = size > 0 ? c.TotalSize * 100.0 / size : 0;
            node = node.Parent;
        }
    }

    public bool IsInTree(DirNode node)
    {
        var top = node;
        while (top.Parent != null)
        {
            if (!top.Parent.Children.Contains(top)) return false;
            top = top.Parent;
        }
        return DriveRoot != null && ReferenceEquals(top, DriveRoot);
    }

    // ---------------- 浏览器 File System 无名占用：身份识别（v0.3.16.0） ----------------

    /// <summary>身份卡数据：归属浏览器/配置、大小、最后写入、文件头格式、
    /// ZIP 首条目、Origins 库里读到的站点、该浏览器 File System 总量。
    /// 全部只读采集；读头/读库失败一律容错降级（浏览器正占用着文件是常态）。</summary>
    public sealed record BrowserIdentity(
        string Browser, string Profile, string Path, long Size, DateTime LastWriteUtc,
        string FormatKey, string? ZipFirstEntry, List<string> Origins, long FileSystemTotal);

    /// <summary>路径命中浏览器 File System 模式才返回身份卡，否则 null。
    /// 大小/时间优先取分析模型（扫描口径），模型里没有再现查文件系统。</summary>
    public BrowserIdentity? DescribeBrowserFile(string path)
    {
        var m = BrowserFileId.MatchPath(path);
        if (m == null) return null;
        var np = PathSafety.Normalize(path);
        long size = 0; var when = DateTime.MinValue;
        var node = FindFile(np);
        if (node != null) { size = node.Size; when = node.LastWriteUtc; }
        else
        {
            try { var fi = new FileInfo(path); if (fi.Exists) { size = fi.Length; when = fi.LastWriteTimeUtc; } } catch { }
        }
        string formatKey = "unknown"; string? firstEntry = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[65536];
            int read = 0, n;
            while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0) read += n;
            if (read > 0)
            {
                var sniff = BrowserFileId.SniffHead(buf.AsSpan(0, read));
                formatKey = sniff.Format; firstEntry = sniff.ZipFirstEntry;
            }
        }
        catch { /* 浏览器占用中/无权限：格式认不出就认不出，不许连累整张卡 */ }
        var origins = new List<string>();
        try
        {
            var originsDir = Path.Combine(m.FileSystemRoot, "Origins");
            if (Directory.Exists(originsDir))
            {
                var bytes = new List<byte>();
                foreach (var f in Directory.EnumerateFiles(originsDir))
                {
                    if (bytes.Count > 4 * 1024 * 1024) break;
                    try
                    {
                        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var buf = new byte[65536];
                        int n;
                        while (bytes.Count < 4 * 1024 * 1024 && (n = fs.Read(buf, 0, buf.Length)) > 0)
                        { for (int i = 0; i < n && bytes.Count < 4 * 1024 * 1024; i++) bytes.Add(buf[i]); }
                    }
                    catch { }
                }
                origins = BrowserFileId.ExtractOrigins(bytes.ToArray());
            }
        }
        catch { }
        long fsTotal = 0;
        var fsNode = FindDir(PathSafety.Normalize(m.FileSystemRoot));
        if (fsNode != null) fsTotal = fsNode.TotalSize;
        return new BrowserIdentity(m.Browser, m.Profile, path, size, when, formatKey, firstEntry, origins, fsTotal);
    }

    /// <summary>文件头格式键 → 人话（身份卡与报告共用一份口径）。</summary>
    public static string BrowserFormatText(string formatKey) => formatKey switch
    {
        "zip" => Loc.T("ZIP 压缩包", "ZIP archive"),
        "video" => Loc.T("视频文件（MP4 类容器）", "Video file (MP4-style container)"),
        "pdf" => Loc.T("PDF 文档", "PDF document"),
        "rar" => Loc.T("RAR 压缩包", "RAR archive"),
        "7z" => Loc.T("7z 压缩包", "7z archive"),
        "gzip" => Loc.T("gzip 压缩数据", "gzip-compressed data"),
        "zstd" => Loc.T("zstd 压缩数据", "zstd-compressed data"),
        "png" => Loc.T("PNG 图片", "PNG image"),
        "jpeg" => Loc.T("JPEG 图片", "JPEG image"),
        "gif" => Loc.T("GIF 图片", "GIF image"),
        "webp" => Loc.T("WebP 图片", "WebP image"),
        "sqlite" => Loc.T("SQLite 数据库", "SQLite database"),
        "exe" => Loc.T("Windows 程序文件", "Windows program file"),
        "text" => Loc.T("纯文本", "Plain text"),
        _ => Loc.T("认不出（没有已知文件头特征）", "Unknown (no known file-header signature)"),
    };

    /// <summary>成因白话：身份卡与 AI 报告共用。</summary>
    public static string BrowserFsCauseText() => Loc.T(
        "这是网页应用通过浏览器的 File System 接口在本机暂存的数据：网站把文件先存到这里（下载暂存、离线数据、编辑中的工程等），用完本该自己回收，有些就一直留下了。它没有文件名，是因为这套存储按编号管理、不按文件名。",
        "This is data a web app staged on this PC through the browser's File System API: sites park files here (download staging, offline data, in-progress projects) and are supposed to reclaim them afterwards — some never do. It has no file name because this storage is managed by numbers, not names.");

    /// <summary>按站点清理指路：只指浏览器内正规入口，极清永不代删。</summary>
    public static string BrowserFsGuidanceText(string browser) => browser switch
    {
        "Microsoft Edge" => Loc.T("要清请在 Edge 里按站点清：地址栏输入 edge://settings/content/all，按大小排序找到对应站点，点进去选「删除数据」；或打开 设置 → 隐私、搜索和服务 → 清除浏览数据。只清这一个站点的，别的网站登录状态不受影响。", "Clear it per-site inside Edge: type edge://settings/content/all in the address bar, sort by size, open the site and choose Delete data; or use Settings → Privacy, search, and services → Clear browsing data. Clearing one site leaves other sites' sign-ins alone."),
        "Google Chrome" => Loc.T("要清请在 Chrome 里按站点清：地址栏输入 chrome://settings/content/all，按大小排序找到对应站点，点进去选「删除数据」；或打开 设置 → 隐私和安全 → 第三方 Cookie → 查看所有站点数据和权限。只清这一个站点的，别的网站登录状态不受影响。", "Clear it per-site inside Chrome: type chrome://settings/content/all in the address bar, sort by size, open the site and choose Delete data; or use Settings → Privacy and security → Third-party cookies → See all site data and permissions. Clearing one site leaves other sites' sign-ins alone."),
        _ => Loc.T("要清请在浏览器里按站点清：打开 设置 → 隐私和安全 → 站点数据（各浏览器叫法略有不同），按大小排序找到对应站点，清除它的数据。只清这一个站点的，别的网站登录状态不受影响。", "Clear it per-site inside the browser: open Settings → Privacy and security → Site data (names vary slightly), sort by size, find the site and clear its data. Clearing one site leaves other sites' sign-ins alone."),
    };

    /// <summary>身份卡 → 报告行（整盘报告与单项报告共用；报告末尾统一脱敏）。</summary>
    public static List<string> BrowserIdentityLines(BrowserIdentity id)
    {
        var lines = new List<string>
        {
            Loc.T($"- 归属浏览器：{id.Browser}（配置 {id.Profile}）", $"- Browser: {id.Browser} (profile {id.Profile})"),
            Loc.T($"- 文件头识别：{BrowserFormatText(id.FormatKey)}", $"- File-header identification: {BrowserFormatText(id.FormatKey)}"),
        };
        if (id.ZipFirstEntry != null)
            lines.Add(Loc.T($"- 压缩包内第一个文件：{id.ZipFirstEntry}", $"- First entry inside the archive: {id.ZipFirstEntry}"));
        if (id.Origins.Count > 0)
            lines.Add(Loc.T($"- 这台浏览器登记过的站点（从归属库读到）：{string.Join("、", id.Origins.Take(10))}", $"- Sites this browser has on record (read from the origins store): {string.Join(", ", id.Origins.Take(10))}"));
        if (id.FileSystemTotal > 0)
            lines.Add(Loc.T($"- 该浏览器 File System 暂存总量：{Format.Bytes(id.FileSystemTotal)}", $"- This browser's total File System staging: {Format.Bytes(id.FileSystemTotal)}"));
        lines.Add(Loc.T($"- 成因：{BrowserFsCauseText()}", $"- Why it exists: {BrowserFsCauseText()}"));
        lines.Add(Loc.T($"- 处理：极清对这类文件只报告、不提供删除入口（里面可能混着你的在线文档工程、网盘暂存等网页应用文件）。{BrowserFsGuidanceText(id.Browser)}", $"- Handling: JiQing only reports these files and offers no delete entry (online-document projects, netdisk staging and other web-app files can be mixed in). {BrowserFsGuidanceText(id.Browser)}"));
        return lines;
    }

    /// <summary>模型变更后：派生数据（扩展名统计/Top 文件/配色）重算，与 WPF 版 RefreshAfterModelChange 等价。</summary>
    public void RefreshDerived()
    {
        if (Result == null) return;
        _extTotals = null;
        _dirLookup = null;
        Result.Extensions.Clear();
        Result.Extensions.AddRange(SpaceAnalyzer.BuildExtensionStats(Result.Root));
        Result.TopFiles.Clear();
        Result.TopFiles.AddRange(Result.Root.AllFiles().OrderByDescending(f => f.Size).Take(1000));
        ExtPalette.Reset(Result.Extensions);
        _extColors = Result.Extensions.ToDictionary(
            s => s.Extension, s => ExtPalette.For(s.Extension, s.ColorHex), StringComparer.OrdinalIgnoreCase);
        if (Current != null && !IsInTree(Current)) Current = DriveRoot;
    }
}
