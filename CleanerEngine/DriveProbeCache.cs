namespace CleanerEngine;

/// <summary>
/// 探活结果缓存＋调度策略（v0.3.7.8，纯逻辑、无 IO）：「探活全异步、界面
/// 永不等盘」的策略核心。真机定案（2026-12-06 诊断包 1114）：未就绪的
/// 映射网络盘 Z: 冷探活一次在系统层等 21–45 秒，.7.7 的同步探活点
/// （Init 选盘、SystemSpace.GetState）一摸就把启动/桥接消息泵堵死；
/// 系统给 Z: 建了负缓存之后再探只要 1ms——本类就是把这层缓存收进
/// 程序自己手里，不再赌操作系统的脸色。
///
/// 口径：
/// - 成功结果按 PositiveTtl（默认 60 秒）算新鲜；失败/未就绪结果按
///   NegativeTtl（默认 5 分钟）算新鲜——负结果在 TTL 内**绝不重复冷探**
///   （哪怕调用方声称是「显式刷新」：切页重进若每次都绕过负 TTL，
///   翻几页就会攒出一排 21 秒的僵尸探活，正是本版要灭的形状）。
/// - 同一盘同时只许一轮探活在飞（TryBeginProbe 去重）；每轮带代际号，
///   超时被宿主放弃（FailProbe 以 ProbeTimeout 落负条目）之后，迟到的
///   真结果按代际不符丢弃——宁可下轮重探（届时系统负缓存多半已生效、
///   是毫秒级），也不让过期结果覆盖新状态。
/// - 本类只管账本：谁去探、何时探、结果怎么用，全在宿主 DriveProbeHub；
///   时钟由调用方注入（UtcNow 参数），自测用假时钟钉死全部 TTL 口径。
/// </summary>
public sealed class DriveProbeCache
{
    public static readonly TimeSpan DefaultPositiveTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultNegativeTtl = TimeSpan.FromMinutes(5);

    /// <summary>一盘的最近一次探活结算。Failed 的条目就是负缓存本体；
    /// HasFacts 区分「探成功但盘未就绪」（Facts 有效、IsReady=false，
    /// 同样按负 TTL 对待——未就绪就是冷探活的起因）与「探活本身抛错」。</summary>
    public sealed record Entry(
        string Name,
        bool HasFacts,
        DriveGuard.DriveFacts Facts,
        bool Failed,
        string? ErrorType,
        string? ErrorMessage,
        long ElapsedMs,
        DateTime UtcAt)
    {
        /// <summary>这条结果是否还值得按「别再探了」对待：失败条目看负
        /// TTL；成功但未就绪的盘同理（反复探它只会反复卡）；成功且就绪
        /// 的盘看正 TTL。</summary>
        public bool SuppressesProbe(DateTime nowUtc, TimeSpan positiveTtl, TimeSpan negativeTtl)
        {
            var age = nowUtc - UtcAt;
            if (Failed || !Facts.IsReady) return age < negativeTtl;
            return age < positiveTtl;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private int _generation;

    public TimeSpan PositiveTtl { get; }
    public TimeSpan NegativeTtl { get; }

    public DriveProbeCache(TimeSpan? positiveTtl = null, TimeSpan? negativeTtl = null)
    {
        PositiveTtl = positiveTtl ?? DefaultPositiveTtl;
        NegativeTtl = negativeTtl ?? DefaultNegativeTtl;
    }

    /// <summary>最近一次结算（不管新旧）；从没探过返回 null。纯内存读，永不阻塞。</summary>
    public Entry? GetLastKnown(string name)
    {
        lock (_lock) { return _entries.TryGetValue(name, out var e) ? e : null; }
    }

    /// <summary>全部已结算条目快照（宿主拼盘表/选盘复核用）。</summary>
    public List<Entry> SnapshotAll()
    {
        lock (_lock) { return _entries.Values.ToList(); }
    }

    public bool IsInFlight(string name)
    {
        lock (_lock) { return _inFlight.ContainsKey(name); }
    }

    /// <summary>
    /// 尝试开一轮新探活。被拒的情形：①该盘已有探活在飞；②最近结果仍
    /// 压着探活（SuppressesProbe）——其中负结果（失败/未就绪）**不许**
    /// 被 bypassPositiveTtl 绕过，正结果可被绕过（显式刷新先行）。
    /// 成功时给出本轮代际号，结算必须带同一代际号回来。
    /// </summary>
    public bool TryBeginProbe(string name, DateTime nowUtc, bool bypassPositiveTtl, out int generation)
    {
        lock (_lock)
        {
            generation = 0;
            if (_inFlight.ContainsKey(name)) return false;
            if (_entries.TryGetValue(name, out var e))
            {
                bool negative = e.Failed || !e.Facts.IsReady;
                if (e.SuppressesProbe(nowUtc, PositiveTtl, NegativeTtl) && (negative || !bypassPositiveTtl))
                    return false;
            }
            generation = ++_generation;
            _inFlight[name] = generation;
            return true;
        }
    }

    /// <summary>探活成功结算。代际不符（已被超时放弃/被新一轮顶替）返回
    /// false，结果丢弃——调用方不要拿它刷新任何界面。</summary>
    public bool CompleteProbe(string name, int generation, DriveGuard.DriveFacts facts, long elapsedMs, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (!_inFlight.TryGetValue(name, out var g) || g != generation) return false;
            _inFlight.Remove(name);
            _entries[name] = new Entry(name, true, facts, false, null, null, elapsedMs, nowUtc);
            return true;
        }
    }

    /// <summary>探活失败结算（含宿主超时放弃时以 ProbeTimeout 落账）：
    /// 写负条目，NegativeTtl 内不再冷探。代际不符同样丢弃。</summary>
    public bool FailProbe(string name, int generation, string errorType, string errorMessage, long elapsedMs, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (!_inFlight.TryGetValue(name, out var g) || g != generation) return false;
            _inFlight.Remove(name);
            _entries[name] = new Entry(name, false, default, true, errorType, errorMessage, elapsedMs, nowUtc);
            return true;
        }
    }

    /// <summary>
    /// 外部直读（如清理前后量可用空间）拿到新鲜事实时喂进缓存，省下一次
    /// 探活。该盘正有探活在飞时不抢——在飞那轮落账的数据只会更新。
    /// </summary>
    public void Observe(string name, DriveGuard.DriveFacts facts, long elapsedMs, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (_inFlight.ContainsKey(name)) return;
            _entries[name] = new Entry(name, true, facts, false, null, null, elapsedMs, nowUtc);
        }
    }

    /// <summary>作废一条已结算结果（清理后可用空间已变、设备插拔后重探
    /// 等场景）。在飞探活不受影响。</summary>
    public void Invalidate(string name)
    {
        lock (_lock) { _entries.Remove(name); }
    }
}

/// <summary>
/// 启动选盘纯逻辑（v0.3.7.8）：WebState.Init 的隔离区默认选盘只许用
/// 「逻辑盘符清单＋盘类型」做决定——盘类型是本地判断（内核按盘符直接
/// 给出，不触发设备往返），签名里根本没有 IsReady/容量这类会冷探活
/// 的入口，结构上保证启动路径零同步探活、系统盘回落有界完成。
/// 单个盘的类型判断抛错只跳过它自己；非系统固定盘按清单顺序取第一，
/// 一个都没有回落系统盘。
/// </summary>
public static class DriveSelection
{
    public static string PickStartupDrive(IEnumerable<string> logicalDrives, Func<string, DriveType?> driveTypeOf, string? systemRoot)
    {
        var sys = NormalizeRoot(systemRoot);
        foreach (var raw in logicalDrives)
        {
            var name = NormalizeRoot(raw);
            if (name == null || string.Equals(name, sys, StringComparison.OrdinalIgnoreCase)) continue;
            DriveType? t;
            try { t = driveTypeOf(name); } catch { continue; }
            if (t == DriveType.Fixed) return name;
        }
        return sys;
    }

    /// <summary>盘符根归一化：裸盘符补反斜杠、去尾部多余分隔；空/非法回 C:\。</summary>
    public static string NormalizeRoot(string? root)
    {
        var s = (root ?? "").Trim().TrimEnd('\\', '/');
        return s.Length == 0 ? @"C:\" : s + @"\";
    }
}
