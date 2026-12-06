using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 规则扫描器：只读遍历。落实全局规则——年龄门槛、链接不跟随、黑名单拦截、根包含校验。
/// 时间与运行进程集合可注入，便于离线单测。
/// </summary>
public sealed class Scanner
{
    private readonly PathSafety _safety;
    private readonly Func<DateTime> _utcNow;
    private readonly IReadOnlySet<string> _runningProcesses;

    public Scanner(PathSafety safety, Func<DateTime>? utcNow = null, IReadOnlySet<string>? runningProcesses = null)
    {
        _safety = safety;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _runningProcesses = runningProcesses ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public static HashSet<string> CurrentProcessNames()
    {
        var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try { foreach (var p in System.Diagnostics.Process.GetProcesses()) { try { s.Add(p.ProcessName + ".exe"); } catch { } } } catch { }
        return s;
    }

    public ItemScanResult ScanRule(CleanRule rule, CancellationToken ct = default)
    {
        var result = new ItemScanResult { Rule = rule };
        if (!string.IsNullOrEmpty(rule.Special)) return result; // 特殊项由上层处理器填充

        foreach (var proc in rule.SkipIfProcessRunning)
            if (_runningProcesses.Contains(proc))
            {
                result.Warnings.Add($"进程 {proc} 正在运行，已跳过本项（关闭后可再扫）");
                return result;
            }

        foreach (var target in rule.Targets)
        {
            ct.ThrowIfCancellationRequested();
            ScanTarget(rule, target, result, ct);
        }

        if (result.Files.Count == 0) result.Files.Clear();
        else
        {
            // 去重（多目标可能重叠）
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            result.Files.RemoveAll(f => !seen.Add(PathSafety.Normalize(f.Path)));
        }
        return result;
    }

    private void ScanTarget(CleanRule rule, RuleTarget target, ItemScanResult result, CancellationToken ct)
    {
        var rootExpanded = _safety.Expand(target.Root);
        if (rootExpanded == null) { result.Warnings.Add($"规则 {rule.Id}：根路径变量无法展开：{target.Root}"); return; }
        var root = rootExpanded; // IO 用原始路径；规范化只在 IsWithin/IsBlacklisted 比较内部做

        foreach (var dir in ResolveSubDirs(root, target.Sub, result))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(dir)) continue;
            if (PathSafety.IsBlacklisted(dir, out var reason))
            {
                result.Skips.Blacklisted++;
                result.Warnings.Add($"已拦截：{dir}（{reason}）");
                continue;
            }
            if (!PathSafety.IsWithin(dir, root)) { result.Skips.OutOfRoot++; continue; }
            // F1：目标目录本身或其字面段链是 junction/符号链接时，字符串校验看到的
            // 不是枚举真正会走进的地方——过链接闸（解析最终路径复检，过不了就跳过）。
            var scanDir = GuardTargetDir(root, dir, result);
            if (scanDir == null) continue;

            var minAge = target.MinAgeHours ?? rule.MinAgeHours;
            switch (target.Mode)
            {
                case TargetMode.FilesOnly:
                    CollectFiles(scanDir, recursive: false, target, minAge, result);
                    break;
                case TargetMode.Tree:
                    CollectFiles(scanDir, recursive: true, target, minAge, result);
                    break;
                case TargetMode.ChildDirs:
                    CollectChildDirs(scanDir, target, minAge, result, ct);
                    break;
            }
        }
    }

    /// <summary>逐段解析 Sub：含 * 的段按目录名通配展开；链接目录不穿越。</summary>
    private IEnumerable<string> ResolveSubDirs(string root, string sub, ItemScanResult result)
    {
        var current = new List<string> { root };
        if (string.IsNullOrWhiteSpace(sub)) return current;
        foreach (var seg in sub.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new List<string>();
            foreach (var baseDir in current)
            {
                if (seg.Contains('*'))
                {
                    if (!Directory.Exists(baseDir)) continue;
                    IEnumerable<string> dirs;
                    try { dirs = Directory.EnumerateDirectories(baseDir); } catch { result.Skips.InUseOrDenied++; continue; }
                    foreach (var d in dirs)
                    {
                        if (!GlobMatch(Path.GetFileName(d), seg)) continue;
                        if (IsReparse(d)) { result.Skips.ReparseSkipped++; continue; }
                        next.Add(d);
                    }
                }
                else next.Add(Path.Combine(baseDir, seg));
            }
            current = next;
            if (current.Count == 0) break;
        }
        return current;
    }

    private void CollectChildDirs(string dir, RuleTarget target, double minAge, ItemScanResult result, CancellationToken ct)
    {
        List<string> subs;
        try { subs = Directory.EnumerateDirectories(dir).ToList(); } catch { result.Skips.InUseOrDenied++; return; }
        // KeepNewestDirs（v0.3.4）：按子目录修改时间保留最新 N 个整体不动——厂商
        // 按构建号堆更新包的目录（G HUB depots 类）最新构建里是现行驱动/固件，
        // 删光会伤离线重装/刷固件。保留判定先于黑名单/链接检查，被保留的不计数、
        // 不警告刷屏，只在结果里留一行说明保留了谁。
        if (target.KeepNewestDirs > 0 && subs.Count > 0)
        {
            var ordered = subs
                .Select(s => (Path: s, Time: SafeDirTime(s)))
                .OrderByDescending(x => x.Time)
                .ThenByDescending(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var kept = ordered.Take(target.KeepNewestDirs).Select(x => x.Path).ToList();
            subs = ordered.Skip(target.KeepNewestDirs).Select(x => x.Path).ToList();
            result.Warnings.Add($"已保留最新 {kept.Count} 个子目录不清理：{string.Join("、", kept.Select(Path.GetFileName))}");
        }
        foreach (var sub in subs)
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparse(sub)) { result.Skips.ReparseSkipped++; continue; }
            if (PathSafety.IsBlacklisted(sub, out _)) { result.Skips.Blacklisted++; continue; }
            result.HitDirs.Add(sub);
            CollectFiles(sub, recursive: true, target, minAge, result);
        }
    }

    private static DateTime SafeDirTime(string dir)
    {
        try { return Directory.GetLastWriteTimeUtc(dir); } catch { return DateTime.MinValue; }
    }

    private void CollectFiles(string dir, bool recursive, RuleTarget target, double minAge, ItemScanResult result,
                              CancellationToken ct = default)
    {
        // 按目录分组以便 KeepNewest（保留最新 N 份，如日志）
        var byDir = new Dictionary<string, List<FileHit>>(StringComparer.OrdinalIgnoreCase);
        Walk(dir, recursive, target, minAge, result, byDir, ct);
        foreach (var (d, files) in byDir)
        {
            files.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));
            var keep = Math.Min(target.KeepNewest, Math.Max(0, files.Count - 0));
            if (keep > 0 && files.Count > 0)
            {
                var kept = files.Take(keep).ToList();
                files.RemoveRange(0, keep);
                if (kept.Count > 0) result.Warnings.Add($"已保留 {d} 最新 {kept.Count} 份文件不清理");
            }
            result.Files.AddRange(files);
        }
    }

    private void Walk(string dir, bool recursive, RuleTarget target, double minAge, ItemScanResult result,
                      Dictionary<string, List<FileHit>> byDir, CancellationToken ct = default)
    {
        // 取消检查按目录层打点：整树收集（如残留送清的逐夹量大小）可能走很久，
        // 调用方给了令牌就必须能在中途停下，而不是把 UI 线程/任务拖到走完。
        ct.ThrowIfCancellationRequested();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); } catch { result.Skips.InUseOrDenied++; return; }
        foreach (var f in files)
        {
            if (!string.IsNullOrEmpty(target.FilePattern) && !GlobMatch(Path.GetFileName(f), target.FilePattern)) continue;
            var hit = CheckFile(f, minAge, result);
            if (hit != null)
            {
                if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = new List<FileHit>();
                list.Add(hit);
            }
        }
        if (!recursive) return;
        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(dir); } catch { result.Skips.InUseOrDenied++; return; }
        foreach (var sub in subs)
        {
            if (IsReparse(sub)) { result.Skips.ReparseSkipped++; continue; }
            Walk(sub, recursive, target, minAge, result, byDir, ct);
        }
    }

    private FileHit? CheckFile(string path, double minAge, ItemScanResult result)
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists) return null; } catch { result.Skips.InUseOrDenied++; return null; }
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) { result.Skips.ReparseSkipped++; return null; }
        if (PathSafety.IsBlacklisted(path, out _)) { result.Skips.Blacklisted++; return null; }
        var age = (_utcNow() - fi.LastWriteTimeUtc).TotalHours;
        if (age < minAge) { result.Skips.TooYoung++; return null; }
        return new FileHit { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc };
    }

    /// <summary>把一个目录整体展开为文件命中（供特殊项复用：旧版本目录、回收站统计等）。仍走黑名单与链接不跟随。
    /// ct 可选：给了令牌时按目录层检查、可中途取消（长收集移出 UI 线程后由宿主调用）。</summary>
    public static (List<FileHit> Files, SkipStats Skips) CollectTreeFiles(string dir, CancellationToken ct = default)
    {
        var scanner = new Scanner(new PathSafety(new Dictionary<string, string>()));
        var rule = new CleanRule { Id = "_collect", MinAgeHours = 0 };
        var target = new RuleTarget { Mode = TargetMode.Tree };
        var result = new ItemScanResult { Rule = rule };
        // F1：根目录自身是链接时同样过闸（分析侧手动删除、旧版本目录收集都走这里）
        var guarded = scanner.GuardTargetDir(dir, dir, result);
        if (guarded != null) scanner.CollectFiles(guarded, recursive: true, target, 0, result, ct);
        return (result.Files, result.Skips);
    }

    // ---------------- F1：目标目录链接闸 ----------------

    /// <summary>路径链上任一段（含盘符/共享段之下的每一级与目标本身）是 reparse 点（junction/符号链接）即 true。</summary>
    public static bool ChainContainsReparse(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 仅自测环境会走到：按本机分隔符逐级拼真实路径再查
            var rootPart = Path.GetPathRoot(path) ?? "";
            var curPath = rootPart;
            foreach (var seg in path[rootPart.Length..].Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg is "." or "..") continue;
                curPath = curPath.TrimEnd('/', '\\') + Path.DirectorySeparatorChar + seg;
                if (IsReparse(curPath)) return true;
            }
            return false;
        }
        var p = PathSafety.Normalize(path);
        var segs = p.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0) return false;
        bool unc = p.StartsWith(@"\\");
        int start = unc ? 2 : 1; // 盘符段/服务器＋共享段本身不查，从其下第一级起逐级拼
        if (segs.Length <= start) return IsReparse(p);
        var cur = unc ? @"\\" + string.Join("\\", segs.Take(start)) : segs[0] + "\\";
        for (int i = start; i < segs.Length; i++)
        {
            cur = cur.TrimEnd('\\') + "\\" + segs[i];
            if (IsReparse(cur)) return true;
        }
        return false;
    }

    /// <summary>最终路径复检结论。</summary>
    public enum FinalPathVerdict { Allow, Blacklisted, OutOfRoot, Unresolvable }

    /// <summary>
    /// 最终路径复检（纯判定，可离线测）：目标目录的最终形态必须不命中黑名单、
    /// 且仍落在根目录的最终形态之内；任一最终路径没取到 → Unresolvable（保守跳过）。
    /// </summary>
    public static FinalPathVerdict EvaluateFinalPath(string? finalDir, string? finalRoot, out string reason)
    {
        reason = "";
        if (finalDir == null || finalRoot == null) return FinalPathVerdict.Unresolvable;
        if (PathSafety.IsBlacklisted(finalDir, out reason)) return FinalPathVerdict.Blacklisted;
        if (!PathSafety.IsWithin(finalDir, finalRoot)) { reason = "实际指向已逃出规则根目录"; return FinalPathVerdict.OutOfRoot; }
        return FinalPathVerdict.Allow;
    }

    /// <summary>
    /// 枚举前的安全闸：链上无链接时原样放行（零行为变化）；有链接时取最终路径
    /// 复检——指向黑名单/逃出根 → 跳过并计数；指向安全处 → 改用最终路径枚举
    /// （用户自己用 mklink 搬走的缓存照常可清）；解析不了 → 按链接跳过（宁漏勿错）。
    /// </summary>
    private string? GuardTargetDir(string root, string dir, ItemScanResult result)
    {
        if (!ChainContainsReparse(dir)) return dir;
        var finalDir = PathSafety.GetFinalPath(dir);
        var verdict = EvaluateFinalPath(finalDir, PathSafety.GetFinalPath(root), out var reason);
        switch (verdict)
        {
            case FinalPathVerdict.Allow:
                return finalDir;
            case FinalPathVerdict.Blacklisted:
                result.Skips.Blacklisted++;
                result.Warnings.Add($"已拦截：{dir}（实际指向命中黑名单：{reason}）");
                return null;
            case FinalPathVerdict.OutOfRoot:
                result.Skips.OutOfRoot++;
                return null;
            default:
                result.Skips.ReparseSkipped++;
                return null;
        }
    }

    public static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    /// <summary>简单 glob：* 任意多字符，? 单字符，大小写不敏感。</summary>
    public static bool GlobMatch(string name, string pattern)
    {
        var rx = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(name, rx, RegexOptions.IgnoreCase);
    }
}
