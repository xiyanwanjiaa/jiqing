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

    // ---------- M2 异常膨胀的日志文件（按大小兜底，v0.3.5.1） ----------
    /// <summary>命中阈值：单个日志文件 ≥ 1 GB。正常日志写不到这个量级，
    /// 命中的多半是程序失控狂写（如 ACE 反作弊日志，实测有胀到 50 GB 的）。</summary>
    public const long OversizedLogThresholdBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// 文件名是否是日志名：以 .log 结尾，或轮转后缀 .log.&lt;纯数字&gt; / .log.old。
    /// 只收这几种常见轮转形态，不贪——.log.bak / .log.gz / name.log1 一律不算，
    /// 免得把备份与压缩包误当日志。
    /// </summary>
    public static bool IsOversizedLogName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return true;
        var idx = name.LastIndexOf(".log.", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        var tail = name[(idx + 5)..];
        if (tail.Length == 0) return false;
        if (tail.Equals("old", StringComparison.OrdinalIgnoreCase)) return true;
        return tail.All(char.IsDigit);
    }

    /// <summary>大小与名字都达标才算异常膨胀日志。</summary>
    public static bool IsOversizedLog(long size, string? fileName)
        => size >= OversizedLogThresholdBytes && IsOversizedLogName(fileName);

    public enum OversizedLogDisposal { Quarantine, DirectDelete }

    /// <summary>
    /// 大日志的处置分流（纯函数，扫描卡片的确认文案与清理执行共用同一判定）：
    /// 隔离区装得下（文件大小 ≤ 上限 − 已用量）就进隔离区；装不下只能直删——
    /// 隔离区与系统盘同盘，硬塞一个超限大文件既搬不动也腾不出空间。
    /// capBytes ≤ 0 表示不设上限（与 QuarantineStore.EnforceCap 同口径），恒进隔离区。
    /// </summary>
    public static OversizedLogDisposal DecideOversizedLogDisposal(long fileSize, long capBytes, long usedBytes)
    {
        if (capBytes <= 0) return OversizedLogDisposal.Quarantine;
        return fileSize <= capBytes - usedBytes
            ? OversizedLogDisposal.Quarantine
            : OversizedLogDisposal.DirectDelete;
    }

    public enum BatchDisposal { Quarantine, DirectDelete }

    /// <summary>
    /// 专清整批分流的唯一判定点（v0.3.22.0；A8 v0.3.23.0 补存量口径）：
    /// 跟隔离区上限走——整批字节数超过「上限 − 当前存量」就整批直删、
    /// 不进隔离区；装得下就整批进隔离区。动因是专清量级（群图片单项
    /// 可达上百 GB），硬塞隔离区既搬不动也腾不出地。v0.3.23.0 前只比
    /// batch 与 cap 本身：隔离区已有存量时判进隔离区、EnforceCap 转头
    /// 就把最旧批次（含刚进的）整批淘汰——判定与执行打架。本版与
    /// DecideOversizedLogDisposal 对齐：可用额 = cap − used，used 由
    /// 宿主按 TotalQuarantinedBytes 传入，前端预判同口径。capBytes ≤ 0
    /// 视为不设上限，恒进隔离区。用户日后若改口径（比如逐项分流），
    /// 只改这一处，宿主与前端预判都跟它走。
    /// </summary>
    public static BatchDisposal DecideBatchDisposal(long batchBytes, long capBytes, long usedBytes)
    {
        if (capBytes <= 0) return BatchDisposal.Quarantine;
        return batchBytes <= capBytes - usedBytes
            ? BatchDisposal.Quarantine
            : BatchDisposal.DirectDelete;
    }

    /// <summary>
    /// 从全盘原始记录里挑异常膨胀日志：跳过目录、按名+大小判定、过路径黑名单
    /// （黑名单命中的单独计数——系统目录里的巨型日志再大也不碰）、按规范化
    /// 路径去重，结果按大小从大到小排（确认文案与分流都按这个顺序走）。
    /// </summary>
    public static (List<RawEntry> Hits, int BlacklistedCount) SelectOversizedLogs(IEnumerable<RawEntry> entries)
    {
        var hits = new List<RawEntry>();
        int blacklisted = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.IsDir) continue;
            // 文件名提取不用 Path.GetFileName：原始记录是 Windows 路径，
            // 在非 Windows 上离线跑测试时分隔符语义不同，手动按两种分隔符切。
            var p = e.FullPath;
            int cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            var name = cut >= 0 ? p[(cut + 1)..] : p;
            if (!IsOversizedLog(e.Size, name)) continue;
            if (!seen.Add(PathSafety.Normalize(p))) continue;
            if (PathSafety.IsBlacklisted(p, out _)) { blacklisted++; continue; }
            hits.Add(e);
        }
        hits.Sort((a, b) => b.Size.CompareTo(a.Size));
        return (hits, blacklisted);
    }

    // ---------- M3 异常膨胀的转储文件（膨胀日志的姊妹规则，v0.3.7） ----------
    /// <summary>命中阈值：单个 .dmp ≥ 512 MB。定这个数的理由：普通崩溃转储
    /// （minidump）只有几 KB 到几十 MB，512 MB 是它的十倍量级以上——能写到
    /// 这么大的基本是全量转储被丢在程序/游戏目录里没人管（实测：单个游戏
    /// 攒出 12 GB 以上转储、整盘攒出 172 GB 转储各一例）。比日志的 1 GB
    /// 门槛低一档，是因为转储单个文件本来就比日志大一截，但分流与单独确认
    /// 与日志完全同口径，误收的代价被确认环节兜住。</summary>
    public const long OversizedDumpThresholdBytes = 512L * 1024 * 1024;

    /// <summary>文件名是否是转储名：只认 .dmp 后缀（大小写不敏感）。
    /// .mdmp/.hdmp 等近亲不收——没实证、不贪，宁漏勿错。</summary>
    public static bool IsOversizedDumpName(string? name)
        => !string.IsNullOrEmpty(name) && name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase);

    /// <summary>大小与名字都达标才算异常膨胀转储。</summary>
    public static bool IsOversizedDump(long size, string? fileName)
        => size >= OversizedDumpThresholdBytes && IsOversizedDumpName(fileName);

    /// <summary>
    /// 从全盘原始记录里挑异常膨胀转储，边界先于大小判定（与已有规则划清，
    /// 同一个文件不许被两项重复计数）：
    /// - 系统转储的确切文件（%SystemRoot%\MEMORY.DMP）与系统转储目录
    ///   （Minidump、LiveKernelReports）归 sys.dumps 管 → 系统排除计数；
    /// - 通用崩溃目录（%LocalAppData%\CrashDumps 与 WER 的 ReportQueue/
    ///   ReportArchive/Temp）归 app.crash 管 → 同样系统排除计数；
    /// - 路径黑名单命中（WinSxS 等）→ 黑名单计数，系统目录里的大转储也不碰。
    /// 排除目录由宿主按本机环境展开后传入（前缀按规范化路径比较，含目录
    /// 本身与其下任意深度）；其余口径与 SelectOversizedLogs 一致：跳过目录、
    /// 去重、按大小降序。
    /// </summary>
    public static (List<RawEntry> Hits, int BlacklistedCount, int SystemExcludedCount) SelectOversizedDumps(
        IEnumerable<RawEntry> entries, IReadOnlyCollection<string> systemFiles, IReadOnlyCollection<string> systemDirs)
    {
        var fileSet = new HashSet<string>(systemFiles.Select(PathSafety.Normalize), StringComparer.OrdinalIgnoreCase);
        var dirList = systemDirs.Select(PathSafety.Normalize).ToList();
        var hits = new List<RawEntry>();
        int blacklisted = 0, systemExcluded = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.IsDir) continue;
            var p = e.FullPath;
            int cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            var name = cut >= 0 ? p[(cut + 1)..] : p;
            if (!IsOversizedDump(e.Size, name)) continue;
            if (!seen.Add(PathSafety.Normalize(p))) continue;
            var np = PathSafety.Normalize(p);
            if (fileSet.Contains(np) || dirList.Any(d => PathSafety.IsWithin(np, d))) { systemExcluded++; continue; }
            if (PathSafety.IsBlacklisted(p, out _)) { blacklisted++; continue; }
            hits.Add(e);
        }
        hits.Sort((a, b) => b.Size.CompareTo(a.Size));
        return (hits, blacklisted, systemExcluded);
    }

    // ---------- M4 异常占地的大视频文件（按大小兜底只报告，v0.3.8.4） ----------
    /// <summary>命中阈值：单个视频文件 ≥ 1 GB。录屏/录像单文件本来就大，
    /// 定低了会把正常拍摄的短视频也报出来刷屏；1 GB 起步命中的基本是
    /// 长录制与没人管的堆积（Steam 后台录制一例就 30 GB）。本项与膨胀
    /// 日志/转储最大的不同：三档只报告——视频是用户成果，大小只进
    /// ReportBytes 展示口径，永远不给删除入口、不进 Files。</summary>
    public const long OversizedVideoThresholdBytes = 1024L * 1024 * 1024;

    /// <summary>认的视频后缀（小写、带点）：mp4/mkv/mov/avi/flv/wmv/webm/
    /// m4v/ts。.ts 虽与 TypeScript 源码同后缀，但 1 GB 的源码文件现实中
    /// 不存在，大小闸已把误报挡死；.rmvb/.mpg 等老格式没实证、不贪。</summary>
    private static readonly string[] OversizedVideoExtensions =
        { ".mp4", ".mkv", ".mov", ".avi", ".flv", ".wmv", ".webm", ".m4v", ".ts" };

    /// <summary>文件名是否是视频名：只认上面九种后缀（大小写不敏感）。</summary>
    public static bool IsOversizedVideoName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var ext in OversizedVideoExtensions)
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>大小与名字都达标才算异常占地的大视频。</summary>
    public static bool IsOversizedVideo(long size, string? fileName)
        => size >= OversizedVideoThresholdBytes && IsOversizedVideoName(fileName);

    /// <summary>
    /// 从全盘原始记录里挑异常占地的大视频，边界先于大小判定（与大转储
    /// 同口径，同一个文件不许被两项重复计数）：
    /// - 专项录屏规则（Steam 录制/Game Bar/AMD ReLive/Bandicam/LoL 回放
    ///   与集锦）已按目录报过的范围 → 覆盖排除计数，宿主把六条规则的
    ///   候选目录展开后传入（前缀按规范化路径比较，含目录本身与其下
    ///   任意深度）；
    /// - 路径黑名单命中（WinSxS 等）→ 黑名单计数，系统目录里的大视频
    ///   也不碰。
    /// 其余口径与 SelectOversizedLogs 一致：跳过目录、去重、按大小降序。
    /// </summary>
    public static (List<RawEntry> Hits, int BlacklistedCount, int CoveredCount) SelectOversizedVideos(
        IEnumerable<RawEntry> entries, IReadOnlyCollection<string> coveredDirs)
    {
        var dirList = coveredDirs.Select(PathSafety.Normalize).ToList();
        var hits = new List<RawEntry>();
        int blacklisted = 0, covered = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.IsDir) continue;
            var p = e.FullPath;
            int cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            var name = cut >= 0 ? p[(cut + 1)..] : p;
            if (!IsOversizedVideo(e.Size, name)) continue;
            if (!seen.Add(PathSafety.Normalize(p))) continue;
            var np = PathSafety.Normalize(p);
            if (dirList.Any(d => PathSafety.IsWithin(np, d))) { covered++; continue; }
            if (PathSafety.IsBlacklisted(p, out _)) { blacklisted++; continue; }
            hits.Add(e);
        }
        hits.Sort((a, b) => b.Size.CompareTo(a.Size));
        return (hits, blacklisted, covered);
    }

    // ---------- N1 只报告项的目录判定（v0.3.7：Dell 快照 / 模拟器数据） ----------

    /// <summary>
    /// 目录名是否是 Dell SARemediation 本体或其改名变体：本体恰为
    /// SARemediation；SupportAssist 重装/升级时会把旧目录改名成
    /// SARemediation_old_&lt;GUID&gt; 扔在一边（Dell 官方社区实证），
    /// 故 SARemediation_old 前缀也算。SARemediation2 这类仿名不认。
    /// </summary>
    public static bool IsSaRemediationDirName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Equals("SARemediation", StringComparison.OrdinalIgnoreCase)) return true;
        return name.StartsWith("SARemediation_old", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>一个模拟器数据目录候选（宿主从固定路径与注册表安装位置拼出）。</summary>
    public sealed class EmulatorCandidate
    {
        /// <summary>展示名，如「雷电模拟器」。</summary>
        public string Label { get; set; } = "";
        /// <summary>数据目录（量这个目录的整体大小）。</summary>
        public string DataDir { get; set; } = "";
        /// <summary>量 DataDir 本体还是只量它下面的 vms 子目录（安装目录型
        /// 模拟器的数据集中在 vms 里，量整根会把程序本体也算进去）。</summary>
        public bool PreferVmsSubdir { get; set; }
    }

    /// <summary>
    /// 模拟器候选收敛（纯判定，存在性由宿主注入）：不存在的丢弃；
    /// PreferVmsSubdir 且 vms 子目录存在时量 vms、否则量根目录本身；
    /// 同一物理目录被多个候选指到（固定路径与注册表撞车）只留一条，
    /// 先到先得；父目录已被另一候选整体收走时，子目录候选丢弃（防重复计）。
    /// 返回 (展示名, 要量的目录) 列表，顺序同输入。
    /// </summary>
    public static List<(string Label, string Dir)> SelectEmulatorDataDirs(
        IEnumerable<EmulatorCandidate> candidates, Func<string, bool> dirExists)
    {
        var picked = new List<(string Label, string Dir)>();
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c.DataDir) || !dirExists(c.DataDir)) continue;
            var dir = c.DataDir;
            if (c.PreferVmsSubdir)
            {
                var vms = c.DataDir.TrimEnd('\\') + @"\vms";
                if (dirExists(vms)) dir = vms;
            }
            var nd = PathSafety.Normalize(dir);
            bool covered = picked.Any(p =>
            {
                var np = PathSafety.Normalize(p.Dir);
                return np.Equals(nd, StringComparison.OrdinalIgnoreCase) || PathSafety.IsWithin(nd, np);
            });
            if (!covered) picked.Add((c.Label, dir));
        }
        return picked;
    }

    // ---------- N2 只报告项的目录收敛与 Ollama 路径解析（v0.3.7.9） ----------

    /// <summary>
    /// 只报告项的候选目录收敛（纯判定，存在性由宿主注入）：不存在的丢弃；
    /// 同一物理目录被多个候选指到（写法/大小写不同）只留一条，先到先得；
    /// 父子候选只留父目录——先到的父目录吞掉后到的子目录，后到的父目录
    /// 则顶掉已收的子目录（顺序无关，防同一批字节在合计里数两遍）。
    /// MobileSync 备份（旧版/商店版两处）、剪映草稿共用。
    /// </summary>
    public static List<(string Label, string Dir)> SelectReportDirs(
        IEnumerable<(string Label, string Dir)> candidates, Func<string, bool> dirExists)
    {
        var picked = new List<(string Label, string Dir)>();
        foreach (var (label, dir) in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir) || !dirExists(dir)) continue;
            var nd = PathSafety.Normalize(dir);
            bool covered = picked.Any(p =>
            {
                var np = PathSafety.Normalize(p.Dir);
                return np.Equals(nd, StringComparison.OrdinalIgnoreCase) || PathSafety.IsWithin(nd, np);
            });
            if (covered) continue;
            picked.RemoveAll(p => PathSafety.IsWithin(PathSafety.Normalize(p.Dir), nd));
            picked.Add((label, dir));
        }
        return picked;
    }

    /// <summary>
    /// Ollama 模型目录解析（纯函数，口径以 Ollama 官方文档为准）：环境变量
    /// OLLAMA_MODELS 设了非空值就用它（原样返回，用户的迁移意图优先）；
    /// 没设/空白才回落默认位置 %USERPROFILE%\.ollama\models。用户目录也
    /// 拿不到时返回空串，宿主据此不报——不许猜别的盘。
    /// </summary>
    public static string ResolveOllamaModelsDir(string? envValue, string? userProfileDir)
    {
        if (!string.IsNullOrWhiteSpace(envValue)) return envValue.Trim();
        if (string.IsNullOrWhiteSpace(userProfileDir)) return "";
        return userProfileDir.TrimEnd('\\') + @"\.ollama\models";
    }

    // ---------- v0.3.8.5：Downloads 未完成残件（三档仅报告） ----------

    /// <summary>未完成残件的最小年龄：7 天（小时）。刚下的/还在下的绝不报。</summary>
    public const double StalePartialMinAgeHours = 7 * 24;

    private static readonly string[] StalePartialExtensions =
        { ".crdownload", ".download", ".partial", ".part", ".tmp" };

    /// <summary>文件名是不是下载未完成残件：扩展名命中
    /// .crdownload（Chrome 系）/.partial（Edge）/.part（Firefox/下载器）/
    /// .download/.tmp，且扩展名之前还有正经文件名（光一个「.tmp」不算）。</summary>
    public static bool IsStalePartialName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var name = fileName.Trim();
        int dot = name.LastIndexOf('.');
        if (dot <= 0) return false; // 无扩展名、或扩展名就是全名
        var ext = name[dot..];
        return StalePartialExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>从下载目录的原始条目里选未完成残件：只收文件、名字命中残件
    /// 扩展名、最后修改距今 ≥7 天；命中黑名单的计数后剔除（哪怕它躺在下载
    /// 目录里——红线优先）；同路径去重、按大小降序。仅报告口径：选出来也
    /// 只展示，永不给删除入口（下载目录永不一键清理是用户红线）。</summary>
    public static (List<RawEntry> Hits, int BlacklistedCount) SelectStalePartials(
        IEnumerable<RawEntry> entries, DateTime utcNow)
    {
        int blacklisted = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hits = new List<RawEntry>();
        foreach (var e in entries)
        {
            if (e.IsDir) continue;
            // 文件名提取不用 Path.GetFileName：条目是 Windows 路径，在非
            // Windows 上离线跑测试时分隔符语义不同，手动按两种分隔符切。
            var p = e.FullPath;
            int cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            var name = cut >= 0 ? p[(cut + 1)..] : p;
            if (!IsStalePartialName(name)) continue;
            if ((utcNow - e.LastWriteUtc).TotalHours < StalePartialMinAgeHours) continue;
            if (!seen.Add(PathSafety.Normalize(e.FullPath))) continue;
            if (PathSafety.IsBlacklisted(e.FullPath, out _)) { blacklisted++; continue; }
            hits.Add(e);
        }
        hits.Sort((a, b) => b.Size.CompareTo(a.Size));
        return (hits, blacklisted);
    }

    // ---------- v0.3.8.5：其他 AI 模型存储候选（三档仅报告，Ollama 另有专条） ----------

    /// <summary>拼其他 AI 工具的模型目录候选（纯函数，存在性由宿主 SelectReportDirs
    /// 再验）：环境变量改过位置的以环境变量为准（HF_HUB_CACHE &gt; HF_HOME\hub、
    /// MODELSCOPE_CACHE、TORCH_HOME\hub），没改的走各家默认落点
    /// （官方文档/多方实测对照；参考 MangoDisk 的同类情报，路径可用、实现自研）。
    /// Jan 的数据目录由宿主从它自己的 settings.json 读出后传入（janDataDir），
    /// 模型在其 data\models 下；拿不到就用默认 %AppData%\Jan\data。
    /// ModelScope 口径随 MangoDisk 实证：基目录后补 models（基目录本身已叫
    /// models 时不重复补）。</summary>
    public static List<(string Label, string Dir)> AiModelDirCandidates(
        string? hfHubCache, string? hfHome, string? modelScopeCache, string? torchHome,
        string? userProfileDir, string? localAppDataDir, string? roamingAppDataDir, string? janDataDir)
    {
        var list = new List<(string Label, string Dir)>();
        string profile = (userProfileDir ?? "").Trim().TrimEnd('\\');
        string local = (localAppDataDir ?? "").Trim().TrimEnd('\\');
        string roaming = (roamingAppDataDir ?? "").Trim().TrimEnd('\\');
        void Add(string label, string? dir)
        {
            if (!string.IsNullOrWhiteSpace(dir)) list.Add((label, dir.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(hfHubCache)) Add("Hugging Face 模型目录", hfHubCache);
        else if (!string.IsNullOrWhiteSpace(hfHome)) Add("Hugging Face 模型目录", hfHome.Trim().TrimEnd('\\') + @"\hub");
        else if (profile.Length > 0) Add("Hugging Face 模型目录", profile + @"\.cache\huggingface\hub");

        if (profile.Length > 0)
        {
            Add("LM Studio 模型目录", profile + @"\.lmstudio\models");
            Add("LM Studio 旧版模型目录", profile + @"\.cache\lm-studio\models");
            Add("Whisper 模型目录", profile + @"\.cache\whisper");
        }
        if (local.Length > 0) Add("GPT4All 模型目录", local + @"\nomic.ai\GPT4All");

        var janData = !string.IsNullOrWhiteSpace(janDataDir)
            ? janDataDir.Trim().TrimEnd('\\')
            : roaming.Length > 0 ? roaming + @"\Jan\data" : "";
        if (janData.Length > 0) Add("Jan 模型目录", janData + @"\models");

        if (!string.IsNullOrWhiteSpace(modelScopeCache))
        {
            var baseDir = modelScopeCache.Trim().TrimEnd('\\');
            Add("ModelScope 模型目录", baseDir.EndsWith("models", StringComparison.OrdinalIgnoreCase)
                ? baseDir
                : baseDir + @"\models");
        }
        else if (profile.Length > 0) Add("ModelScope 模型目录", profile + @"\.cache\modelscope\hub\models");

        if (!string.IsNullOrWhiteSpace(torchHome)) Add("PyTorch Hub 目录", torchHome.Trim().TrimEnd('\\') + @"\hub");
        else if (profile.Length > 0) Add("PyTorch Hub 目录", profile + @"\.cache\torch\hub");

        return list;
    }

    // ---------- v0.3.9.0：被遗忘的压缩包（三档仅报告，用户立项） ----------

    /// <summary>命中门槛：单个 ≥200 MB 且最后修改 ≥180 天前。两个数都是用户
    /// 立项口径——小包满地都是不值一报，新包多半还在用；专挑「大、且半年
    /// 没人碰过」的，才配叫被遗忘。</summary>
    public const long ForgottenArchiveMinBytes = 200L * 1024 * 1024;
    public const double ForgottenArchiveMinAgeDays = 180;

    /// <summary>认的压缩包/镜像后缀（小写、带点）：压缩包 zip/rar/7z/tar/gz/
    /// bz2/xz（含 .tar.gz 这类复合名——按最后一个后缀判，.gz 已覆盖），
    /// 镜像 iso/img/wim。cab/msi 这类安装器中间件不收，没实证、不贪。</summary>
    private static readonly string[] ForgottenArchiveExtensions =
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".iso", ".img", ".wim" };

    /// <summary>文件名是否是压缩包/镜像名：只认上面十一种后缀（大小写不敏感）。</summary>
    public static bool IsForgottenArchiveName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var ext in ForgottenArchiveExtensions)
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>大小、名字、年龄三样都达标才算被遗忘的压缩包。</summary>
    public static bool IsForgottenArchive(long size, string? fileName, DateTime lastWriteUtc, DateTime utcNow)
        => size >= ForgottenArchiveMinBytes
           && IsForgottenArchiveName(fileName)
           && (utcNow - lastWriteUtc).TotalDays >= ForgottenArchiveMinAgeDays;

    /// <summary>
    /// 从系统盘原始记录里挑被遗忘的压缩包，边界先于大小判定（与大视频同
    /// 口径）：非系统盘路径先行静默剔除、不计任何计数（v0.3.9.1 修正：
    /// v0.3.9.0 扫全盘，多盘机器把其他盘的大压缩包也报了出来——数字
    /// 灌爆且拖慢扫描；极清是 C 盘工具，其他盘不碰）；程序区（Program
    /// Files / Program Files (x86) / Windows / ProgramData，宿主按本机
    /// 环境展开后传入，前缀按规范化路径比较）→ 程序区计数剔除，软件
    /// 自带包不误报；任意路径段含 AppData → 同样程序区口径剔除（那是
    /// 应用的地盘，不是用户活动区）；路径黑名单命中 → 黑名单计数。
    /// 其余口径与 SelectOversizedVideos 一致：跳过目录、去重、按大小
    /// 降序。仅报告口径：选出来也只展示，永不给删除入口。
    /// </summary>
    public static (List<RawEntry> Hits, int BlacklistedCount, int ProgramAreaCount) SelectForgottenArchives(
        IEnumerable<RawEntry> entries, DateTime utcNow, IReadOnlyCollection<string> programDirs,
        string systemDriveRoot)
    {
        var dirList = programDirs.Select(PathSafety.Normalize).ToList();
        var hits = new List<RawEntry>();
        int blacklisted = 0, programArea = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.IsDir) continue;
            var p = e.FullPath;
            int cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            var name = cut >= 0 ? p[(cut + 1)..] : p;
            if (!IsForgottenArchive(e.Size, name, e.LastWriteUtc, utcNow)) continue;
            if (!seen.Add(PathSafety.Normalize(p))) continue;
            var np = PathSafety.Normalize(p);
            // 只收系统盘（v0.3.9.1）：范围外的静默剔除，不计程序区/黑名单数。
            if (!PathSafety.IsWithin(np, systemDriveRoot)) continue;
            if (dirList.Any(d => PathSafety.IsWithin(np, d)) || HasAppDataSegment(np)) { programArea++; continue; }
            if (PathSafety.IsBlacklisted(p, out _)) { blacklisted++; continue; }
            hits.Add(e);
        }
        hits.Sort((a, b) => b.Size.CompareTo(a.Size));
        return (hits, blacklisted, programArea);
    }

    // ---------- v0.3.14.0：单源情报仅报告转正批的候选合成（三档仅报告） ----------
    // 本批路径情报均为单源——双源互证门槛是给「能删」的规则定的；仅
    // 报告、不给任何删除入口，才允许单源转正。候选合成全是纯函数，存在
    // 性由宿主 SelectReportDirs 再验；写错一处最多是扫不到，不会误伤。

    /// <summary>千问（通义千问 PC 版）只报告候选（纯函数）：更新器目录
    /// %LocalAppData%\tongyi-desktop-updater（纯更新安装包）＋ %AppData%\
    /// tongyi 下点名的四个缓存/日志子目录。根目录本身永不进候选——那里
    /// 混着登录状态与对话数据（Local Storage/IndexedDB），是禁区；Dawn*
    /// 缓存子目录名不写死，由宿主枚举 tongyi 根下实际出现的 Dawn 开头
    /// 子目录后用 IsDawnCacheDirName 判定再补。</summary>
    public static List<(string Label, string Dir)> QianwenReportCandidates(
        string? roamingAppDataDir, string? localAppDataDir)
    {
        var list = new List<(string Label, string Dir)>();
        string roaming = (roamingAppDataDir ?? "").Trim().TrimEnd('\\');
        string local = (localAppDataDir ?? "").Trim().TrimEnd('\\');
        if (local.Length > 0) list.Add(("千问更新安装包目录", local + @"\tongyi-desktop-updater"));
        if (roaming.Length > 0)
        {
            list.Add(("千问缓存", roaming + @"\tongyi\Cache"));
            list.Add(("千问代码缓存", roaming + @"\tongyi\Code Cache"));
            list.Add(("千问 GPU 缓存", roaming + @"\tongyi\GPUCache"));
            list.Add(("千问日志", roaming + @"\tongyi\logs"));
        }
        return list;
    }

    /// <summary>目录名是不是 Chromium 的 Dawn 系缓存（DawnCache /
    /// DawnGraphiteCache / DawnWebGPUCache 等）：只认 Dawn 前缀，大小写
    /// 不敏感；空名与 null 一律不认。</summary>
    public static bool IsDawnCacheDirName(string? name)
        => !string.IsNullOrEmpty(name) && name.StartsWith("Dawn", StringComparison.OrdinalIgnoreCase);

    /// <summary>目录名是不是虎牙直播的数据目录：%LocalAppData% 下 huya
    /// 开头的文件夹（单人实测的卸载残留即此形态）。只认前缀——名字中间
    /// 带 huya 的普通文件夹不算。</summary>
    public static bool IsHuyaDirName(string? name)
        => !string.IsNullOrEmpty(name) && name.StartsWith("huya", StringComparison.OrdinalIgnoreCase);

    /// <summary>ComfyUI 模型目录候选（纯函数）：ComfyUI 没有统一的默认
    /// 安装位置（便携版解压在哪就是哪），候选只从两处来——注册表卸载
    /// 登记的安装位置（宿主读出后传入）各补 \models（登记的已是 models
    /// 目录时不重复补），以及约定俗成的用户目录克隆位 %USERPROFILE%\
    /// ComfyUI\models。存在性由宿主 SelectReportDirs 再验，扫不到就是
    /// 扫不到，不放宽通配去别处猜。</summary>
    public static List<(string Label, string Dir)> ComfyUiModelDirCandidates(
        IEnumerable<string> installLocations, string? userProfileDir)
    {
        var list = new List<(string Label, string Dir)>();
        foreach (var loc in installLocations)
        {
            if (string.IsNullOrWhiteSpace(loc)) continue;
            var baseDir = loc.Trim().Trim('"').TrimEnd('\\');
            if (baseDir.Length == 0) continue;
            list.Add(("ComfyUI 模型目录", baseDir.EndsWith("models", StringComparison.OrdinalIgnoreCase)
                ? baseDir
                : baseDir + @"\models"));
        }
        var profile = (userProfileDir ?? "").Trim().TrimEnd('\\');
        if (profile.Length > 0) list.Add(("ComfyUI 模型目录", profile + @"\ComfyUI\models"));
        return list;
    }

    /// <summary>路径里是否有 AppData 段（规范化路径按段比对，不误伤
    /// 名字里带 AppData 字样的普通文件夹——段相等才算）。</summary>
    private static bool HasAppDataSegment(string normalizedPath)
    {
        foreach (var seg in normalizedPath.Split('\\'))
            if (seg.Equals("AppData", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
