using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>特殊清理项的纯判定逻辑（IO 在上层，判定在这里，离线可测）。</summary>
public static class SpecialJudges
{
    // ---------- J1 无效快捷方式 ----------
    public enum DriveKind { Fixed, Removable, Network, Missing, Unknown }
    public enum ShortcutVerdict { Valid, Invalid, Exempt }

    /// <summary>
    /// 判定快捷方式是否无效。目标在未连接的移动盘/网络盘上一律豁免（Exempt），不误判。
    /// </summary>
    public static ShortcutVerdict JudgeShortcut(string? targetPath, Func<string, bool> exists, Func<string, DriveKind> driveKind)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return ShortcutVerdict.Exempt; // 无目标（如网址/特殊协议）不判
        var t = targetPath.Trim();
        if (t.StartsWith(@"\\")) return ShortcutVerdict.Exempt; // UNC 网络目标豁免
        if (!Regex.IsMatch(t, @"^[a-zA-Z]:\\")) return ShortcutVerdict.Exempt; // 非盘符路径（相对/环境式）不判
        var root = t[..3];
        var kind = driveKind(root);
        if (kind is DriveKind.Removable or DriveKind.Network or DriveKind.Missing or DriveKind.Unknown)
            return ShortcutVerdict.Exempt;
        return exists(t) ? ShortcutVerdict.Valid : ShortcutVerdict.Invalid;
    }

    // ---------- K2 程序旧版本目录 ----------
    private static readonly Regex VersionDirName = new(@"^\d+\.\d+\.\d+(\.\d+)?$", RegexOptions.Compiled);

    /// <summary>
    /// 给定某应用 Application 目录下的子目录（名 + 是否含主程序 exe），判定旧版本目录。
    /// 含 exe 的是当前版本；判定不了当前版本（无一含 exe）时返回空——宁可不列。
    /// </summary>
    public static List<string> JudgeOldVersionDirs(IEnumerable<(string Name, bool ContainsExe)> dirs)
    {
        var list = dirs.ToList();
        var current = list.Where(d => d.ContainsExe).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (current.Count == 0) return new List<string>();
        return list.Where(d => !d.ContainsExe && VersionDirName.IsMatch(d.Name)).Select(d => d.Name).ToList();
    }

    /// <summary>
    /// 剪映式版本目录判定（v0.3.4）：这类应用每代都是一整套完整程序（含 exe），
    /// 「含 exe＝现行」不成立，改为——目录名能解析成版本号、且内含主程序 exe 的
    /// 才算一代完整程序；完整代里版本号最高者为现行（数值比较，不是字符串序），
    /// 其余完整代为旧版本。完整代不足两代（只有现行一代、或一代都判定不了）
    /// 返回空；名字解析不成版本号的目录一律不碰——沿用本规则
    /// 「必须能判定当前版本才列项」的既有口径。
    /// </summary>
    public static List<string> JudgeOldVersionDirsByHighest(IEnumerable<(string Name, bool ContainsExe)> dirs)
    {
        var complete = new List<(string Name, Version Ver)>();
        foreach (var d in dirs)
        {
            if (!d.ContainsExe) continue;
            if (!Version.TryParse(d.Name, out var v)) continue;
            complete.Add((d.Name, v));
        }
        if (complete.Count < 2) return new List<string>();
        var max = complete.Max(c => c.Ver);
        return complete.Where(c => c.Ver < max).Select(c => c.Name).ToList();
    }

    // ---------- K1 孤立卸载条目 ----------
    public sealed class UninstallEntryInfo
    {
        public string DisplayName { get; set; } = "";
        public string UninstallString { get; set; } = "";
        public string InstallLocation { get; set; } = "";
        public bool SystemComponent { get; set; }
        public string RegistryPath { get; set; } = "";
    }

    private static readonly Regex UpdateLike = new(@"(KB\d{6,}|Hotfix|Security Update|Update for)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>从卸载命令中提取 exe 路径（取引号内或到 .exe 为止）。</summary>
    public static string? ExtractExePath(string uninstallString)
    {
        var s = uninstallString.Trim();
        if (s.Length == 0) return null;
        if (s.StartsWith("\""))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : null;
        }
        var idx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? s[..(idx + 4)] : s.Split(' ')[0];
    }

    /// <summary>
    /// 判定孤立卸载条目（只报告）：卸载程序与安装目录均已不存在，且非系统更新类、非 SystemComponent。
    /// 信息不足（无卸载命令又无安装目录）时不判孤立。
    /// </summary>
    public static bool IsOrphanedUninstallEntry(UninstallEntryInfo e, Func<string, bool> exists)
    {
        if (e.SystemComponent) return false;
        if (UpdateLike.IsMatch(e.DisplayName)) return false;
        var exe = ExtractExePath(e.UninstallString);
        var hasLoc = !string.IsNullOrWhiteSpace(e.InstallLocation);
        if (exe == null && !hasLoc) return false;
        if (exe != null && exists(exe)) return false;
        if (hasLoc && exists(e.InstallLocation.Trim())) return false;
        return true;
    }

    // ---------- G1 回收站：系统接口＋孤儿清扫的结果判定（v0.3.4） ----------
    public enum RecycleOutcome
    {
        /// <summary>系统接口一次清净，没有残留。</summary>
        ApiClean,
        /// <summary>系统接口清了登记项，另有它没带走的孤儿残留被直清扫掉。</summary>
        ApiPlusSweep,
        /// <summary>系统接口失败（回收站元数据损坏，如 E_UNEXPECTED），靠直清修好。</summary>
        DirectRepair,
        /// <summary>直清之后仍有物理字节没删掉。</summary>
        Failed
    }

    /// <summary>
    /// 回收站清理结果判定（纯函数）：hr＝SHEmptyRecycleBin 返回值；
    /// sweptBytes＝接口之后直清实际扫掉的字节；remainingBytes＝全部动作后
    /// $Recycle.Bin 里仍剩的物理字节（不含 desktop.ini）。只要还剩东西就是
    /// Failed——卡片上标着能清却清不干净是最伤信用的，宁可如实报失败。
    /// </summary>
    public static RecycleOutcome JudgeRecycleOutcome(int hr, long sweptBytes, long remainingBytes)
    {
        if (remainingBytes > 0) return RecycleOutcome.Failed;
        if (hr != 0) return RecycleOutcome.DirectRepair;
        return sweptBytes > 0 ? RecycleOutcome.ApiPlusSweep : RecycleOutcome.ApiClean;
    }

    // ---------- L1 空文件夹残留（只报告） ----------
    /// <summary>空目录且名称与任何已安装程序名都不对应 → 残留候选。</summary>
    public static bool IsLeftoverEmptyDir(string dirName, IEnumerable<string> installedNames)
    {
        var n = NormalizeName(dirName);
        if (n.Length < 2) return false;
        foreach (var inst in installedNames)
        {
            var ni = NormalizeName(inst);
            if (ni.Length == 0) continue;
            if (ni.Contains(n) || n.Contains(ni)) return false; // 与在装程序相关，不报
        }
        return true;
    }

    private static string NormalizeName(string s)
        => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9\u4e00-\u9fa5]+", "");
}
