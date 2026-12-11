using System.Diagnostics;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 盘属性探活中枢（v0.3.7.8）：全应用一切「摸盘属性」（IsReady、容量、
/// 卷标、格式）的唯一通道，与业务桥接彻底解耦——
///
/// - 对外读口径只有两个：逻辑盘符清单（纯内核清单、毫秒级）与探活
///   缓存的最近结算（纯内存）。任何页面进页都先拿这两样把数据出全，
///   永不等待探活本身；
/// - 探活在后台逐盘各开一条专用线程跑（不占线程池、不经桥接消息
///   泵），单盘硬超时 30 秒：超时以 ProbeTimeout 落负条目放行，僵尸
///   线程的迟到结果被代际校验丢弃；负结果 5 分钟内不重复冷探
///   （策略在引擎 DriveProbeCache，自测钉死）；
/// - 每轮有盘结算且盘面发生变化时触发 Updated，桥接层据此给前端推
///   drives.updated，页面再来取一次（那时读的仍是缓存，瞬时返回）。
///
/// 真机定案（2026-12-06 诊断包 1114）：未就绪映射盘 Z: 的冷探活在
/// 系统层耗时 21–45 秒——.7.7 的同步探活点因此堵死过启动与系统空间
/// 页；本中枢就是那一课的了结：探活再慢，也只慢它自己那条线程。
/// </summary>
public static class DriveProbeHub
{
    private static readonly DriveProbeCache Cache = new();
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>有盘结算并改变了盘面认知时触发（桥接层订阅后推前端）。</summary>
    public static event Action? Updated;

    private static string _lastSkipLogSignature = "";

    public static string SystemRoot() => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    /// <summary>逻辑盘符清单：纯内核清单、不探就绪；取不到时回落系统盘根，永不为空。</summary>
    public static List<string> LogicalNames()
    {
        try
        {
            var names = Environment.GetLogicalDrives().ToList();
            if (names.Count > 0) return names;
        }
        catch (Exception ex) { StartupLog.LogException("[设备] 取逻辑盘符清单失败（回落系统盘）", ex); }
        return new List<string> { SystemRoot() };
    }

    /// <summary>某盘最近一次探活结算（纯内存）；没探过返回 null。</summary>
    public static DriveProbeCache.Entry? Facts(string name) => Cache.GetLastKnown(name);

    /// <summary>
    /// 盘符下拉的快照清单：逻辑清单打底，只把「已探明未就绪/探活失败」
    /// 的盘剔出去；从没探过的盘乐观保留（分析入口还有目标校验兜底）。
    /// 剔完为空回落逻辑清单、再空回落系统盘根——永不为空（.7.6 口径）。
    /// </summary>
    public static List<AnalysisTarget.DriveChoice> SnapshotChoices()
    {
        var names = LogicalNames();
        var kept = names.Where(n =>
        {
            var e = Cache.GetLastKnown(n);
            return e == null || (!e.Failed && e.Facts.IsReady);
        }).ToList();
        if (kept.Count == 0) kept = names;
        return kept.Select(n => new AnalysisTarget.DriveChoice(
            n, string.Equals(n, SystemRoot(), StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>
    /// 系统空间页的固定盘列表：已探明的按事实（固定＋就绪）；从没探过
    /// 的盘只读一次盘类型（本地判断、不触发设备往返）乐观纳入固定盘。
    /// 名字带尾反斜杠（"C:\"），调用方按需 Trim。
    /// </summary>
    public static List<string> FixedReadyDrives()
    {
        var result = new List<string>();
        foreach (var n in LogicalNames())
        {
            var e = Cache.GetLastKnown(n);
            if (e != null)
            {
                if (!e.Failed && e.Facts.IsFixed && e.Facts.IsReady) result.Add(n);
                continue;
            }
            try { if (new DriveInfo(n).DriveType == DriveType.Fixed) result.Add(n); }
            catch { /* 盘类型都读不到：不纳入，探活轮会给它落账 */ }
        }
        return result;
    }

    /// <summary>
    /// 发起一轮后台探活刷新：在飞的、TTL 还压着的盘自动跳过（负结果
    /// 5 分钟内不重复冷探，bypassPositiveTtl 也绕不过负 TTL——见引擎
    /// DriveProbeCache 口径）。本方法本身只做账本登记＋开线程，瞬时返回。
    /// </summary>
    public static void RequestRefresh(bool bypassPositiveTtl = false)
    {
        var now = DateTime.UtcNow;
        var skippedByCache = new List<string>();
        foreach (var name in LogicalNames())
        {
            if (Cache.TryBeginProbe(name, now, bypassPositiveTtl, out var gen))
            {
                var capturedName = name;
                var capturedGen = gen;
                new Thread(() => ProbeOne(capturedName, capturedGen))
                { IsBackground = true, Name = "drive-probe" }.Start();
                new Thread(() => ProbeWatchdog(capturedName, capturedGen))
                { IsBackground = true, Name = "drive-probe-watchdog" }.Start();
            }
            else if (!Cache.IsInFlight(name) && Cache.GetLastKnown(name) is { } e
                     && e.SuppressesProbe(now, Cache.PositiveTtl, Cache.NegativeTtl)
                     && (e.Failed || !e.Facts.IsReady))
            {
                skippedByCache.Add(name);
            }
        }
        if (skippedByCache.Count > 0)
        {
            var signature = string.Join(",", skippedByCache);
            if (!string.Equals(signature, _lastSkipLogSignature, StringComparison.Ordinal))
            {
                _lastSkipLogSignature = signature;
                StartupLog.Stage($"[盘符] 本轮探活跳过（负缓存未到期，不重复冷探）：{signature}");
            }
        }
    }

    /// <summary>单盘探活（专用线程）：结算走引擎 DriveGuard 单项口径，
    /// 落账成功且盘面有变才通知；代际不符的迟到结果静默丢弃。</summary>
    private static void ProbeOne(string name, int generation)
    {
        var outcome = DriveGuard.ProbeAll(new[]
        {
            new DriveGuard.Probe<DriveGuard.DriveFacts>(name, () => ReadFacts(name))
        })[0];
        bool stored = outcome.Ok
            ? Cache.CompleteProbe(name, generation, outcome.Value, outcome.ElapsedMs, DateTime.UtcNow)
            : Cache.FailProbe(name, generation, outcome.ErrorType ?? "Error", outcome.ErrorMessage ?? "", outcome.ElapsedMs, DateTime.UtcNow);
        if (!stored) return; // 已被超时放弃/顶替：迟到结果不许覆盖新状态
        if (!outcome.Ok)
            StartupLog.Stage($"[设备] 探活 {name} 失败（{outcome.ErrorType}，耗时 {outcome.ElapsedMs}ms）：{outcome.ErrorMessage}");
        else if (!outcome.Value.IsReady)
            StartupLog.Stage($"[盘符] 探活 {name}：未就绪（耗时 {outcome.ElapsedMs}ms），负缓存 {DriveProbeCache.DefaultNegativeTtl.TotalMinutes:0} 分钟内不再冷探");
        else if (outcome.ElapsedMs >= 3000)
            StartupLog.Stage($"[盘符] 探活 {name} 慢完成 {outcome.ElapsedMs}ms");
        NotifyUpdated();
    }

    /// <summary>探活看门狗：超过硬超时未结算的，以 ProbeTimeout 落负
    /// 条目放行——界面与后续探活从此不再等它；真结果迟到后按代际丢弃。</summary>
    private static void ProbeWatchdog(string name, int generation)
    {
        Thread.Sleep(ProbeTimeout);
        if (Cache.FailProbe(name, generation, "ProbeTimeout",
                $"探活超过 {ProbeTimeout.TotalSeconds:0} 秒未返回", (long)ProbeTimeout.TotalMilliseconds, DateTime.UtcNow))
        {
            StartupLog.Stage($"[设备] 探活超时 {name}：{ProbeTimeout.TotalSeconds:0} 秒未返回，已放行（迟到结果将被丢弃）");
            NotifyUpdated();
        }
    }

    private static DriveGuard.DriveFacts ReadFacts(string name)
    {
        var di = new DriveInfo(name);
        var type = di.DriveType;
        bool ready = di.IsReady;
        long free = 0, total = 0;
        if (ready) { free = di.AvailableFreeSpace; total = di.TotalSize; }
        return new DriveGuard.DriveFacts(type == DriveType.Fixed, ready, free, total);
    }

    /// <summary>
    /// 可用空间读取（清理前后量测专用）：缓存有新鲜结算先用缓存；没有
    /// 就直读一次并把结果喂回缓存。直读只发生在清理这条用户主动发起的
    /// 后台链路上（不经桥接消息泵、不堵界面），且系统盘是本地固定盘、
    /// 直读毫秒级——慢盘的冷探活风险不在这条路上。
    /// </summary>
    public static long SafeFreeSpace(string root)
    {
        var e = Cache.GetLastKnown(root);
        if (e is { HasFacts: true } && e.Facts.IsReady) return e.Facts.FreeBytes;
        var sw = Stopwatch.StartNew();
        try
        {
            var facts = ReadFacts(root);
            sw.Stop();
            Cache.Observe(root, facts, sw.ElapsedMilliseconds, DateTime.UtcNow);
            return facts.IsReady ? facts.FreeBytes : -1;
        }
        catch (Exception ex)
        {
            StartupLog.LogException($"[设备] 读 {root} 可用空间失败（按未测得处理）", ex);
            return -1;
        }
    }

    /// <summary>作废某盘的缓存结算（清理后空间已变，下次读数重新量）。</summary>
    public static void Invalidate(string name) => Cache.Invalidate(name);

    /// <summary>
    /// 启动预热＋隔离区选盘复核：Init 完成后由 Program 调用——先把全盘
    /// 探活轮转起来（用户点开任何页面时缓存多半已热），再在后台等首轮
    /// 结算齐，复核「启动时的本地选盘」与「精查口径（最宽裕固定盘）」
    /// 是否一致；不一致只记日志、不自动搬家——隔离区可能已经存了数据，
    /// 搬家必须由用户在设置里自己改，程序不许自作主张。
    /// </summary>
    public static void WarmUp(string quarantineRoot, bool quarantineRootWasDefaulted)
    {
        RequestRefresh();
        if (!quarantineRootWasDefaulted) return;
        new Thread(() =>
        {
            try
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
                while (DateTime.UtcNow < deadline)
                {
                    var names = LogicalNames();
                    if (names.All(n => Cache.GetLastKnown(n) != null) && !names.Any(n => Cache.IsInFlight(n)))
                        break;
                    Thread.Sleep(500);
                }
                var outcomes = Cache.SnapshotAll()
                    .Select(e => new DriveGuard.Outcome<DriveGuard.DriveFacts>(
                        e.Name, !e.Failed && e.HasFacts, e.Facts,
                        e.ErrorType, e.ErrorMessage, e.ElapsedMs))
                    .ToList();
                var roomiest = DriveGuard.PickRoomiestFixed(outcomes);
                var currentRoot = Path.GetPathRoot(quarantineRoot);
                if (roomiest != null && currentRoot != null
                    && !string.Equals(roomiest, currentRoot, StringComparison.OrdinalIgnoreCase))
                {
                    StartupLog.Stage($"[启动] 极.后悔箱选盘复核：精查显示更宽裕的固定盘是 {roomiest}，本次已按 {currentRoot} 落位，不自动搬家（如需更换请在设置里改极.后悔箱位置）");
                }
                else
                {
                    StartupLog.Stage("[启动] 极.后悔箱选盘复核：与精查口径一致");
                }
            }
            catch (Exception ex) { StartupLog.LogException("[启动] 极.后悔箱选盘复核失败（不影响使用）", ex); }
        })
        { IsBackground = true, Name = "drive-warmup" }.Start();
    }

    private static void NotifyUpdated()
    {
        try { Updated?.Invoke(); } catch { /* 订阅方（桥接推送）出问题不许反噬探活线程 */ }
    }
}
