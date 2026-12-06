using System.Text.Json;

namespace CleanerEngine;

/// <summary>
/// 空间分析快照（v0.2.5）：一次分析完成时把结果摘要落盘，下次分析同一盘时
/// 就能对比「谁长大了」。只存摘要不存全树：一级＋二级目录大小表、Top 大文件表、
/// 扩展名汇总——足够对比，又不让快照文件膨胀。格式带版本号，认不出/损坏的
/// 快照文件一律跳过，绝不拖累分析本身。
/// </summary>
public sealed class AnalysisSnapshot
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>
    /// 扫描口径版本（F15，v0.3.8.1）：Route 只区分 MFT/遍历，区分不了「同为 MFT
    /// 但大小拼合/计数口径变过」——v0.3.1 漏扫修复前后就是同 Route 两套口径，
    /// 直接对比会把漏扫的那部分全报成暴涨。本字段是扫描器语义版本：0 = 本字段
    /// 引入前落盘的老快照（口径无从证明，按未知对待）；此后每次扫描口径变更
    /// （拼合/计数/归属口径）必须把 CurrentCaliber +1。两份快照口径不同 →
    /// 对比降级为「仅供参考」，与 RouteChanged 同级提示。
    /// </summary>
    public const int CurrentCaliber = 1;
    public int Caliber { get; set; }

    /// <summary>盘根路径（归一化形态，如 C:\）。</summary>
    public string Drive { get; set; } = "";
    public DateTime TimeUtc { get; set; }
    /// <summary>扫描路线：Mft / Walk（AnalysisRoute 的名字）。两次口径不同时对比要注记。</summary>
    public string Route { get; set; } = "";
    public long TotalSize { get; set; }
    public int FileCount { get; set; }
    public int DirCount { get; set; }
    /// <summary>一级与二级目录（根的孩子＋孙子）的大小表。</summary>
    public List<SnapDir> Dirs { get; set; } = new();
    /// <summary>大文件榜（与 AnalysisResult.TopFiles 同一份，上限 1000）。</summary>
    public List<SnapFile> TopFiles { get; set; } = new();
    public List<SnapExt> Extensions { get; set; } = new();
}

public sealed class SnapDir
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
}

public sealed class SnapFile
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
}

public sealed class SnapExt
{
    public string Ext { get; set; } = "";
    public long Size { get; set; }
    public int Count { get; set; }
}

/// <summary>从一次分析结果摘出快照（纯函数，可测）。</summary>
public static class AnalysisSnapshotBuilder
{
    public static AnalysisSnapshot Build(AnalysisResult result, string drive, DateTime timeUtc)
    {
        var root = result.Root;
        var snap = new AnalysisSnapshot
        {
            Drive = PathSafety.Normalize(drive),
            TimeUtc = timeUtc,
            Caliber = AnalysisSnapshot.CurrentCaliber,
            Route = result.Route.ToString(),
            TotalSize = root.TotalSize,
            FileCount = root.FileCount,
            DirCount = root.DirCount
        };
        foreach (var l1 in root.Children)
        {
            snap.Dirs.Add(new SnapDir { Path = l1.FullPath, Size = l1.TotalSize });
            foreach (var l2 in l1.Children)
                snap.Dirs.Add(new SnapDir { Path = l2.FullPath, Size = l2.TotalSize });
        }
        foreach (var f in result.TopFiles)
            snap.TopFiles.Add(new SnapFile { Path = f.FullPath, Size = f.Size });
        foreach (var e in result.Extensions)
            snap.Extensions.Add(new SnapExt { Ext = e.Extension, Size = e.Size, Count = e.FileCount });
        return snap;
    }
}

public enum SnapChangeKind { Grew, Shrank, Added, Removed }

/// <summary>一条对比结果：OldSize/NewSize 为 null 表示那次没有它（新增/消失）。</summary>
public sealed class SnapChange
{
    public required string Path { get; init; }
    public long? OldSize { get; init; }
    public long? NewSize { get; init; }
    /// <summary>带符号净变化：涨为正、缩为负；新增＝+新大小，消失＝−旧大小。</summary>
    public required long Delta { get; init; }
    public required SnapChangeKind Kind { get; init; }
}

public sealed class SnapshotComparison
{
    public required AnalysisSnapshot Old { get; init; }
    public required AnalysisSnapshot New { get; init; }
    /// <summary>有变化的目录，按净增量降序（涨得最多在前，缩得最多在尾）。</summary>
    public required List<SnapChange> Dirs { get; init; }
    /// <summary>有变化的文件，同上排序。文件口径是两份大文件榜的交并：上次没上榜
    /// 不等于不存在，所以 Added 只表示「上次榜里没有它」。</summary>
    public required List<SnapChange> Files { get; init; }
    public bool RouteChanged => !string.Equals(Old.Route, New.Route, StringComparison.OrdinalIgnoreCase);
    /// <summary>扫描口径版本不同（F15）：含「老快照口径未知（0）vs 现行口径」。</summary>
    public bool CaliberChanged => Old.Caliber != New.Caliber;
}

/// <summary>两份快照的对比计算（纯函数，可测）。大小没变的项不进结果。</summary>
public static class SnapshotDiff
{
    public static SnapshotComparison Compare(AnalysisSnapshot oldS, AnalysisSnapshot newS)
    {
        return new SnapshotComparison
        {
            Old = oldS,
            New = newS,
            Dirs = DiffCore(oldS.Dirs.Select(d => (d.Path, d.Size)), newS.Dirs.Select(d => (d.Path, d.Size))),
            Files = DiffCore(oldS.TopFiles.Select(f => (f.Path, f.Size)), newS.TopFiles.Select(f => (f.Path, f.Size)))
        };
    }

    private static List<SnapChange> DiffCore(IEnumerable<(string Path, long Size)> oldItems, IEnumerable<(string Path, long Size)> newItems)
    {
        var oldMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (p, s) in oldItems) oldMap[p] = s;
        var newMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (p, s) in newItems) newMap[p] = s;

        var changes = new List<SnapChange>();
        foreach (var (p, ns) in newMap)
        {
            if (oldMap.TryGetValue(p, out var os))
            {
                long delta = ns - os;
                if (delta == 0) continue;
                changes.Add(new SnapChange
                {
                    Path = p, OldSize = os, NewSize = ns, Delta = delta,
                    Kind = delta > 0 ? SnapChangeKind.Grew : SnapChangeKind.Shrank
                });
            }
            else
            {
                changes.Add(new SnapChange { Path = p, OldSize = null, NewSize = ns, Delta = ns, Kind = SnapChangeKind.Added });
            }
        }
        foreach (var (p, os) in oldMap)
        {
            if (newMap.ContainsKey(p)) continue;
            changes.Add(new SnapChange { Path = p, OldSize = os, NewSize = null, Delta = -os, Kind = SnapChangeKind.Removed });
        }
        // 涨幅榜口径：净增量降序；同增量时这次更大的在前，再按路径定序保证结果稳定。
        changes.Sort((a, b) =>
        {
            int c = b.Delta.CompareTo(a.Delta);
            if (c != 0) return c;
            c = (b.NewSize ?? 0).CompareTo(a.NewSize ?? 0);
            if (c != 0) return c;
            return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });
        return changes;
    }
}

/// <summary>
/// 快照落盘：一个盘一个前缀（C-20251205-181500-123.json），文件名自带时间、
/// 字典序即时间序。每盘保留最近 MaxPerDrive 份，超了滚掉最旧的。
/// 只在分析完成时被调用一次——没有任何常驻/后台动作。
/// </summary>
public sealed class AnalysisSnapshotStore
{
    public const int MaxPerDrive = 12;

    private readonly string _dir;
    public AnalysisSnapshotStore(string dir) { _dir = dir; }
    public string DirectoryPath => _dir;

    /// <summary>
    /// 归档键：整盘根（C:\）沿用盘符大写字母；自定义文件夹根（v0.3.2）用
    /// 「F＋路径哈希前 8 位」——快照按根分存，自定义根与整盘、同盘的不同
    /// 文件夹之间互不混比。路径先规范化再转大写，大小写/斜杠写法不影响键。
    /// </summary>
    public static string DriveKeyOf(string drive)
    {
        var d = PathSafety.Normalize(drive ?? "");
        bool isDriveRoot = d.Length >= 2 && d[1] == ':' && (d.Length == 2 || (d.Length == 3 && d[2] == '\\'));
        if (isDriveRoot) return char.ToUpperInvariant(d[0]).ToString();
        if (d.Length >= 2 && d[1] == ':')
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(d.ToUpperInvariant()));
            return "F" + Convert.ToHexString(hash)[..8].ToLowerInvariant();
        }
        return "X";
    }

    public void Save(AnalysisSnapshot snap)
    {
        Directory.CreateDirectory(_dir);
        var key = DriveKeyOf(snap.Drive);
        var name = $"{key}-{snap.TimeUtc:yyyyMMdd-HHmmss-fff}.json";
        var finalPath = Path.Combine(_dir, name);
        var tmpPath = finalPath + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(snap));
        File.Move(tmpPath, finalPath, overwrite: true);
        Prune(key);
    }

    private void Prune(string key)
    {
        try
        {
            var files = Directory.EnumerateFiles(_dir, $"{key}-*.json")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var f in files.Skip(MaxPerDrive))
            {
                try { File.Delete(f); } catch { /* 删不掉就留着，下次再滚 */ }
            }
        }
        catch { /* 修剪失败不影响快照可用性 */ }
    }

    /// <summary>读某盘的全部快照（新→旧）。损坏/版本不认的文件跳过，不抛。</summary>
    public List<AnalysisSnapshot> LoadForDrive(string drive)
    {
        var key = DriveKeyOf(drive);
        var list = new List<AnalysisSnapshot>();
        if (!Directory.Exists(_dir)) return list;
        foreach (var f in Directory.EnumerateFiles(_dir, $"{key}-*.json"))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<AnalysisSnapshot>(File.ReadAllText(f));
                if (snap != null && snap.Version >= 1 && snap.Version <= AnalysisSnapshot.CurrentVersion)
                    list.Add(snap);
            }
            catch { /* 单份损坏跳过 */ }
        }
        list.Sort((a, b) => b.TimeUtc.CompareTo(a.TimeUtc));
        return list;
    }

    /// <summary>指定时刻之前最近的一份快照（就是「上次」）；没有返回 null。</summary>
    public AnalysisSnapshot? Previous(string drive, DateTime beforeUtc)
        => LoadForDrive(drive).FirstOrDefault(s => s.TimeUtc < beforeUtc);
}
