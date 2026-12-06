namespace CleanerEngine;

/// <summary>
/// 回涨榜（v0.3.8，B2）：「头天清完还有二十多个 G，第三天打开又红了」是
/// 评论区给所有清理工具的「治标不治本」判词。极清的快照基建（v0.2.5）已有，
/// 本文件补对比口径与原因标签：拿两次快照的净涨项排榜，逐项判回涨原因
/// （缓存重建/聊天回写/系统更新/还原点新建/休眠复活/录制回填/下载中转），
/// 每项给可执行处置。纯逻辑、可测；快照的存取在 AnalysisSnapshot。
/// </summary>
public enum RegrowthCause
{
    /// <summary>休眠文件被重新生成/变大：快速启动或厂商电源管理把休眠拉回来了。</summary>
    HibernateRestored,
    /// <summary>Windows 更新下载/组件存储回填。</summary>
    WindowsUpdate,
    /// <summary>卷影存储增长：还原点自动新建。</summary>
    ShadowCopyGrowth,
    /// <summary>聊天软件数据回写（缓存/媒体重新攒）。</summary>
    ChatRewrite,
    /// <summary>着色器/浏览器等缓存重建。</summary>
    CacheRebuild,
    /// <summary>游戏自动录制回填。</summary>
    GameRecording,
    /// <summary>启动器下载中转缓存膨胀。</summary>
    DownloadTransit,
    /// <summary>判不出明确原因的其他增长。</summary>
    Other
}

/// <summary>回涨原因分类（纯函数）：按路径特征判，顺序即优先级——先认系统文件与具体机制，再落通用缓存。</summary>
public static class RegrowthCauseClassifier
{
    public static RegrowthCause Classify(string path, bool isFile)
    {
        var p = (path ?? "").Replace('/', '\\');
        var lower = p.ToLowerInvariant();
        var name = lower.EndsWith('\\') ? "" : lower[(lower.LastIndexOf('\\') + 1)..];

        if (isFile && name == "hiberfil.sys") return RegrowthCause.HibernateRestored;
        if (lower.Contains("system volume information")) return RegrowthCause.ShadowCopyGrowth;
        if (lower.Contains(@"\windows\softwaredistribution\") || lower.Contains(@"\windows\winsxs\")
            || lower.EndsWith(@"\windows\softwaredistribution") || lower.EndsWith(@"\windows\winsxs"))
            return RegrowthCause.WindowsUpdate;
        if (lower.Contains("aclos") || lower.Contains("wonderfulvideos")) return RegrowthCause.GameRecording;
        if (lower.Contains(@"\steamapps\downloading\") || lower.Contains("vaultcache")
            || lower.EndsWith(@"\steamapps\downloading")) return RegrowthCause.DownloadTransit;
        if (lower.Contains(@"\tencent\wechat") || lower.Contains("wechat files") || lower.Contains(@"\tencent\qq")
            || lower.Contains(@"\tencent\tim") || lower.Contains("dingtalk") || lower.Contains("feishu")
            || lower.Contains(@"\tencent\wxwork") || lower.Contains("lark"))
            return RegrowthCause.ChatRewrite;
        foreach (var seg in new[] { "dxcache", "glcache", "gpucache", "shadercache", "d3dscache", "vkcache",
                                    "grshadercache", "cache", "code cache", "caches" })
        {
            if (lower.Split('\\').Contains(seg)) return RegrowthCause.CacheRebuild;
        }
        if (lower.Contains("shader")) return RegrowthCause.CacheRebuild;
        return RegrowthCause.Other;
    }

    /// <summary>原因的人话标签与可执行处置（界面与导出共用同一口径）。</summary>
    public static (string Label, string Advice) Describe(RegrowthCause cause) => cause switch
    {
        RegrowthCause.HibernateRestored => ("休眠被重新打开",
            "休眠文件又出现了：常见拉起者是「快速启动」和品牌电脑的电源管理软件（关了休眠它又给你开回来）。真不用休眠就去「系统空间」页再关一次，并把快速启动一起关掉、检查厂商电源管理里的休眠设置。"),
        RegrowthCause.WindowsUpdate => ("系统更新回填",
            "Windows 更新下载的安装包或组件存储涨了，属于正常回填；等更新装完、重启后，用「更新缓存」规则或系统空间页的组件存储清理收尾。"),
        RegrowthCause.ShadowCopyGrowth => ("还原点自动新建",
            "系统在更新或装软件时自动建了新还原点。嫌它涨得勤，去「系统空间」页看卷影总账，可以把卷影上限调到合理值。"),
        RegrowthCause.ChatRewrite => ("聊天软件回写",
            "聊天软件的缓存和媒体文件重新攒起来了，这是它的工作方式，清完还会涨。治本是在软件设置里改存储位置到其他盘，或定期用极清的聊天规则清。"),
        RegrowthCause.CacheRebuild => ("缓存重建",
            "着色器/网页这类缓存删了会被程序重新生成，涨回来是预期内的，不是没清干净。频繁重建的大头可以只清旧的、留最近在用的。"),
        RegrowthCause.GameRecording => ("游戏录制回填",
            "游戏的自动录制又在往这儿存高光视频。去游戏设置里把录制保存位置改到其他盘，或者关掉自动录制，比反复删更管用。"),
        RegrowthCause.DownloadTransit => ("下载中转",
            "启动器下载/解压的中转缓存：改库位置不影响它，下载高峰期涨得最快，下完会自己缩回去，不用专门处理。"),
        _ => ("其他增长",
            "没有命中已知的回涨机制。点开这一项看看里面是什么，拿不准就导出报告问 AI。")
    };
}

public sealed class RegrowthItem
{
    public required string Path { get; init; }
    public required long Delta { get; init; }
    public required bool IsFile { get; init; }
    public required RegrowthCause Cause { get; init; }
}

public sealed class RegrowthReport
{
    /// <summary>净涨项（目录＋文件混合榜），按涨幅降序，最多 30 条。</summary>
    public List<RegrowthItem> Items { get; } = new();
    public long TotalGrewBytes { get; set; }
    public long TotalShrankBytes { get; set; }
    /// <summary>休眠文件在基线里没有/更小、这次变大了——「休眠复活」单独点名。</summary>
    public bool HibernateRestored { get; set; }
}

/// <summary>回涨榜组装（纯函数）：输入 SnapshotDiff 的对比结果，输出带原因标签的涨幅榜。</summary>
public static class RegrowthAnalyzer
{
    public static RegrowthReport Build(SnapshotComparison cmp)
    {
        var report = new RegrowthReport();
        var items = new List<RegrowthItem>();
        void Collect(IReadOnlyList<SnapChange> changes, bool isFile)
        {
            foreach (var c in changes)
            {
                if (c.Delta > 0)
                {
                    report.TotalGrewBytes += c.Delta;
                    var cause = RegrowthCauseClassifier.Classify(c.Path, isFile);
                    if (cause == RegrowthCause.HibernateRestored) report.HibernateRestored = true;
                    items.Add(new RegrowthItem { Path = c.Path, Delta = c.Delta, IsFile = isFile, Cause = cause });
                }
                else report.TotalShrankBytes += -c.Delta;
            }
        }
        Collect(cmp.Dirs, isFile: false);
        Collect(cmp.Files, isFile: true);
        items.Sort((a, b) =>
        {
            int c = b.Delta.CompareTo(a.Delta);
            return c != 0 ? c : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });
        report.Items.AddRange(items.Take(30));
        return report;
    }
}
