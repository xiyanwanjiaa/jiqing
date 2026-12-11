namespace CleanerEngine;

/// <summary>
/// Win11「时点还原」（Point-in-time restore）占用报告的纯判定（v0.3.28.0，
/// 自学轮 r21 候选、用户 2026-12-09 批准入列）：这是 Windows 11 24H2 起
/// 的新恢复功能——非托管家用/专业版、系统盘 ≥200 GB 时默认开启，每 24
/// 小时建一个还原点、保留 72 小时，上限默认 2%（下限 2 GB、封顶 50 GB）。
/// 还原点以卷影副本形式躺在 System Volume Information 里，和经典系统
/// 还原点共用同一套卷影存储，无法按文件拆分、更不能直接删——极清的
/// 角色只有「报出来＋指路设置」：设置 → 系统 → 恢复 → Point-in-time
/// restore 里能看占用、能把 Max usage 滑杆调低。本判定只管「该不该报」，
/// 读数（构建号/系统盘容量/卷影已用）由宿主喂进来；任一条件不满足就
/// 安静不命中（非 Win11 24H2、系统盘不够大、卷影没占到 1 GB 都不报）。
/// </summary>
public static class PitrLogic
{
    /// <summary>默认开启的最低系统盘容量：200 GB（微软官方口径）。</summary>
    public const long MinSystemDriveBytes = 200L * 1024 * 1024 * 1024;
    /// <summary>Win11 24H2 的构建号下限。</summary>
    public const int MinOsBuild = 26100;
    /// <summary>卷影已用低于这个数不值得报（与 wal 报告同口径 1 GB）。</summary>
    public const long ReportThresholdBytes = 1024L * 1024 * 1024;
    /// <summary>时点还原上限比例（默认 2%）与下限/封顶（微软官方口径）。</summary>
    public const double CapRatio = 0.02;
    public const long CapFloorBytes = 2L * 1024 * 1024 * 1024;
    public const long CapCeilingBytes = 50L * 1024 * 1024 * 1024;

    /// <summary>该不该报：Win11 24H2+ 且系统盘 ≥200 GB 且系统卷卷影已用 ≥1 GB。</summary>
    public static bool ShouldReport(int osBuild, long systemDriveBytes, long shadowUsedBytes)
        => osBuild >= MinOsBuild
           && systemDriveBytes >= MinSystemDriveBytes
           && shadowUsedBytes >= ReportThresholdBytes;

    /// <summary>按系统盘容量估算时点还原的上限（2%，下限 2 GB、封顶 50 GB）——
    /// 只是上限口径，不是实际占用；文案里两个数要分清，别拿上限吓人。</summary>
    public static long EstimatedCapBytes(long systemDriveBytes)
    {
        long cap = (long)(systemDriveBytes * CapRatio);
        if (cap < CapFloorBytes) cap = CapFloorBytes;
        if (cap > CapCeilingBytes) cap = CapCeilingBytes;
        return cap;
    }
}
