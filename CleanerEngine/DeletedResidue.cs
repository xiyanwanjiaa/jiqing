namespace CleanerEngine;

/// <summary>
/// 一条已删文件的 MFT 残留记录（v0.3.6 残留全景，只读统计）。
/// 文件删掉后，NTFS 只是把它的 MFT 记录标成「未使用」——记录里的名字、
/// 所在目录、大小都还在，直到这条记录被新文件复用。极清借这个事实做
/// 只读盘点：看看盘上还躺着多少已删残留、大致多大、都在哪些目录。
/// 本功能纯报告：不提供任何针对这些残留的动作入口。
/// </summary>
public sealed class DeletedMftRecord
{
    public long RecordNumber { get; set; }
    public string Name { get; set; } = "";
    public long ParentRecord { get; set; }
    public bool IsDirectory { get; set; }
    /// <summary>记录里是否留有 $DATA 大小信息；没有（如驻留数据已被清、或本
    /// 来就是空记录）时如实标未知，不猜、不按 0 充数。</summary>
    public bool HasSize { get; set; }
    /// <summary>记录里留下的逻辑大小（字节）；HasSize=false 时无意义。</summary>
    public long Size { get; set; }
}

/// <summary>残留按所在目录的分布一行（只统计文件，不含目录本身）。</summary>
public sealed class DeletedResidueDirStat
{
    /// <summary>所在目录全路径；父链断裂（原目录记录已先被复用）时为占位文案。</summary>
    public string DirPath { get; set; } = "";
    public int FileCount { get; set; }
    /// <summary>该目录下已删文件「已知大小」的合计；未知大小的文件不计入。</summary>
    public long KnownSizeBytes { get; set; }
}

/// <summary>一个盘的已删残留汇总。</summary>
public sealed class DeletedResidueSummary
{
    public int TotalEntries { get; set; }
    public int FileCount { get; set; }
    public int DirCount { get; set; }
    /// <summary>已知大小合计（文件口径，目录不计大小）。</summary>
    public long KnownSizeBytes { get; set; }
    /// <summary>大小未知的已删文件数——汇总时必须与 KnownSizeBytes 并列展示，
    /// 不许拿已知部分冒充总量。</summary>
    public int UnknownSizeCount { get; set; }
    public List<DeletedResidueDirStat> TopDirs { get; } = new();
}

/// <summary>
/// 残留汇总（纯逻辑，可测）：活条目＋已删记录合成一张「记录号→(名, 父)」
/// 映射后拼路径——已删文件的父目录可能还活着、也可能同为已删记录，
/// 两边都查；父链断了的归入「原目录已不存在」一档，不丢弃、不编造路径。
/// 路径拼法与 MftParser.ToRawEntries 同口径（记录 5 = 卷根，深度上限 64）。
/// </summary>
public static class DeletedResidueAnalyzer
{
    /// <summary>父链拼不全时的分布占位名（原目录的记录已先于文件被系统复用）。</summary>
    public const string UnknownDirLabel = "（原目录已不存在）";

    public static DeletedResidueSummary Summarize(
        IReadOnlyList<MftEntry> live, IReadOnlyList<DeletedMftRecord> deleted, string rootPath, int topN = 15)
    {
        var summary = new DeletedResidueSummary { TotalEntries = deleted.Count };
        var map = new Dictionary<long, (string Name, long Parent)>();
        foreach (var e in live) map[e.RecordNumber] = (e.Name, e.ParentRecord);
        foreach (var d in deleted)
            if (!map.ContainsKey(d.RecordNumber)) map[d.RecordNumber] = (d.Name, d.ParentRecord);

        var root = PathSafety.Normalize(rootPath);
        var pathCache = new Dictionary<long, string?>();

        // 记录号 → 全路径；拼不全（父不在映射里/成环/超深）返回 null
        string? PathOf(long recNo, int depth)
        {
            if (recNo == 5) return root;
            if (pathCache.TryGetValue(recNo, out var cached)) return cached;
            string? result = null;
            if (depth <= 512 && map.TryGetValue(recNo, out var node) && node.Parent != recNo)
            {
                var pp = PathOf(node.Parent, depth + 1);
                if (pp != null) result = pp.TrimEnd('\\') + "\\" + node.Name;
            }
            // 只缓存成功结果：失败可能只是本次深度预算不够，换个起点未必失败
            if (result != null) pathCache[recNo] = result;
            return result;
        }

        var byDir = new Dictionary<string, DeletedResidueDirStat>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in deleted)
        {
            if (d.IsDirectory) { summary.DirCount++; continue; }
            summary.FileCount++;
            if (d.HasSize) summary.KnownSizeBytes += d.Size;
            else summary.UnknownSizeCount++;
            var dir = PathOf(d.ParentRecord, 0) ?? UnknownDirLabel;
            if (!byDir.TryGetValue(dir, out var stat))
                byDir[dir] = stat = new DeletedResidueDirStat { DirPath = dir };
            stat.FileCount++;
            if (d.HasSize) stat.KnownSizeBytes += d.Size;
        }
        summary.TopDirs.AddRange(byDir.Values
            .OrderByDescending(s => s.KnownSizeBytes)
            .ThenByDescending(s => s.FileCount)
            .Take(topN));
        return summary;
    }
}
