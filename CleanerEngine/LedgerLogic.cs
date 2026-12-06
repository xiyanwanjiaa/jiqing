namespace CleanerEngine;

/// <summary>
/// 空间对账单（v0.3.8，B1）：评论区头号困惑是「文件夹全加起来只有总占用
/// 一半，剩下一半去哪了」——所有工具都只给「谁大」，没人给「总账对不对
/// 得上、看不见的都是谁」。本文件是纯组装逻辑：宿主把各路实测喂进来
/// （盘容量/可用、分析树、卷影存储实测、根目录系统文件、已删残留），
/// 这里拆账、算差额、给每一行配「这是什么/能不能动」的人话裁定。
/// 全程只读，零删除风险；读不到的量如实标未知，绝不编数凑账。
/// </summary>
public sealed class LedgerInputs
{
    /// <summary>盘总容量与可用字节（宿主探活口径）；HasCapacity=false 时整单只出扫描侧拆解、不下差额结论。</summary>
    public long CapacityBytes { get; set; }
    public long FreeBytes { get; set; }
    public bool HasCapacity { get; set; }
    /// <summary>分析树根的分配口径合计（Root.TotalAllocated）——与「已用」对账要用分配口径，逻辑口径会漏掉簇对齐。</summary>
    public long ScanAllocatedBytes { get; set; }
    /// <summary>一级目录（名/全路径/分配字节），含 SVI 节点（宿主按树原样给，SVI 在这里被单独拎出来成行）。</summary>
    public List<(string Name, string Path, long Allocated)> TopDirs { get; set; } = new();
    /// <summary>SVI（System Volume Information）节点在扫描内的分配字节；遍历路线读不进去时为 0。</summary>
    public long SviScanBytes { get; set; }
    /// <summary>WMI 读到的该卷卷影存储已用；null = 没读到（权限不足/WMI 异常），账上回落扫描口径并注明。</summary>
    public long? SviRealBytes { get; set; }
    /// <summary>根目录直属文件（名/分配字节）：休眠/页面/交换三大系统文件在这里被拎出来单独成行。</summary>
    public List<(string Name, long Allocated)> RootFiles { get; set; } = new();
    /// <summary>已删残留盘点（仅整盘 MFT 路线有）：只作参考行——空间其实已释放，不计入已用拆解。</summary>
    public bool HasDeletedData { get; set; }
    public long DeletedKnownBytes { get; set; }
    public int DeletedUnknownCount { get; set; }
    public bool IsMftRoute { get; set; }
}

public enum LedgerLineKind { Dir, OtherDirs, Svi, Hiberfil, Pagefile, Swapfile, RootOtherFiles, DeletedReference }

public sealed class LedgerLine
{
    public required LedgerLineKind Kind { get; init; }
    public required string Label { get; init; }
    public required long Bytes { get; init; }
    /// <summary>这是什么（人话）。</summary>
    public required string What { get; init; }
    /// <summary>能不能动（人话裁定）。</summary>
    public required string Verdict { get; init; }
    /// <summary>参考行不计入「已解释」合计（如已删残留：空间已释放，只是记录还在）。</summary>
    public bool IsReference { get; init; }
}

public enum LedgerDiffVerdict { Balanced, Minor, Large, Unknown }

public sealed class LedgerResult
{
    public bool HasCapacity { get; set; }
    public long UsedBytes { get; set; }
    /// <summary>拆解各行（不含参考行）的合计。</summary>
    public long ExplainedBytes { get; set; }
    /// <summary>已用 − 已解释；可为负（扫描期间文件变化、口径差都可能让它小幅为负）。</summary>
    public long DiffBytes { get; set; }
    public LedgerDiffVerdict DiffVerdict { get; set; }
    public List<LedgerLine> Lines { get; } = new();
}

/// <summary>对账组装（纯函数，可测）。账面恒等式：已解释 = 扫描合计 − SVI 扫描口径 + SVI 实测口径。</summary>
public static class LedgerLogic
{
    /// <summary>SVI 顶层目录的规范名（大小写不敏感比较）。</summary>
    public const string SviDirName = "System Volume Information";

    public static LedgerResult Build(LedgerInputs inp)
    {
        var result = new LedgerResult { HasCapacity = inp.HasCapacity };
        long sviEffective = inp.SviRealBytes ?? inp.SviScanBytes;

        // ---- 一级目录：SVI 拎出单独成行，其余按大小取前 8，尾巴合并 ----
        var dirs = inp.TopDirs
            .Where(d => !string.Equals(d.Name, SviDirName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.Allocated).ToList();
        foreach (var d in dirs.Take(8))
        {
            result.Lines.Add(new LedgerLine
            {
                Kind = LedgerLineKind.Dir, Label = d.Name, Bytes = d.Allocated,
                What = "普通文件夹，空间分析里能逐层打开看。",
                Verdict = "能不能动看里面装的是什么，用空间分析点开逐项看，或导出报告问 AI。"
            });
        }
        var rest = dirs.Skip(8).ToList();
        if (rest.Count > 0)
        {
            result.Lines.Add(new LedgerLine
            {
                Kind = LedgerLineKind.OtherDirs, Label = $"其余 {rest.Count} 个顶层文件夹", Bytes = rest.Sum(d => d.Allocated),
                What = "单个都不大的一批顶层文件夹合计。",
                Verdict = "同上，逐个在空间分析里看。"
            });
        }

        // ---- SVI 单独成行 ----
        if (sviEffective > 0 || inp.SviScanBytes > 0)
        {
            bool fromWmi = inp.SviRealBytes.HasValue;
            result.Lines.Add(new LedgerLine
            {
                Kind = LedgerLineKind.Svi, Label = "卷影存储（还原点等）", Bytes = sviEffective,
                What = fromWmi
                    ? "System Volume Information 里的卷影存储：系统还原点、以前版本和备份软件的卷影副本都在里面。这个数是按系统卷影存储的实测记的（文件夹本身受系统保护，普通扫描看不进去）。"
                    : "System Volume Information 里的卷影存储：系统还原点、以前版本和备份软件的卷影副本都在里面。",
                Verdict = "别手删这个文件夹。要清还原点去「系统空间」页，用系统官方接口删；卷影总量与上限也在那页看。"
            });
        }

        // ---- 根目录系统文件三件套 + 其余散文件 ----
        long rootRest = 0;
        foreach (var (name, alloc) in inp.RootFiles)
        {
            if (name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase))
            {
                result.Lines.Add(new LedgerLine
                {
                    Kind = LedgerLineKind.Hiberfil, Label = "休眠文件 hiberfil.sys", Bytes = alloc,
                    What = "休眠时把内存内容存盘的文件，大小和内存成比例；快速启动也靠它。",
                    Verdict = "不用休眠可以关：去「系统空间」页关掉休眠就没了（快速启动会一起关）。别手删，删了系统还会重建。"
                });
            }
            else if (name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase))
            {
                result.Lines.Add(new LedgerLine
                {
                    Kind = LedgerLineKind.Pagefile, Label = "页面文件 pagefile.sys", Bytes = alloc,
                    What = "内存不够时拿磁盘顶上的虚拟内存文件，系统运行时一直占着。",
                    Verdict = "不能全关（至少留一个盘有）。想腾空间去「系统空间」页改小或移到别的盘，改完重启生效。"
                });
            }
            else if (name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))
            {
                result.Lines.Add(new LedgerLine
                {
                    Kind = LedgerLineKind.Swapfile, Label = "交换文件 swapfile.sys", Bytes = alloc,
                    What = "给商店应用用的小型交换文件，系统自己管。",
                    Verdict = "不用管它，动不了也不值得动。"
                });
            }
            else rootRest += alloc;
        }
        if (rootRest > 0)
        {
            result.Lines.Add(new LedgerLine
            {
                Kind = LedgerLineKind.RootOtherFiles, Label = "根目录其他文件", Bytes = rootRest,
                What = "直接躺在盘根目录下的零散文件合计。",
                Verdict = "在空间分析的根目录里能逐个看到，拿不准就别动。"
            });
        }

        // ---- 已删残留：参考行，不计入合计 ----
        if (inp.HasDeletedData)
        {
            result.Lines.Add(new LedgerLine
            {
                Kind = LedgerLineKind.DeletedReference, Label = "已删文件残留记录（参考）", Bytes = inp.DeletedKnownBytes,
                What = "文件删掉后在主文件表（MFT）里还没被复用的记录，留有大小的合计" +
                       (inp.DeletedUnknownCount > 0 ? $"；另有 {inp.DeletedUnknownCount} 个大小未知。" : "。"),
                Verdict = "这些空间其实已经释放了，不占已用——记录由系统自己复用，不用处理。删了文件可用空间没立刻变大，通常是别的原因（看差额行）。",
                IsReference = true
            });
        }

        // ---- 合计与差额 ----
        result.ExplainedBytes = inp.ScanAllocatedBytes - inp.SviScanBytes + sviEffective;
        if (inp.HasCapacity && inp.CapacityBytes > 0)
        {
            result.UsedBytes = Math.Max(0, inp.CapacityBytes - inp.FreeBytes);
            result.DiffBytes = result.UsedBytes - result.ExplainedBytes;
            long abs = Math.Abs(result.DiffBytes);
            long balanced = Math.Max((long)(inp.CapacityBytes * 0.02), 512L * 1024 * 1024);
            long minor = Math.Max((long)(inp.CapacityBytes * 0.05), 2L * 1024 * 1024 * 1024);
            result.DiffVerdict = abs <= balanced ? LedgerDiffVerdict.Balanced
                : abs <= minor ? LedgerDiffVerdict.Minor
                : LedgerDiffVerdict.Large;
        }
        else
        {
            result.DiffVerdict = LedgerDiffVerdict.Unknown;
        }
        return result;
    }

    /// <summary>差额行的人话说明（界面与导出共用同一口径）。</summary>
    public static string DiffExplanation(LedgerResult r)
    {
        return r.DiffVerdict switch
        {
            LedgerDiffVerdict.Balanced =>
                "差额很小，账对得上。剩下的零头是 NTFS 元数据（主文件表、日志等，普通扫描看不见）、簇对齐和扫描期间文件增减，属于正常范围。",
            LedgerDiffVerdict.Minor =>
                "差额不大，一般是 NTFS 元数据（主文件表、日志）、系统保留区和扫描期间文件增减叠加的。先按上面的大头逐项看，真要较真可以管理员身份重跑一次分析（直读 MFT 的口径更贴）。",
            LedgerDiffVerdict.Large =>
                "差额偏大，常见原因：这次是目录遍历路线（系统目录没权限、没算进去，管理员身份重跑分析走直读 MFT 会贴得多）；或者有程序正占着已删除的文件不放（重启后会释放）；也可能卷影存储刚涨过。逐项核对上面的大头，再管理员重跑一次分析对账。",
            _ => "这次没读到盘的容量与可用空间（设备可能未就绪），只给出扫描侧的拆解，不下差额结论。"
        };
    }
}
