using System.Text.Json;

namespace CleanerWeb;

/// <summary>
/// 清理完成标记（v0.3.8，B2 回涨榜的基线锚）：每次真实清理完成时落一条
/// （时间＋预计释放量），存在数据目录的 clean-markers.json 里，最多留 50 条。
/// 空间分析的回涨榜据此判断：两次快照之间若有过清理，基线口径就写
/// 「上次清理之后回涨了多少」，并把当时释放量与回涨量摆在一起。
/// 只是记账——不触发任何后台动作；读写失败一律静默降级，回涨榜回落
/// 「与上次分析对比」的旧口径，绝不拖累清理与分析主流程。
/// </summary>
public static class CleanMarkers
{
    public sealed class Marker
    {
        public DateTime TimeUtc { get; set; }
        public long FreedBytes { get; set; }
    }

    private static string FilePath => Path.Combine(WebState.DataDir, "clean-markers.json");
    private const int MaxKeep = 50;

    public static void Append(DateTime timeUtc, long freedBytes)
    {
        try
        {
            var list = Load();
            list.Add(new Marker { TimeUtc = timeUtc, FreedBytes = freedBytes });
            list = list.OrderBy(m => m.TimeUtc).TakeLast(MaxKeep).ToList();
            Directory.CreateDirectory(WebState.DataDir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* 记账失败不拖累清理 */ }
    }

    public static List<Marker> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<Marker>();
            return JsonSerializer.Deserialize<List<Marker>>(File.ReadAllText(FilePath)) ?? new List<Marker>();
        }
        catch { return new List<Marker>(); }
    }

    /// <summary>落在 (fromUtc, toUtc] 之间的最近一次清理；没有返回 null。</summary>
    public static Marker? LatestBetween(DateTime fromUtc, DateTime toUtc)
        => Load().Where(m => m.TimeUtc > fromUtc && m.TimeUtc <= toUtc)
                 .OrderByDescending(m => m.TimeUtc).FirstOrDefault();
}
