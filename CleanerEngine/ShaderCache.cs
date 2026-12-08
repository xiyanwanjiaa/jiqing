namespace CleanerEngine;

/// <summary>
/// 按日期的四种清理模式（v0.3.9.0 为着色器缓存立，用户口径修正；v0.3.10.0
/// 起 QQ 群文件同享；v0.3.24.0 补第四种「不删除」，用户 15:53 亲点——想
/// 单独清图片或视频时，把另一边设成不删除即可）：全部删除（整树清，与
/// 旧行为一致）/ 仅删 30 天前的文件（默认——着色器侧是最近玩过的游戏不
/// 触发重新编译，群文件侧是只清老群文件）/ 按月清理（按文件最后修改时
/// 间分桶，用户勾选月份）/ 不删除（整项跳过：过滤结果恒为空，宿主侧
/// 合计与确认弹窗天然不出现这一项）。判定
/// 全是纯函数：月份按本地时间归桶（用户眼里的「几月」是本地月份），30 天
/// 边界按 UTC 时刻算（LastWriteUtc 与 utcNow 同轴）。宿主扫描侧只管把
/// 文件收齐，选哪种模式由前端传回、宿主在执行前用 Filter 裁剪——扫描
/// 结果本身永远是全量，模式切换不重扫。类名沿用 ShaderCache（首批适用
/// 对象），名单以 RuleIds 为准。
/// </summary>
public static class ShaderCache
{
    /// <summary>适用日期三模式的规则（宿主 DTO 与执行过滤共用同一份名单）：
    /// 着色器五条＋QQ 群图片/群视频（v0.3.10.0 群项入名单；v0.3.17.0 群内容
    /// 拆三挡后由 qq.group.images/qq.group.videos 两条继承，群文件/文档转
    /// 三档仅报告、不给删除入口故不入名单——它的按月分布走报告行呈现）。
    /// v0.3.18.0 专项大改：QQ 私聊图片/视频（qq.chat.images/qq.chat.videos）
    /// 与微信聊天图片/视频（wechat.chat.images/wechat.chat.videos）同形态
    /// 入名单——聊天图视频按月堆积，卡面自带模式下拉＋按月勾选。
    /// v0.3.21.0：QQ NT 图片/视频（qq.nt.images/qq.nt.videos）同形态入
    /// 名单——NT 的 nt_data 本就按月分夹（YYYY-MM），与按月模式天然对齐。</summary>
    public static readonly string[] RuleIds =
        { "gpu.nvidia.cache", "gpu.amd.cache", "gpu.intel.cache", "gpu.d3d.cache", "game.steam.shadercache",
          "qq.group.images", "qq.group.videos",
          "qq.chat.images", "qq.chat.videos", "wechat.chat.images", "wechat.chat.videos",
          "qq.nt.images", "qq.nt.videos" };

    public static bool IsShaderRule(string? ruleId) => ruleId != null && RuleIds.Contains(ruleId);

    /// <summary>「仅删 30 天前」的年龄门槛（天）。</summary>
    public const int AgeDays = 30;

    public enum Mode { All, Age30, Months, None }

    /// <summary>模式字符串解析（前端传 all/age30/months/none；未知值回落默认 Age30，宁可少清）。</summary>
    public static Mode ParseMode(string? s) => s switch
    {
        "all" => Mode.All,
        "months" => Mode.Months,
        "none" => Mode.None,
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
            case Mode.None:
                return new List<FileHit>();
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
