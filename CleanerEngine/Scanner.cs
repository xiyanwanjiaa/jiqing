using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 扫描索引供给（v0.3.25.0 混合路线）：Get＝取该卷索引、没有就建
/// （建＝整卷读 $MFT，慢，只在遍历升级时才许触发）；Peek＝只取已经
/// 建好的，没建返回 null、绝不触发建。宿主的 ScanIndexCache 实现它；
/// 遍历先行、升级才建，是首页小目标不再为整卷索引买单的关键分工。
/// </summary>
public interface IScanIndexProvider
{
    VolumeIndex? Get(string volumeRoot, CancellationToken ct);
    VolumeIndex? Peek(string volumeRoot);
}

/// <summary>一次遍历→MFT 升级事件（宿主写扫描明细日志用）。</summary>
public sealed record ScanEscalation(string RuleId, string Dir, long Visited, long ElapsedMs);

/// <summary>
/// 规则扫描器：只读遍历。落实全局规则——年龄门槛、链接不跟随、黑名单拦截、根包含校验。
/// 时间与运行进程集合可注入，便于离线单测。
/// </summary>
public sealed class Scanner
{
    private readonly PathSafety _safety;
    private readonly Func<DateTime> _utcNow;
    private readonly IReadOnlySet<string> _runningProcesses;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _extraRoots;
    // 扫描进度 tick（v0.3.19.1）：(已完成目标数, 本规则目标总数, 已发现文件数)。
    // 百分比口径＝目标完成度——分母在开扫前就已知、零额外遍历；80 万文件
    // 量级也不预数总数（预数＝把整棵树白走一遍，代价过大）。目标内每新
    // 发现 4096 个文件补报一次，让大目标里数字也动。回调可空＝旧行为。
    private readonly Action<int, int, long>? _tick;
    private int _tickDone, _tickTotal;
    private long _tickFound;
    // MFT 卷索引供给（v0.3.24.0 提速、v0.3.25.0 改混合路线）：给了供给
    // 才可能走索引路；逐目录的回落判定在本类里（链接闸改道、快照里
    // 没有的目录一律回落遍历，数字以遍历为准）。v0.3.25.0 起默认不建
    // 索引：先遍历，单目标越过阈值才升级去建/取索引（见 TargetBudget）。
    private readonly IScanIndexProvider? _indexProvider;
    private readonly long _escalateFileThreshold;
    private readonly long _escalateMsThreshold;

    /// <summary>混合路线升级阈值——文件数（v0.3.25.0 立、v0.3.26.0 明
    /// 确累计口径）：一个扫描目标的整棵目标树累计枚举到这个文件数
    /// 还没走完（跨全部子目录累加，不按单个目录节点计），判定为大
    /// 目标、中止遍历改走该卷 MFT 索引。依据：首页规则目标普遍只有
    /// 个位数到数千个文件；专清账号目录动辄数万到数十万。20,000 个
    /// 文件在慢盘（USB 盘/机械盘）上遍历也要数秒，继续遍历不如一次
    /// 建索引整卷复用。</summary>
    public const long EscalateFileThreshold = 20_000;
    /// <summary>混合路线升级阈值——耗时（v0.3.25.0）：与文件数阈值任一
    /// 先到即升级，耗时同样按整棵目标树累计（TargetBudget 的秒表自
    /// 目标开始起走、跨节点不重置）。快盘上 20,000 个文件可能亚秒走
    /// 完、文件数阈值迟迟不到，但耗时先越线同样说明目标不小；3,000 ms
    /// 是「遍历先行」最多愿意为一个目标付出的试探成本。宁可多升级，
    /// 不让大目标在遍历里耗死——升级后数字口径与遍历逐项相同（自测
    /// 三路对账钉死）。</summary>
    public const long EscalateMsThreshold = 3_000;

    /// <summary>本扫描器实际走过 MFT 索引的卷根（宿主汇总扫描路线日志用）。</summary>
    public HashSet<string> IndexVolumesUsed { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>本扫描器实际走过遍历的卷根（同上）。</summary>
    public HashSet<string> TraversalVolumesUsed { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>本扫描器发生的遍历→MFT 升级事件（宿主逐条写明细日志）。</summary>
    public List<ScanEscalation> Escalations { get; } = new();

    public Scanner(PathSafety safety, Func<DateTime>? utcNow = null, IReadOnlySet<string>? runningProcesses = null,
                   IReadOnlyDictionary<string, IReadOnlyList<string>>? extraRoots = null,
                   Action<int, int, long>? tick = null,
                   IScanIndexProvider? indexProvider = null,
                   long escalateFileThreshold = EscalateFileThreshold,
                   long escalateMsThreshold = EscalateMsThreshold)
    {
        _safety = safety;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _runningProcesses = runningProcesses ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _extraRoots = extraRoots ?? new Dictionary<string, IReadOnlyList<string>>();
        _tick = tick;
        _indexProvider = indexProvider;
        _escalateFileThreshold = escalateFileThreshold;
        _escalateMsThreshold = escalateMsThreshold;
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

        // 看删分离（v0.3.17.0，用户口径「不应该是运行后才看得见」）：进程守卫
        // 不再拦截扫描——照常出清单与大小，只把命中的守卫进程记进
        // RunningGuards 并留一行人话警告；真正的跳过由清理侧在执行前复查
        // （仍在运行才跳过）。旧口径「进程在跑＝整项消失」自此废除。
        foreach (var proc in rule.SkipIfProcessRunning)
            if (_runningProcesses.Contains(proc))
            {
                result.RunningGuards.Add(proc);
                result.Warnings.Add($"进程 {proc} 正在运行：本项照常扫描，清理时若它还在运行将跳过本项");
            }

        bool anyDirFound = false;
        _tickTotal = rule.Targets.Count; _tickDone = 0; _tickFound = 0;
        foreach (var target in rule.Targets)
        {
            ct.ThrowIfCancellationRequested();
            ScanTarget(rule, target, result, ct, ref anyDirFound);
            _tickDone++;
            _tick?.Invoke(_tickDone, _tickTotal, _tickFound);
        }
        // 全部目标目录（默认＋用户添加）一个都不存在：数据多半被用户挪了盘，
        // 与「扫到 0 个文件」是两回事，单独打标给呈现层明说（v0.3.17.0）。
        result.NoTargetDirFound = rule.Targets.Count > 0 && !anyDirFound;

        if (result.Files.Count == 0) result.Files.Clear();
        else
        {
            // 去重（多目标可能重叠）
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            result.Files.RemoveAll(f => !seen.Add(PathSafety.Normalize(f.Path)));
        }
        return result;
    }

    private void ScanTarget(CleanRule rule, RuleTarget target, ItemScanResult result, CancellationToken ct,
                            ref bool anyDirFound)
    {
        var rootExpanded = _safety.Expand(target.Root);
        if (rootExpanded == null) { result.Warnings.Add($"规则 {rule.Id}：根路径变量无法展开：{target.Root}"); return; }
        // (root, sub) 扫描对：默认一对＋用户添加路径各一对（替代根语义，
        // 余段由 ExtraRoots.Remainder 算）。用户路径的 root 就是它本身——
        // 根包含校验、链接闸、黑名单全按它复检，与默认路径同一套规矩。
        // 专清族（v0.3.21.0）走多层展开：用户加的根可能是外层根、锚本层
        // 或账号夹本身，候选由 ExtraRoots.ExpansionSubs 给（账号夹本身的
        // 候选带根文件夹名作账号归属兜底）；其余规则维持单余段旧口径。
        var pairs = new List<(string Root, string Sub, string? AccountSelf)> { (rootExpanded, target.Sub, null) };
        if (_extraRoots.TryGetValue(rule.Id, out var extras))
            foreach (var ex in extras)
            {
                if (string.IsNullOrWhiteSpace(ex)) continue;
                var exExpanded = _safety.Expand(ex.Trim());
                if (exExpanded == null) continue;
                if (ChatDataFamily.IsFamily(rule.Id))
                {
                    var selfName = Path.GetFileName(exExpanded.TrimEnd('\\', '/'));
                    foreach (var cand in ExtraRoots.ExpansionSubs(target))
                        pairs.Add((exExpanded, cand.Sub, cand.AccountSelf ? selfName : null));
                }
                else pairs.Add((exExpanded, ExtraRoots.Remainder(target.Sub), null));
            }
        // 混合路线预算按「目标」建（v0.3.25.0）：默认根＋全部替代根的
        // 扫描对共享一份——累计枚举文件数/耗时任一越线即升级；升级后
        // 本目标余下目录直接走索引，不再逐个试探。无索引供给不建。
        _budget = _indexProvider != null ? new TargetBudget() : null;
        try
        {
            foreach (var (root, sub, accountSelf) in pairs)
                ScanTargetPair(rule, target, root, sub, result, ct, ref anyDirFound, accountSelf);
        }
        finally { _budget = null; }
    }

    /// <summary>单目标混合路线预算：Visited＝本目标整棵目标树累计已
    /// 枚举文件数（命中与否都算，枚举本身才是成本；跨全部子目录节点
    /// 累加、每目标独立一份——并行规则各用各的 Scanner、计数天然隔离）；
    /// Sw＝自本目标开始累计的耗时秒表（同样跨节点不重置）；预算检查
    /// 打点挂在 Visited 的累计值上（每累计 256 个文件查一次，
    /// v0.3.26.0 改，.25 挂单目录计数是群图片类多小子目录树永不达阈
    /// 的病根）；Armed＝当前这次遍历是否受预算管辖（升级后的无预算
    /// 重走/索引重走期间关掉，防二次触发）；Escalated＝本目标已升级
    /// 过；ProviderDead＝升级时索引建不出/不含目标目录，本目标余下
    /// 目录全程遍历、不再反复试建。</summary>
    private sealed class TargetBudget
    {
        public readonly Stopwatch Sw = Stopwatch.StartNew();
        public long Visited;
        public bool Armed = true;
        public bool Escalated;
        public bool ProviderDead;
    }
    private TargetBudget? _budget;

    /// <summary>预算越线信号（控制流异常，只在本类内捕获）：抛出点在
    /// Walk 的文件循环里，暂存结果随栈展开一并丢弃，目录改走索引重收。</summary>
    private sealed class EscalateSignal : Exception { }

    private void ScanTargetPair(CleanRule rule, RuleTarget target, string root, string sub,
                                ItemScanResult result, CancellationToken ct, ref bool anyDirFound,
                                string? accountSelf = null)
    {
        // 子目录解析（v0.3.25.0 混合路线）：索引已建好（Peek 命中）且含
        // 这个根，才用索引解析；没建好一律磁盘解析——解析只枚举目录、
        // 开销小，绝不为它触发整卷建索引。收集走哪条路由在收集点按
        // 目录逐个判（CollectForDir：索引直达/遍历先行＋预算升级）。
        var peeked = PeekIndex(root);
        var dirs = peeked != null && peeked.ContainsDir(root)
            ? ResolveSubDirsIndexed(root, sub, result, peeked)
            : ResolveSubDirs(root, sub, result);
        foreach (var dir in dirs)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(dir)) continue;
            anyDirFound = true;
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
            // 按账号出数（v0.3.18.0）：Sub 第一个通配段命中的目录名即账号
            // （QQ/微信的账号文件夹）；算不出就留空，呈现层不分账号。
            // 多层展开的「账号夹本身」候选（v0.3.21.0）没有通配段可取，
            // 账号即用户根的文件夹名，由 ScanTarget 以 accountSelf 兜底。
            var account = AccountSegment(root, sub, scanDir);
            if (account.Length == 0 && accountSelf != null) account = accountSelf;
            CollectForDir(rule, target, root, dir, scanDir, minAge, result, ct, account);
        }
    }

    /// <summary>
    /// 单目录收集分发（v0.3.25.0 混合路线核心）：
    /// ①索引直达——索引已建好、含本目录、链接闸没改道：直接查表，
    ///   零遍历（同卷大目标升级后余下目录都走这里）；
    /// ②遍历先行——索引没建好时先遍历，但收进暂存结果并受本目标预算
    ///   管辖；预算越线（EscalateSignal）即整目录丢弃暂存、建/取索引
    ///   改走查表重收，升级事件记进 Escalations 供宿主写明细日志；
    /// ③升级失败兜底——索引建不出或不含本目录：关掉预算、用真实结果
    ///   全程遍历重收（数字以遍历为准的既有纪律），且本目标余下目录
    ///   不再反复试建（ProviderDead）。
    /// 无索引供给、链接闸改道（scanDir≠dir）两种情形恒走全程遍历，
    /// 与 v0.3.24.0 的回落口径一致。取消令牌贯穿遍历段与索引段：
    /// 两段的收集循环都逐批查 ct，升级中的 Get 建索引同样吃 ct
    /// （OCE 不吞、直穿上去）。
    /// </summary>
    private void CollectForDir(CleanRule rule, RuleTarget target, string root, string dir, string scanDir,
                               double minAge, ItemScanResult result, CancellationToken ct, string account)
    {
        var vol = Path.GetPathRoot(root) ?? root;
        var ready = PeekIndex(root);
        if (ready != null && scanDir == dir && ready.ContainsDir(scanDir))
        {
            IndexVolumesUsed.Add(vol);
            CollectMode(scanDir, target, minAge, result, ready, ct, account);
            return;
        }
        TraversalVolumesUsed.Add(vol);
        var budget = _budget;
        if (_indexProvider == null || scanDir != dir || budget == null || budget.ProviderDead)
        {
            CollectMode(scanDir, target, minAge, result, null, ct, account);
            return;
        }
        if (budget.Escalated)
        {
            var built = GetIndex(root, ct);
            if (built != null && built.ContainsDir(scanDir))
            {
                IndexVolumesUsed.Add(vol);
                CollectMode(scanDir, target, minAge, result, built, ct, account);
            }
            else
            {
                budget.ProviderDead = true;
                CollectMode(scanDir, target, minAge, result, null, ct, account);
            }
            return;
        }
        var scratch = new ItemScanResult { Rule = rule };
        try
        {
            CollectMode(scanDir, target, minAge, scratch, null, ct, account);
        }
        catch (EscalateSignal)
        {
            budget.Escalated = true;
            Escalations.Add(new ScanEscalation(rule.Id, scanDir, budget.Visited, budget.Sw.ElapsedMilliseconds));
            var built = GetIndex(root, ct);
            budget.Armed = false; // 重收（任一路线）不再受预算管辖，防二次触发
            try
            {
                if (built != null && built.ContainsDir(scanDir))
                {
                    IndexVolumesUsed.Add(vol);
                    CollectMode(scanDir, target, minAge, result, built, ct, account);
                }
                else
                {
                    budget.ProviderDead = true;
                    CollectMode(scanDir, target, minAge, result, null, ct, account);
                }
            }
            finally { budget.Armed = true; }
            return;
        }
        MergeScratch(result, scratch);
    }

    /// <summary>按目标模式收集一个目录：index 非空走查表、为空走遍历，
    /// 三种模式与两条路线的对应与 v0.3.24.0 一一相同。</summary>
    private void CollectMode(string scanDir, RuleTarget target, double minAge, ItemScanResult result,
                             VolumeIndex? index, CancellationToken ct, string account)
    {
        switch (target.Mode)
        {
            case TargetMode.FilesOnly:
                if (index != null) CollectFilesIndexed(scanDir, recursive: false, target, minAge, result, index, ct, account);
                else CollectFiles(scanDir, recursive: false, target, minAge, result, ct, account);
                break;
            case TargetMode.Tree:
                if (index != null) CollectFilesIndexed(scanDir, recursive: true, target, minAge, result, index, ct, account);
                else CollectFiles(scanDir, recursive: true, target, minAge, result, ct, account);
                break;
            case TargetMode.ChildDirs:
                if (index != null) CollectChildDirsIndexed(scanDir, target, minAge, result, index, ct, account);
                else CollectChildDirs(scanDir, target, minAge, result, ct, account);
                break;
        }
    }

    /// <summary>暂存结果并入正式结果（混合路线遍历先行段专用）：文件、
    /// 跳过计数、警告、命中目录四样，逐项同口径累加。</summary>
    private static void MergeScratch(ItemScanResult into, ItemScanResult scratch)
    {
        into.Files.AddRange(scratch.Files);
        into.Skips.Merge(scratch.Skips);
        into.Warnings.AddRange(scratch.Warnings);
        into.HitDirs.AddRange(scratch.HitDirs);
    }

    /// <summary>只取已建好的卷索引（绝不触发建）：无供给/无卷根/未建/
    /// 供给异常 → null。</summary>
    private VolumeIndex? PeekIndex(string rootExpanded)
    {
        if (_indexProvider == null) return null;
        var vol = Path.GetPathRoot(rootExpanded);
        if (string.IsNullOrEmpty(vol)) return null;
        try { return _indexProvider.Peek(vol); } catch { return null; }
    }

    /// <summary>取卷索引、没有就建（整卷读 $MFT，只许升级路径调）：
    /// 建失败/供给异常 → null（调用方回落遍历）；取消不吞——OCE 直穿，
    /// 取消必须在建索引段同样立即生效。</summary>
    private VolumeIndex? GetIndex(string rootExpanded, CancellationToken ct)
    {
        if (_indexProvider == null) return null;
        var vol = Path.GetPathRoot(rootExpanded);
        if (string.IsNullOrEmpty(vol)) return null;
        try { return _indexProvider.Get(vol, ct); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>路径的末段名（两种分隔符都认：索引条目是 Windows 形态，
    /// 自测夹具条目是本机形态）。</summary>
    private static string NameOf(string path)
    {
        var t = path.TrimEnd('\\', '/');
        int i = t.LastIndexOfAny(new[] { '\\', '/' });
        return i >= 0 ? t[(i + 1)..] : t;
    }

    /// <summary>索引版 Sub 解析：与 ResolveSubDirs 逐段同口径——字面段直拼、
    /// 通配段按目录名匹配、链接目录跳过计数。通配段的基目录在快照里没有
    /// （快照之后新建的）时，这一支回落磁盘枚举，不许因为用了索引而漏扫。</summary>
    private IEnumerable<string> ResolveSubDirsIndexed(string root, string sub, ItemScanResult result, VolumeIndex index)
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
                    if (!index.ContainsDir(baseDir))
                    {
                        if (!Directory.Exists(baseDir)) continue;
                        IEnumerable<string> diskDirs;
                        try { diskDirs = Directory.EnumerateDirectories(baseDir); } catch { result.Skips.InUseOrDenied++; continue; }
                        foreach (var d in diskDirs)
                        {
                            if (!GlobMatch(Path.GetFileName(d), seg)) continue;
                            if (IsReparse(d)) { result.Skips.ReparseSkipped++; continue; }
                            next.Add(d);
                        }
                        continue;
                    }
                    foreach (var e in index.DirsIn(baseDir))
                    {
                        if (!GlobMatch(NameOf(e.FullPath), seg)) continue;
                        if (e.IsReparse) { result.Skips.ReparseSkipped++; continue; }
                        next.Add(e.FullPath);
                    }
                }
                else next.Add(Path.Combine(baseDir, seg));
            }
            current = next;
            if (current.Count == 0) break;
        }
        return current;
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

    /// <summary>
    /// 账号归属（纯函数，v0.3.18.0）：已解析的目标目录相对 Root 的段序列
    /// 应与 Sub 的段序列等长，取 Sub 里第一个通配段（* 或 ?）对应的实际
    /// 段为账号名（如 Tencent Files\*\Image\Group → 账号文件夹名）。
    /// 无通配段、段数对不上 → 空串（不分账号）。
    /// </summary>
    public static string AccountSegment(string root, string? sub, string dir)
    {
        if (string.IsNullOrWhiteSpace(sub)) return "";
        var subSegs = sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int glob = Array.FindIndex(subSegs, s => s.Contains('*') || s.Contains('?'));
        if (glob < 0) return "";
        string rel;
        try { rel = Path.GetRelativePath(root, dir); } catch { return ""; }
        var relSegs = rel.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (relSegs.Length != subSegs.Length) return "";
        var acc = relSegs[glob];
        return acc is "." or ".." ? "" : acc;
    }

    private void CollectChildDirs(string dir, RuleTarget target, double minAge, ItemScanResult result, CancellationToken ct,
                                  string account = "")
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
            CollectFiles(sub, recursive: true, target, minAge, result, ct, account);
        }
    }

    private static DateTime SafeDirTime(string dir)
    {
        try { return Directory.GetLastWriteTimeUtc(dir); } catch { return DateTime.MinValue; }
    }

    private void CollectFiles(string dir, bool recursive, RuleTarget target, double minAge, ItemScanResult result,
                              CancellationToken ct = default, string account = "")
    {
        // 按目录分组以便 KeepNewest（保留最新 N 份，如日志）
        var byDir = new Dictionary<string, List<FileHit>>(StringComparer.OrdinalIgnoreCase);
        Walk(dir, recursive, target, minAge, result, byDir, ct, account);
        FinishByDir(byDir, target, result);
    }

    /// <summary>按目录分组后的统一收尾（遍历与索引两路共用，保证 KeepNewest
    /// 口径逐字一致）：每组按修改时间降序，保留最新 KeepNewest 份并留一行
    /// 说明，其余进结果。</summary>
    private static void FinishByDir(Dictionary<string, List<FileHit>> byDir, RuleTarget target, ItemScanResult result)
    {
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

    // ---------------- MFT 索引收集（v0.3.24.0）：与遍历逐项同口径 ----------------
    // 年龄门槛、黑名单、链接跳过、文件模式/排除通配、KeepNewest、
    // KeepNewestDirs、HitDirs、tick 计数，全部照 Walk/CollectFiles/
    // CollectChildDirs 的判定顺序复刻；差别只有数据来源（快照条目 vs
    // 磁盘枚举）与两处固有口径差，如实记档：①条目修改时间取 $FILE_NAME
    // 时间（遍历取 FileInfo 的 $STANDARD_INFORMATION 时间），极少数文件
    // 两者会分叉，年龄门槛与按月分桶的边界文件可能不同；②目录修改时间
    // （KeepNewestDirs 排序）同理。清理执行不读索引：执行时逐个按真实
    // 文件处理，清单之后已消失/已变动的文件在移入隔离区时落 Failed、
    // 不会误删；模式类规则的裁剪由宿主在执行前对清单再走一遍 Filter。

    private void CollectFilesIndexed(string dir, bool recursive, RuleTarget target, double minAge, ItemScanResult result,
                                     VolumeIndex index, CancellationToken ct, string account)
    {
        var byDir = new Dictionary<string, List<FileHit>>(StringComparer.OrdinalIgnoreCase);
        WalkIndexed(dir, recursive, target, minAge, result, index, byDir, ct, account);
        FinishByDir(byDir, target, result);
    }

    private void WalkIndexed(string dir, bool recursive, RuleTarget target, double minAge, ItemScanResult result,
                             VolumeIndex index, Dictionary<string, List<FileHit>> byDir, CancellationToken ct, string account)
    {
        ct.ThrowIfCancellationRequested();
        int inDir = 0;
        foreach (var e in index.FilesIn(dir))
        {
            if ((++inDir & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            var name = NameOf(e.FullPath);
            if (!string.IsNullOrEmpty(target.FilePattern) && !GlobMatch(name, target.FilePattern)) continue;
            if (!string.IsNullOrEmpty(target.ExcludeFilePattern) && GlobMatch(name, target.ExcludeFilePattern)) continue;
            var hit = CheckFileIndexed(e, minAge, result, account);
            if (hit != null)
            {
                if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = new List<FileHit>();
                list.Add(hit);
                if (_tick != null && ++_tickFound % 4096 == 0)
                    _tick.Invoke(_tickDone, _tickTotal, _tickFound);
            }
        }
        if (!recursive) return;
        foreach (var sub in index.DirsIn(dir))
        {
            if (sub.IsReparse) { result.Skips.ReparseSkipped++; continue; }
            WalkIndexed(sub.FullPath, recursive, target, minAge, result, index, byDir, ct, account);
        }
    }

    private FileHit? CheckFileIndexed(RawEntry e, double minAge, ItemScanResult result, string account)
    {
        if (e.IsReparse) { result.Skips.ReparseSkipped++; return null; }
        if (PathSafety.IsBlacklisted(e.FullPath, out _)) { result.Skips.Blacklisted++; return null; }
        var age = (_utcNow() - e.LastWriteUtc).TotalHours;
        if (age < minAge) { result.Skips.TooYoung++; return null; }
        return new FileHit { Path = e.FullPath, Size = e.Size, LastWriteUtc = e.LastWriteUtc, Account = account };
    }

    private void CollectChildDirsIndexed(string dir, RuleTarget target, double minAge, ItemScanResult result,
                                         VolumeIndex index, CancellationToken ct, string account)
    {
        var subs = index.DirsIn(dir).ToList();
        // KeepNewestDirs 与遍历同口径：按子目录修改时间保留最新 N 个整体
        // 不动（时间同分时路径降序兜底，与 CollectChildDirs 一致）。
        if (target.KeepNewestDirs > 0 && subs.Count > 0)
        {
            var ordered = subs
                .Select(s => (Entry: s, Time: s.LastWriteUtc))
                .OrderByDescending(x => x.Time)
                .ThenByDescending(x => x.Entry.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var kept = ordered.Take(target.KeepNewestDirs).Select(x => x.Entry).ToList();
            subs = ordered.Skip(target.KeepNewestDirs).Select(x => x.Entry).ToList();
            result.Warnings.Add($"已保留最新 {kept.Count} 个子目录不清理：{string.Join("、", kept.Select(k => NameOf(k.FullPath)))}");
        }
        foreach (var sub in subs)
        {
            ct.ThrowIfCancellationRequested();
            if (sub.IsReparse) { result.Skips.ReparseSkipped++; continue; }
            if (PathSafety.IsBlacklisted(sub.FullPath, out _)) { result.Skips.Blacklisted++; continue; }
            result.HitDirs.Add(sub.FullPath);
            CollectFilesIndexed(sub.FullPath, recursive: true, target, minAge, result, index, ct, account);
        }
    }

    private void Walk(string dir, bool recursive, RuleTarget target, double minAge, ItemScanResult result,
                      Dictionary<string, List<FileHit>> byDir, CancellationToken ct = default, string account = "")
    {
        // 取消检查按目录层打点：整树收集（如残留送清的逐夹量大小）可能走很久，
        // 调用方给了令牌就必须能在中途停下，而不是把 UI 线程/任务拖到走完。
        ct.ThrowIfCancellationRequested();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); } catch { result.Skips.InUseOrDenied++; return; }
        int inDir = 0;
        foreach (var f in files)
        {
            // 混合路线预算计数：枚举到的每个文件都计入本目标预算
            // （命中与否都算——枚举本身才是遍历的成本），跨目录节点
            // 累计不重置（检查打点见下方累计口径）。
            if (_budget != null) _budget.Visited++;
            // B14（v0.3.23.0）：单个目录里百万级文件时，目录层的取消打点
            // 要等整层枚举完才生效——文件循环内每 256 个补一次检查，
            // 取消响应压回秒级；计数走本地变量，不碰共享状态。
            if ((++inDir & 0xFF) == 0)
                ct.ThrowIfCancellationRequested();
            // 混合路线预算检查（v0.3.26.0 改累计打点）：检查点改挂本
            // 目标的累计枚举数——每累计 256 个文件查一次，跨目录节点
            // 生效。.25 的检查点挂在单目录 inDir 上：一棵「数千个子目录、
            // 每个都不足 256 个文件」的树（QQ 群图片正是此形）永远走
            // 不到检查点，阈值形同虚设、整树硬遍历（.25 真机专清
            // 140,881 ms 对 .24 的 32,228 ms 实锤）。累计口径下文件数/
            // 耗时任一越线即抛 EscalateSignal，本目录改走 MFT 索引
            // 重收；取消检查在前，取消优先于升级。已升级/供给已死的
            // 目标不再触发：那两条路的目录是直收（非暂存）模式，信号
            // 无人接、会穿出扫描——.25 的单目录打点下窗口极小，累计
            // 打点后必须把这道闸补严。
            if (_budget is { Armed: true } b && !b.Escalated && !b.ProviderDead && (b.Visited & 0xFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
                if (b.Visited >= _escalateFileThreshold || b.Sw.ElapsedMilliseconds >= _escalateMsThreshold)
                    throw new EscalateSignal();
            }
            var name = Path.GetFileName(f);
            if (!string.IsNullOrEmpty(target.FilePattern) && !GlobMatch(name, target.FilePattern)) continue;
            // 排除通配（v0.3.18.0）：命中即不收（如 QQ 根直属落点的 *.db 红线）
            if (!string.IsNullOrEmpty(target.ExcludeFilePattern) && GlobMatch(name, target.ExcludeFilePattern)) continue;
            var hit = CheckFile(f, minAge, result, account);
            if (hit != null)
            {
                if (!byDir.TryGetValue(dir, out var list)) byDir[dir] = list = new List<FileHit>();
                list.Add(hit);
                // 进度 tick 的文件计数在命中点累计（KeepNewest 保留份在
                // CollectFiles 才裁，口径是「已发现」不是「最终收录」，
                // 单调不减）；每 4096 个补报一次，大目标里百分比也动。
                if (_tick != null && ++_tickFound % 4096 == 0)
                    _tick.Invoke(_tickDone, _tickTotal, _tickFound);
            }
        }
        if (!recursive) return;
        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(dir); } catch { result.Skips.InUseOrDenied++; return; }
        foreach (var sub in subs)
        {
            if (IsReparse(sub)) { result.Skips.ReparseSkipped++; continue; }
            Walk(sub, recursive, target, minAge, result, byDir, ct, account);
        }
    }

    private FileHit? CheckFile(string path, double minAge, ItemScanResult result, string account = "")
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists) return null; } catch { result.Skips.InUseOrDenied++; return null; }
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) { result.Skips.ReparseSkipped++; return null; }
        if (PathSafety.IsBlacklisted(path, out _)) { result.Skips.Blacklisted++; return null; }
        var age = (_utcNow() - fi.LastWriteTimeUtc).TotalHours;
        if (age < minAge) { result.Skips.TooYoung++; return null; }
        return new FileHit { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc, Account = account };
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
        // F1 残口（A4，v0.3.23.0）：旧口径异常即 return false（fail-open）——
        // 链中任一级属性读失败（拒绝访问/瞬时 IO），整条链就不再走最终
        // 路径复检、枚举照常跟随。改为 fail-closed：查不动就按「是链接」
        // 处理，全部调用点的语义都是「true＝跳过」，方向一致地保守。
        catch { return true; }
    }

    /// <summary>简单 glob：* 任意多字符，? 单字符，大小写不敏感。</summary>
    public static bool GlobMatch(string name, string pattern)
    {
        var rx = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(name, rx, RegexOptions.IgnoreCase);
    }
}
