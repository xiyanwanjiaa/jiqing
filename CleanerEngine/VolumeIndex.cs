namespace CleanerEngine;

/// <summary>
/// 一卷的 MFT 快照索引（v0.3.24.0 扫描提速）：把整卷 $MFT 一次读出的
/// RawEntry 按「父目录 → 文件/子目录」分组，供 Scanner 直接查表收集，
/// 不再逐目录遍历磁盘。索引只是扫描加速层：口径与遍历路径逐项等价
/// （年龄/黑名单/链接跳过/KeepNewest 全在 Scanner 里同口径判定），且
/// 快照之后新建/改动的目录由 Scanner 在收集点回落遍历兜底；清理执行
/// 仍按真实文件复核（清理链本就不读索引）。
/// 键一律走 PathSafety.Normalize（Windows 形态），与 MFT 拼出的全路径
/// 同形；条目本体保留原始 FullPath 作命中路径。
/// </summary>
public sealed class VolumeIndex
{
    public string VolumeRoot { get; }
    public MftScanStats? Stats { get; }

    private readonly Dictionary<string, List<RawEntry>> _filesByDir = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<RawEntry>> _dirsByParent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _allDirs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyList<RawEntry> Empty = Array.Empty<RawEntry>();

    private VolumeIndex(string volumeRoot, MftScanStats? stats)
    {
        VolumeRoot = volumeRoot;
        Stats = stats;
        _allDirs.Add(Key(volumeRoot));
    }

    private static string Key(string path) => PathSafety.Normalize(path);

    /// <summary>条目全路径 → 父目录键。盘符根（C:\）与共享根的父键保持根形，
    /// 与 Key(根路径) 对齐。</summary>
    private static string ParentKey(string fullPath)
    {
        var k = Key(fullPath);
        int idx = k.LastIndexOf('\\');
        if (idx < 0) return k;
        if (idx == 2 && k.Length > 2 && k[1] == ':') return k[..3]; // C:\ 盘根
        if (idx == 1 && k.StartsWith(@"\\")) return k; // \\srv\share 共享根本身无父
        return k[..idx];
    }

    public static VolumeIndex FromEntries(string volumeRoot, IEnumerable<RawEntry> entries, MftScanStats? stats = null)
    {
        var ix = new VolumeIndex(volumeRoot, stats);
        foreach (var e in entries)
        {
            var parent = ParentKey(e.FullPath);
            if (e.IsDir)
            {
                ix._allDirs.Add(Key(e.FullPath));
                if (!ix._dirsByParent.TryGetValue(parent, out var dl)) ix._dirsByParent[parent] = dl = new List<RawEntry>();
                dl.Add(e);
            }
            else
            {
                if (!ix._filesByDir.TryGetValue(parent, out var fl)) ix._filesByDir[parent] = fl = new List<RawEntry>();
                fl.Add(e);
            }
        }
        return ix;
    }

    /// <summary>快照里有没有这个目录（回落遍历的判定点）。</summary>
    public bool ContainsDir(string dir) => _allDirs.Contains(Key(dir));

    public IReadOnlyList<RawEntry> FilesIn(string dir)
        => _filesByDir.TryGetValue(Key(dir), out var l) ? l : Empty;

    public IReadOnlyList<RawEntry> DirsIn(string dir)
        => _dirsByParent.TryGetValue(Key(dir), out var l) ? l : Empty;

    /// <summary>
    /// 读整卷 $MFT 建索引；非 NTFS/无权限/读取失败/解析质量不过关 → null
    /// （调用方回落遍历）。质量闸（防「分段拼段漏读」类事故复发）：解析
    /// 成功数必须为正；坏签名＋USA 不符不得超过总槽数一成（且至少容忍
    /// 1024 个，健康卷尾部空槽不至于误杀）；父链断裂挂根的条目占比过高
    /// 说明父链不可信、位置归属会错，同样拒收整卷索引。
    /// ct 一路穿到区段/块读取循环（v0.3.7.7 口径），取消照常抛 OCE。
    /// </summary>
    public static VolumeIndex? TryBuild(string volumeRoot, CancellationToken ct)
    {
        var stats = new MftScanStats();
        List<RawEntry> entries;
        try { entries = NtfsMftVolumeReader.ReadDrive(volumeRoot, stats, ct: ct); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        if (stats.Parsed <= 0) return null;
        long bad = stats.BadSignature + stats.UsaMismatch;
        if (stats.TotalSlots > 0 && bad > Math.Max(1024, stats.TotalSlots / 10)) return null;
        if (stats.PathsHungToRoot > Math.Max(64, stats.Parsed / 20)) return null;
        return FromEntries(volumeRoot, entries, stats);
    }
}
