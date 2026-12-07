namespace CleanerEngine;

/// <summary>
/// 按日期的三种清理模式（v0.3.9.0 为着色器缓存立，用户口径修正；v0.3.10.0
/// 起 QQ 群文件同享）：全部删除（整树清，与旧行为一致）/ 仅删 30 天前的
/// 文件（默认——着色器侧是最近玩过的游戏不触发重新编译，群文件侧是只清
/// 老群文件）/ 按月清理（按文件最后修改时间分桶，用户勾选月份）。判定
/// 全是纯函数：月份按本地时间归桶（用户眼里的「几月」是本地月份），30 天
/// 边界按 UTC 时刻算（LastWriteUtc 与 utcNow 同轴）。宿主扫描侧只管把
/// 文件收齐，选哪种模式由前端传回、宿主在执行前用 Filter 裁剪——扫描
/// 结果本身永远是全量，模式切换不重扫。类名沿用 ShaderCache（首批适用
/// 对象），名单以 RuleIds 为准。
/// </summary>
public static class ShaderCache
{
    /// <summary>适用日期三模式的规则（宿主 DTO 与执行过滤共用同一份名单）：
    /// 着色器五条＋QQ 群图片/视频/文档（v0.3.10.0，用户拍板只上群这一项，
    /// QQ 个人聊天图片/接收文件与微信各行不在名单内）。</summary>
    public static readonly string[] RuleIds =
        { "gpu.nvidia.cache", "gpu.amd.cache", "gpu.intel.cache", "gpu.d3d.cache", "game.steam.shadercache",
          "qq.group" };

    public static bool IsShaderRule(string? ruleId) => ruleId != null && RuleIds.Contains(ruleId);

    /// <summary>「仅删 30 天前」的年龄门槛（天）。</summary>
    public const int AgeDays = 30;

    public enum Mode { All, Age30, Months }

    /// <summary>模式字符串解析（前端传 all/age30/months；未知值回落默认 Age30，宁可少清）。</summary>
    public static Mode ParseMode(string? s) => s switch
    {
        "all" => Mode.All,
        "months" => Mode.Months,
        _ => Mode.Age30
    };

    /// <summary>一个月份桶：键 yyyy-MM（本地时间），含文件数与总字节。</summary>
    public sealed class MonthBucket
    {
        public string Key { get; set; } = "";
        public int Count { get; set; }
        public long Bytes { get; set; }
    }

    /// <summary>文件的月份键：最后修改时间换到本地时间取年月。</summary>
    public static string MonthKey(DateTime lastWriteUtc)
        => lastWriteUtc.ToLocalTime().ToString("yyyy-MM");

    /// <summary>按月分桶：结果按月份从新到旧（用户先看到最近的月份）。</summary>
    public static List<MonthBucket> Bucketize(IEnumerable<FileHit> files)
    {
        var map = new Dictionary<string, MonthBucket>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            var key = MonthKey(f.LastWriteUtc);
            if (!map.TryGetValue(key, out var b)) { b = new MonthBucket { Key = key }; map[key] = b; }
            b.Count++;
            b.Bytes += f.Size;
        }
        return map.Values.OrderByDescending(b => b.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>30 天口径：最后修改距今 ≥30 天整才算「旧」（恰好 30 天整含在内）。</summary>
    public static bool IsOlderThan30Days(DateTime lastWriteUtc, DateTime utcNow)
        => lastWriteUtc <= utcNow.AddDays(-AgeDays);

    /// <summary>
    /// 按模式裁剪文件清单（清理执行与前端预览共用同一判定，不许两处漂移）：
    /// All＝原样全量（与旧整树清行为一致）；Age30＝只留 ≥30 天的；
    /// Months＝只留所选月份桶里的（没选任何月份＝空集，宁可不清）。
    /// </summary>
    public static List<FileHit> Filter(IEnumerable<FileHit> files, Mode mode, IReadOnlyCollection<string>? months, DateTime utcNow)
    {
        var list = files as List<FileHit> ?? files.ToList();
        switch (mode)
        {
            case Mode.All:
                return new List<FileHit>(list);
            case Mode.Months:
                if (months == null || months.Count == 0) return new List<FileHit>();
                var set = new HashSet<string>(months, StringComparer.Ordinal);
                return list.Where(f => set.Contains(MonthKey(f.LastWriteUtc))).ToList();
            default:
                return list.Where(f => IsOlderThan30Days(f.LastWriteUtc, utcNow)).ToList();
        }
    }
}
