using System.Diagnostics;

namespace CleanerEngine;

/// <summary>
/// 设备探活隔离（v0.3.7.7）：把 .7.6 在盘符清单上立的规矩推广到全应用——
/// 任何一个怪设备（坏 U 盘、空读卡器、掉线的外置盘、虚拟盘符）探活时
/// 抛错，只许跳过它自己，绝不许拖死任何整表/整页功能。
///
/// 本类只做纯粹的「逐项执行＋逐项结算」：单项抛错记一条失败 Outcome
/// （盘名＋异常类型＋原始消息＋耗时，全留痕供宿主打 [设备] 日志），
/// 整表永不抛、永不因为单项失败提前收摊。宿主把真实 DriveInfo 探活
/// 包成 Probe 交进来；自测用假探活（抛错/长耗时/中途消失）钉死口径。
///
/// 边界说清：探活在调用线程同步执行，单项若真卡死在内核 IO 里，
/// 托管代码谁也抢不回来——本类保证的是「抛错不传染、慢有耗时留痕」；
/// 真卡死靠各调用点探活前后的 [设备] 面包屑定位是哪块盘。
/// </summary>
public static class DriveGuard
{
    /// <summary>一项探活：Name 是盘符/设备名（日志与跳过留痕用），Run 是探活动作本身。</summary>
    public sealed record Probe<T>(string Name, Func<T> Run);

    /// <summary>
    /// 单项探活结果：Ok 时 Value 有效；失败时 ErrorType/ErrorMessage 是
    /// 原始异常（只进日志、不上 UI），ElapsedMs 是这一项的实测耗时。
    /// </summary>
    public sealed record Outcome<T>(string Name, bool Ok, T? Value, string? ErrorType, string? ErrorMessage, long ElapsedMs)
    {
        /// <summary>给日志用的一行跳过说明（成功项为空串）。</summary>
        public string SkipText => Ok ? "" : $"{Name} 跳过（{ErrorType}，耗时 {ElapsedMs}ms）：{ErrorMessage}";
    }

    /// <summary>逐项探活、逐项结算：按输入顺序返回全部 Outcome，本方法永不抛异常。</summary>
    public static List<Outcome<T>> ProbeAll<T>(IEnumerable<Probe<T>> probes)
    {
        var outcomes = new List<Outcome<T>>();
        foreach (var p in probes)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var v = p.Run();
                sw.Stop();
                outcomes.Add(new Outcome<T>(p.Name, true, v, null, null, sw.ElapsedMilliseconds));
            }
            catch (Exception ex)
            {
                sw.Stop();
                outcomes.Add(new Outcome<T>(p.Name, false, default, ex.GetType().Name, ex.Message, sw.ElapsedMilliseconds));
            }
        }
        return outcomes;
    }

    /// <summary>一次探活取齐的盘面事实（避免为不同字段反复探活、反复卡）。
    /// TotalBytes 是 v0.3.7.8 追加的第四字段（首页/盘点/报告要总容量），
    /// 带默认值——.7.7 的三参构造点与自测不受影响。</summary>
    public readonly record struct DriveFacts(bool IsFixed, bool IsReady, long FreeBytes, long TotalBytes = 0);

    /// <summary>
    /// 从探活结果里挑「空间最宽裕的固定且就绪盘」的盘名（隔离区选盘口径）：
    /// 探活失败的、非固定的、未就绪的一律不候选；无候选返回 null，
    /// 由调用方回落系统盘——回落也在调用方留痕。
    /// </summary>
    public static string? PickRoomiestFixed(IReadOnlyList<Outcome<DriveFacts>> outcomes)
    {
        string? best = null;
        long bestFree = -1;
        foreach (var o in outcomes)
        {
            if (!o.Ok) continue;
            var f = o.Value;
            if (!f.IsFixed || !f.IsReady) continue;
            if (f.FreeBytes > bestFree) { bestFree = f.FreeBytes; best = o.Name; }
        }
        return best;
    }
}
