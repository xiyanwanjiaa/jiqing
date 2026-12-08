using System.Globalization;
using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 「系统空间」功能的纯逻辑（v0.2.3）：页面文件配置的解析/组装、DISM 分析输出的
/// 解析、联网搜索 URL 的构建。全部无副作用、可离线断言；真正的注册表读写、
/// powercfg/DISM 进程调用在宿主 SystemSpace 里，口径都以这里的函数为准。
/// 红线：这里只处理系统官方接口的数据格式（注册表 PagingFiles 多字符串、
/// DISM 文本输出），不涉及注册表清理、不碰驱动。
/// </summary>
public static class SystemSpaceLogic
{
    // ---------------- 页面文件（注册表 PagingFiles） ----------------

    /// <summary>一条页面文件配置：盘符（如 "C:"）、初始/最大 MB；0/0 = 系统托管。</summary>
    public sealed record PageFileEntry(string Drive, long InitialMB, long MaxMB)
    {
        public bool IsManaged => InitialMB == 0 && MaxMB == 0;
    }

    /// <summary>
    /// 解析 PagingFiles（REG_MULTI_SZ）的每一行："C:\pagefile.sys 1024 4096"。
    /// 数字缺失按 0/0（系统托管）；盘符取路径根并统一成 "C:" 形态；
    /// 解析不了的行跳过（不猜、不造数据）。
    /// </summary>
    public static List<PageFileEntry> ParsePageFileEntries(IEnumerable<string> rawLines)
    {
        var list = new List<PageFileEntry>();
        foreach (var raw in rawLines)
        {
            var line = (raw ?? "").Trim();
            if (line.Length == 0) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var drive = DriveOfPath(parts[0]);
            if (drive == null) continue;
            long init = 0, max = 0;
            if (parts.Length >= 2) long.TryParse(parts[1], out init);
            if (parts.Length >= 3) long.TryParse(parts[2], out max);
            if (init < 0) init = 0;
            if (max < 0) max = 0;
            list.Add(new PageFileEntry(drive, init, max));
        }
        return list;
    }

    /// <summary>"C:\pagefile.sys" → "C:"；相对路径/无盘符返回 null。</summary>
    public static string? DriveOfPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 2 || path[1] != ':') return null;
        return char.ToUpperInvariant(path[0]) + ":";
    }

    /// <summary>组装一行 PagingFiles："C:\pagefile.sys 1024 4096"（托管 = 0 0）。</summary>
    public static string FormatPageFileEntry(PageFileEntry e) => $"{e.Drive}\\pagefile.sys {e.InitialMB} {e.MaxMB}";

    /// <summary>
    /// 一行原文的归属盘：先剥 NT 命名空间前缀再取盘符（"\??\C:\pagefile.sys"
    /// 归 C:）；取不到返回 null（这行到底是什么，本函数不猜）。
    /// B1（v0.3.23.0）：旧实现只剥 \\?\ 前缀，可注册表 PagingFiles 的真实
    /// 形态是 \??\（单反斜杠）——剥不掉，整行归属盘取不到、被当「解析不
    /// 了的行」；两种前缀都剥，注释与实现对齐。
    /// </summary>
    public static string? DriveOfRawLine(string rawLine)
    {
        var line = (rawLine ?? "").Trim();
        if (line.StartsWith(@"\??\", StringComparison.Ordinal)) line = line[4..];
        else if (line.StartsWith(@"\\?\", StringComparison.Ordinal)) line = line[4..];
        var first = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return first.Length == 0 ? null : DriveOfPath(first[0]);
    }

    /// <summary>
    /// F11（v0.3.8.1）：按「改动盘 → 新条目（null = 移除）」把改动并回 PagingFiles 原文行。
    /// 旧口径是「解析结果整体回写」——解析不了的行（\??\ 前缀、自定义文件名、路径带
    /// 空格）会被静默抹掉，用户改一个盘、无关盘的配置跟着消失。新口径逐行处置：
    /// 归属改动盘的行换成新条目（移除则整行丢弃）；其余行——包括解析不了的——
    /// 一律原文透传；改动盘在原文里没有对应行时，新条目追加到末尾。
    /// </summary>
    public static List<string> MergePagingFileLines(IEnumerable<string> rawLines, IReadOnlyDictionary<string, PageFileEntry?> changes)
    {
        var pending = new Dictionary<string, PageFileEntry?>(changes, StringComparer.OrdinalIgnoreCase);
        var outLines = new List<string>();
        foreach (var raw in rawLines)
        {
            var line = (raw ?? "").Trim();
            if (line.Length == 0) continue;
            var drive = DriveOfRawLine(line);
            if (drive != null && pending.TryGetValue(drive, out var replacement))
            {
                pending.Remove(drive);
                if (replacement != null) outLines.Add(FormatPageFileEntry(replacement));
                continue; // 移除：整行丢弃
            }
            outLines.Add(line); // 未改动的盘与读不懂的行：原文透传，一个字不改
        }
        foreach (var (drive, entry) in pending)
            if (entry != null) outLines.Add(FormatPageFileEntry(entry));
        return outLines;
    }

    /// <summary>自定义大小校验：初始 ≥1 MB、最大 ≥初始、上限 1TB（防单位误填）。</summary>
    public static bool ValidateCustomSize(long initialMB, long maxMB, out string error)
    {
        error = "";
        if (initialMB < 1) { error = "初始大小至少填 1 MB（想交给系统管就选「系统托管」）。"; return false; }
        if (maxMB < initialMB) { error = "最大大小不能小于初始大小。"; return false; }
        if (maxMB > 1024 * 1024) { error = "最大大小超过了 1 TB，多半是单位填错了（这里填的是 MB）。"; return false; }
        return true;
    }

    /// <summary>替换/新增某盘的条目（同盘旧条目被替换），返回新列表（不改入参）。</summary>
    public static List<PageFileEntry> SetEntry(IReadOnlyList<PageFileEntry> current, PageFileEntry entry)
    {
        var list = current.Where(e => !string.Equals(e.Drive, entry.Drive, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(entry);
        return list.OrderBy(e => e.Drive, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>移除某盘的条目，返回新列表（不改入参）。</summary>
    public static List<PageFileEntry> RemoveEntry(IReadOnlyList<PageFileEntry> current, string drive)
        => current.Where(e => !string.Equals(e.Drive, drive, StringComparison.OrdinalIgnoreCase)).ToList();

    // ---------------- DISM 组件存储分析输出解析 ----------------

    public sealed class DismAnalyzeInfo
    {
        public long? ActualSizeBytes { get; set; }
        public long? SharedSizeBytes { get; set; }
        public long? BackupSizeBytes { get; set; }
        public long? CacheSizeBytes { get; set; }
        public int? ReclaimablePackages { get; set; }
        public bool? CleanupRecommended { get; set; }
    }

    /// <summary>
    /// 解析 DISM /AnalyzeComponentStore 的输出。宿主调用时带 /English 强制英文，
    /// 这里英文为主、中文为兜底（用户在别处手动跑的中文输出也能读）；
    /// 读不到的字段留 null，绝不编数字。
    /// </summary>
    public static DismAnalyzeInfo ParseDismAnalyze(string output)
    {
        var info = new DismAnalyzeInfo();
        if (string.IsNullOrWhiteSpace(output)) return info;
        info.ActualSizeBytes = SizeAfter(output, "Actual Size of Component Store", "组件存储的实际大小");
        info.SharedSizeBytes = SizeAfter(output, "Shared with Windows", "与 Windows 共享");
        info.BackupSizeBytes = SizeAfter(output, "Backups and Disabled Features", "备份和禁用的功能");
        info.CacheSizeBytes = SizeAfter(output, "Cache and Temporary Data", "缓存和临时数据");
        var m = Regex.Match(output, @"(?:Number of Reclaimable Packages|可回收的程序包数)\s*[:：]\s*(\d+)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var n)) info.ReclaimablePackages = n;
        var r = Regex.Match(output, @"(?:Component Store Cleanup Recommended|建议清理组件存储)\s*[:：]\s*(Yes|No|是|否)");
        if (r.Success) info.CleanupRecommended = r.Groups[1].Value is "Yes" or "是";
        return info;
    }

    private static long? SizeAfter(string output, string enLabel, string zhLabel)
    {
        foreach (var label in new[] { enLabel, zhLabel })
        {
            var m = Regex.Match(output, Regex.Escape(label) + @"\s*[:：]\s*([\d,]+(?:\.\d+)?)\s*(GB|MB|KB|B)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var v = double.Parse(m.Groups[1].Value.Replace(",", ""), CultureInfo.InvariantCulture);
                var unit = m.Groups[2].Value.ToUpperInvariant();
                double mult = unit switch { "GB" => 1024d * 1024 * 1024, "MB" => 1024d * 1024, "KB" => 1024d, _ => 1d };
                return (long)(v * mult);
            }
        }
        return null;
    }

    // ---------------- 还原点 / 卷影副本（WMI 数据的纯逻辑） ----------------

    /// <summary>一个还原点（卷影副本）：WMI 的 ID 与创建时间（本机本地时间）。</summary>
    public sealed record ShadowCopyInfo(string Id, DateTime CreatedLocal);

    /// <summary>
    /// 还原点按时间从新到旧排序（同刻按 ID 字典序，保证结果确定）。
    /// 界面展示与「删旧留新」的保留判定都以这个顺序为准。
    /// </summary>
    public static List<ShadowCopyInfo> SortCopiesNewestFirst(IEnumerable<ShadowCopyInfo> copies)
        => copies.OrderByDescending(c => c.CreatedLocal)
                 .ThenBy(c => c.Id, StringComparer.Ordinal)
                 .ToList();

    /// <summary>
    /// 「删旧留新」要删掉的 ID：排序后除最新一个之外的全部。
    /// 0 或 1 个还原点时返回空（没什么可删，也不许把唯一的也删了）。
    /// </summary>
    public static List<string> SelectAllButNewestIds(IEnumerable<ShadowCopyInfo> copies)
    {
        var sorted = SortCopiesNewestFirst(copies);
        return sorted.Skip(1).Select(c => c.Id).ToList();
    }

    /// <summary>还原点创建时间显示文本："2026-12-06 07:30"（本地时间，24 小时制）。</summary>
    public static string FormatShadowTime(DateTime local)
        => local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    // ---------------- 卷影存储上限调整（v0.3.8，B3 SVI 总账配套） ----------------

    /// <summary>
    /// 卷影上限校验：至少 1 GB（vssadmin 的实际下限在 320 MB 量级，这里按
    /// 产品口径收紧到 1 GB——上限太小还原点形同虚设），且不许超过卷容量
    /// （防单位误填）。volumeBytes ≤ 0 表示宿主没读到容量，跳过上限校验。
    /// </summary>
    public static bool ValidateShadowMaxSize(long maxMB, long volumeBytes, out string error)
    {
        error = "";
        if (maxMB < 1024) { error = "上限至少设 1 GB：再小的话还原点存不下几个，系统保护等于白开。"; return false; }
        if (volumeBytes > 0 && maxMB * 1024L * 1024L > volumeBytes) { error = "上限比整个盘还大，多半是单位填错了（这里填的是 GB 对应的 MB 数）。"; return false; }
        return true;
    }

    /// <summary>
    /// 组装 vssadmin resize shadowstorage 的参数：/for 与 /on 同卷（本产品只
    /// 管存储与卷同盘的标准形态）、/maxsize 用 MB 整数。盘符入参是 "C:" 形态。
    /// 宿主只执行、不解析它的本地化输出（成败看退出码），与全产品口径一致。
    /// </summary>
    public static string BuildResizeShadowArgs(string drive, long maxMB)
        => $"resize shadowstorage /for={drive} /on={drive} /maxsize={maxMB}MB";

    // ---------------- 导出报告脱敏 ----------------

    /// <summary>
    /// 把文本里所有 `…\Users\&lt;用户名&gt;\…` 的用户名段换成占位符 `&lt;用户&gt;`
    /// （正斜杠形态同样处理），大小写不敏感。给 AI 看的导出报告用：路径结构
    /// 保留（AI 照样能判断这是什么目录），真实用户名不外发。
    /// `C:\Windows\…` 这类不含 Users 段的路径原样不动。
    /// </summary>
    public static string RedactUserPaths(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        // 用户名段的终止符必须含全角竖线「｜」：盘点导出行是「路径｜大小」同行
        // 排版，旧字符类不排除它、又只在空格处停，会把「｜7.25」连数字一起
        // 吞进用户名段（真机实证：一行只剩「C:\Users\<用户> GB」、数字没了）。
        var t = Regex.Replace(text, @"(\\Users\\)[^\\/:*?""<>|｜\s]+", "$1<用户>", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"(/Users/)[^/｜\s]+", "$1<用户>", RegexOptions.IgnoreCase);
        return t;
    }

    // ---------------- 联网搜索（只搜名字） ----------------

    /// <summary>
    /// 只取名字：去掉一切目录部分（\ 与 / 都算），绝不把完整路径/用户名带出去。
    /// 入参本身就是名字时原样返回（去首尾空白）。
    /// </summary>
    public static string NameOnly(string pathOrName)
    {
        var s = (pathOrName ?? "").Trim();
        int i = Math.Max(s.LastIndexOf('\\'), s.LastIndexOf('/'));
        if (i >= 0 && i < s.Length - 1) s = s[(i + 1)..];
        return s.Trim();
    }

    /// <summary>
    /// 构建搜索 URL：engine 只认 "baidu" / "bing" / "google"，其余返回 null；
    /// 查询词只用名字并做 URL 编码。名字为空返回 null。
    /// </summary>
    public static string? BuildSearchUrl(string engine, string pathOrName)
    {
        var name = NameOnly(pathOrName);
        if (name.Length == 0) return null;
        var q = Uri.EscapeDataString(name);
        return engine switch
        {
            "baidu" => "https://www.baidu.com/s?wd=" + q,
            "bing" => "https://www.bing.com/search?q=" + q,
            "google" => "https://www.google.com/search?q=" + q,
            _ => null
        };
    }
}
